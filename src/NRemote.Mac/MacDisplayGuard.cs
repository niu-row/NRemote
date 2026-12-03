using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Mac;

// Exact Quartz display identity + physical/logical mode. Mode ID zero is valid.
[StructLayout(LayoutKind.Sequential,CharSet=CharSet.Ansi)]
public struct MacModeState
{
    public uint Id;
    public int ModeId;
    public uint Width,Height,LogicalWidth,LogicalHeight,RefreshMillihz;
    [MarshalAs(UnmanagedType.ByValTStr,SizeConst=40)] public string Uuid;
    public readonly bool Valid => Id!=0 && Guid.TryParse(Uuid,out _) &&
        Width is >=320 and <=8192 && Height is >=200 and <=8192 &&
        (Width&1)==0 && (Height&1)==0 && LogicalWidth is >=1 and <=8192 &&
        LogicalHeight is >=1 and <=8192 && RefreshMillihz is >=1000 and <=240000;
    public readonly bool SameTarget(MacModeState b)=>Id==b.Id&&string.Equals(Uuid,b.Uuid,StringComparison.OrdinalIgnoreCase);
    public readonly bool Same(MacModeState b)=>SameTarget(b)&&ModeId==b.ModeId&&Width==b.Width&&Height==b.Height&&
        LogicalWidth==b.LogicalWidth&&LogicalHeight==b.LogicalHeight&&RefreshMillihz==b.RefreshMillihz;
}
public sealed record MacDisplayLeaseSpec(MacModeState Before,MacModeState Target,bool Dynamic=false,bool DryRun=false);
public sealed record MacModeRequest(uint Width,uint Height,uint RefreshMillihz,bool ValidateOnly,uint DpiPercent=0);
public sealed record MacGuardReply(bool Ok,string Message,MacModeState? State=null);

internal interface IMacModeBackend
{
    MacModeState? Current(uint id);
    MacDisplayLeaseSpec Plan(uint id,uint width,uint height,uint rate,bool dynamic=false,uint dpiPercent=0);
    void Configure(MacModeState expected,MacModeState target,bool validateOnly);
}
internal sealed class QuartzModeBackend:IMacModeBackend
{
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_display_mode_state(uint id,out MacModeState state);
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_display_mode_plan(uint id,uint width,uint height,uint rate,uint dpiPercent,out MacModeState before,out MacModeState target);
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_display_scale_modes(uint id,[Out] MacModeState[] items,uint capacity,out uint count);
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_display_mode_configure(in MacModeState before,in MacModeState target,uint validateOnly);
    public MacModeState? Current(uint id)=>nr_mac_display_mode_state(id,out var state)==0&&state.Valid?state:null;
    public MacDisplayLeaseSpec Plan(uint id,uint width,uint height,uint rate,bool dynamic=false,uint dpiPercent=0)
    {
        MacPlatform.Check(nr_mac_display_mode_plan(id,width,height,rate,dpiPercent,out var before,out var target),"Finding exact restorable display mode");
        if(!before.Valid||!target.Valid||!before.SameTarget(target))throw new InvalidOperationException("Display identity changed.");
        return new(before,target,dynamic);
    }
    internal static SystemScale[] Scales(uint id)
    {
        var modes=new MacModeState[2048];
        if(nr_mac_display_scale_modes(id,modes,(uint)modes.Length,out var count)!=0)return [];
        return modes.Take(checked((int)count)).Where(m=>m.Valid)
            .Select(m=>new SystemScale
            {
                Mode=new DisplayMode{Width=m.Width,Height=m.Height,RefreshMillihz=m.RefreshMillihz},
                DpiPercent=m.Width*100/m.LogicalWidth,LogicalWidth=m.LogicalWidth,LogicalHeight=m.LogicalHeight
            })
            .GroupBy(m=>(m.Mode.Width,m.Mode.Height,m.Mode.RefreshMillihz,m.DpiPercent))
            .Select(g=>g.First()).OrderBy(m=>m.LogicalWidth).ThenBy(m=>m.LogicalHeight)
            .ThenByDescending(m=>m.DpiPercent).Take(128).ToArray();
    }
    public void Configure(MacModeState before,MacModeState target,bool validateOnly)=>
        MacPlatform.Check(nr_mac_display_mode_configure(in before,in target,validateOnly?1u:0u),
            validateOnly?"Validating macOS display mode":"Applying macOS display mode");
}

public static class MacDisplayGuardProtocol
{
    public static readonly JsonSerializerOptions Json=new(){IncludeFields=true,MaxDepth=12};
    public static string JournalPath=>Path.Combine(MacPlatform.DataDirectory,"mac-display-lease.json");
    public static string LockPath=>Path.Combine(MacPlatform.DataDirectory,"mac-display-lease.lock");
    public static bool RecoveryPending=>File.Exists(JournalPath);
    private static string? _packagedHelper;
    internal static string? Executable => _packagedHelper ??
        (string.Equals(Path.GetFileName(Environment.ProcessPath),"NRemote.Mac.App",StringComparison.Ordinal)
            ? Environment.ProcessPath : null);
    public static bool Available=>OperatingSystem.IsMacOS()&&File.Exists(Executable);
    // Explicit local dependency for the separate acceptance-test host.
    // Production always launches the executable in its own signed app bundle;
    // neither the network protocol nor environment variables select a helper.
    internal static void UsePackagedHelper(string executable)
    {
        if(!Path.IsPathFullyQualified(executable)||Path.GetFileName(executable)!="NRemote.Mac.App"||
            !File.Exists(executable)||_packagedHelper is not null)
            throw new ArgumentException("Expected an explicit packaged macOS recovery executable.",nameof(executable));
        _packagedHelper=executable;
    }
    public static bool CanChange(MacDisplay display)
    {
        if(!Available||RecoveryPending)return false;
        try
        {
            var backend=new QuartzModeBackend();
            var plan=backend.Plan(display.Id,display.Width,display.Height,display.RefreshMillihz);
            return plan.Before.Same(plan.Target);
        }
        catch(InvalidOperationException){return false;}
    }
    public static MacDisplayLeaseSpec Prepare(MacDisplay display,DisplayMode mode,bool dynamic,uint dpiPercent=0)
    {
        if(!Available||RecoveryPending)throw new InvalidOperationException("Mac display recovery helper unavailable or recovery is pending.");
        var backend=new QuartzModeBackend();
        var plan=backend.Plan(display.Id,mode.Width,mode.Height,mode.RefreshMillihz,dynamic,dpiPercent);
        if(plan.Before.Width!=display.Width||plan.Before.Height!=display.Height||
            plan.Before.LogicalWidth!=display.LogicalWidth||plan.Before.LogicalHeight!=display.LogicalHeight)
            throw new InvalidOperationException("Display changed before approval.");
        backend.Configure(plan.Before,plan.Target,true);
        return plan;
    }
}

// The independent helper owns the write-ahead journal and the OS display
// transaction. It never changes a different display or overwrites a local
// manual mode change. Its lifetime is tied to the parent's pipe/heartbeats.
internal sealed class MacDisplayGuardEngine(string path,IMacModeBackend backend)
{
    private sealed record Journal(int Version,MacModeState Original,MacModeState Last,MacModeState? Pending=null);
    private Journal? _journal;
    private bool _dynamic;
    private void Save(Journal state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary=path+".new";
        try
        {
            using(var file=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(file,state,MacDisplayGuardProtocol.Json);
                file.Flush(true);
            }
            File.Move(temporary,path,overwrite:true);_journal=state;
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    private void Clear(){File.Delete(path);File.Delete(path+".new");_journal=null;}
    private MacModeState Wait(MacModeState expected)
    {
        var start=Stopwatch.GetTimestamp();
        do
        {
            if(backend.Current(expected.Id) is { } state&&state.Same(expected))return state;
            Thread.Sleep(80);
        }while(Stopwatch.GetElapsedTime(start)<TimeSpan.FromSeconds(4));
        throw new IOException("Quartz did not apply the exact requested mode.");
    }
    private MacModeState Transition(MacModeState current,MacModeState target)
    {
        var j=_journal??throw new InvalidOperationException("No display lease.");
        if(!current.SameTarget(target)||!current.Valid||!target.Valid)throw new InvalidDataException("Invalid mode transition.");
        if(current.Same(target))return current;
        backend.Configure(current,target,true);
        Save(j with{Last=current,Pending=target});
        backend.Configure(current,target,false);
        var actual=Wait(target);
        Save(new(1,j.Original,actual));return actual;
    }
    public MacModeState Apply(MacDisplayLeaseSpec spec)
    {
        if(File.Exists(path))throw new InvalidOperationException("Recover the previous display lease first.");
        if(!spec.Before.Valid||!spec.Target.Valid||!spec.Before.SameTarget(spec.Target)||
            backend.Current(spec.Before.Id) is not { } current||!current.Same(spec.Before))
            throw new InvalidOperationException("The approved display state is no longer current.");
        backend.Configure(current,spec.Target,true);
        if(spec.DryRun)return current;
        _dynamic=spec.Dynamic;
        Save(new(1,current,current));return Transition(current,spec.Target);
    }
    public bool IsCurrent()=>_journal is {Pending:null} j&&backend.Current(j.Last.Id) is { } state&&state.Same(j.Last);
    public MacGuardReply Resize(MacModeRequest request)
    {
        if(!_dynamic||_journal is not {Pending:null} j||backend.Current(j.Last.Id) is not { } current||!current.Same(j.Last))
            throw new InvalidOperationException("Display lease ended or display was changed locally.");
        MacDisplayLeaseSpec plan;
        try
        {
            plan=backend.Plan(current.Id,request.Width,request.Height,request.RefreshMillihz,true,request.DpiPercent);
            if(!current.Same(plan.Before))throw new InvalidOperationException("Display changed during mode selection.");
            backend.Configure(current,plan.Target,true);
        }
        catch(InvalidOperationException){return new(false,"The exact requested mode is unavailable.",current);}
        if(request.ValidateOnly)return new(true,"Mode validated.",current);
        return new(true,"Display lease updated.",Transition(current,plan.Target));
    }
    public MacGuardReply Restore()
    {
        if(_journal is null&&!File.Exists(path)){File.Delete(path+".new");return new(true,"No recovery pending.");}
        if(_journal is null)
        {
            var info=new FileInfo(path);
            if(info.Length is <=0 or >65536)throw new InvalidDataException("Invalid display recovery journal.");
            _journal=JsonSerializer.Deserialize<Journal>(File.ReadAllText(path),MacDisplayGuardProtocol.Json)
                ??throw new InvalidDataException("Invalid display recovery journal.");
        }
        var j=_journal;
        if(j.Version!=1||!j.Original.Valid||!j.Last.Valid||!j.Original.SameTarget(j.Last)||
            j.Pending is { } pending&&(!pending.Valid||!j.Original.SameTarget(pending)))
            throw new InvalidDataException("Invalid display recovery identity.");
        if(backend.Current(j.Original.Id) is not { } current||!current.SameTarget(j.Original))
            return new(false,"Original display/topology is unavailable. Recovery record retained.");
        if(current.Same(j.Original)){Clear();return new(true,"Original mode already active.",current);}
        if(!current.Same(j.Last)&&!(j.Pending is { } target&&current.Same(target)))
        {
            Clear();return new(true,"Local display change preserved.",current);
        }
        // Record the restoration transaction too, so a second recovery can
        // recognize a crash after the original mode was actually restored.
        backend.Configure(current,j.Original,true);
        Save(j with{Last=current,Pending=j.Original});
        backend.Configure(current,j.Original,false);
        var restored=Wait(j.Original);Clear();return new(true,"Original mode restored.",restored);
    }
}

public sealed class MacDisplayGuardClient:IDisposable
{
    private readonly Process _process;
    private readonly object _gate=new();
    private readonly Timer _heartbeat;
    private bool _closed,_faulted;
    public MacModeState State{get;private set;}
    private MacDisplayGuardClient(Process process,MacModeState state)
    {
        _process=process;State=state;
        _heartbeat=new Timer(_=>Heartbeat(),null,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1));
    }
    private void Heartbeat()
    {
        lock(_gate)
        {
            if(_closed||_faulted)return;
            try
            {
                if(_process.HasExited){_faulted=true;return;}
                _process.StandardInput.WriteLine("keepalive");_process.StandardInput.Flush();
            }
            catch(Exception ex) when(ex is IOException or InvalidOperationException){_faulted=true;}
        }
    }
    public bool Healthy {get{lock(_gate)return !_closed&&!_faulted&&!_process.HasExited;}}
    private static Process Start(string argument)
    {
        if(!MacDisplayGuardProtocol.Available)throw new InvalidOperationException("Packaged macOS display helper is unavailable.");
        var start=new ProcessStartInfo(MacDisplayGuardProtocol.Executable!)
        {
            UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,CreateNoWindow=true,
            StandardInputEncoding=new System.Text.UTF8Encoding(false),StandardOutputEncoding=System.Text.Encoding.UTF8
        };
        start.ArgumentList.Add(argument);
        return Process.Start(start)??throw new InvalidOperationException("Cannot start independent macOS display guard.");
    }
    private static MacGuardReply Read(Process process,TimeSpan timeout)
    {
        var line=process.StandardOutput.ReadLineAsync().WaitAsync(timeout).GetAwaiter().GetResult();
        if(line is null||line.Length>65536)throw new IOException("Invalid display guard response.");
        return JsonSerializer.Deserialize<MacGuardReply>(line,MacDisplayGuardProtocol.Json)??throw new IOException("Empty display guard response.");
    }
    private static void Write(Process process,string line){process.StandardInput.WriteLine(line);process.StandardInput.Flush();}
    public static MacDisplayGuardClient Open(MacDisplayLeaseSpec spec,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(spec.DryRun)throw new ArgumentException("A dry run does not create a lease.");
        var process=Start("--display-guard");
        try
        {
            Write(process,JsonSerializer.Serialize(spec,MacDisplayGuardProtocol.Json));
            var reply=Read(process,TimeSpan.FromSeconds(20));
            if(!reply.Ok||reply.State is not { } state||!state.Same(spec.Target))
                throw new InvalidOperationException(reply.Message);
            ct.ThrowIfCancellationRequested();return new(process,state);
        }
        catch
        {
            try{process.StandardInput.Close();}catch(IOException){}
            process.WaitForExit(15000);process.Dispose();throw;
        }
    }
    public MacGuardReply Resize(DisplayMode mode,bool validateOnly,uint dpiPercent=0)
    {
        lock(_gate)
        {
            if(_closed||_faulted||_process.HasExited)throw new IOException("Mac display guard has ended.");
            try
            {
                Write(_process,"resize "+JsonSerializer.Serialize(new MacModeRequest(mode.Width,mode.Height,mode.RefreshMillihz,validateOnly,dpiPercent),MacDisplayGuardProtocol.Json));
                var reply=Read(_process,TimeSpan.FromSeconds(15));
                if(reply.State is not { } state||!state.SameTarget(State))throw new IOException("Invalid display guard state: "+reply.Message);
                if(reply.Ok&&!validateOnly)State=state;return reply;
            }
            catch{_faulted=true;try{_process.StandardInput.Close();}catch(IOException){}throw;}
        }
    }
    public static Task<MacGuardReply> RecoverAsync()=>Task.Run(()=>
    {
        using var process=Start("--recover-display");
        var reply=Read(process,TimeSpan.FromSeconds(20));
        if(!process.WaitForExit(5000))throw new IOException("Mac display recovery helper did not exit.");
        return reply;
    });
    public static MacGuardReply DryRun(MacDisplayLeaseSpec spec)
    {
        using var process=Start("--display-guard");
        Write(process,JsonSerializer.Serialize(spec with{DryRun=true},MacDisplayGuardProtocol.Json));
        var reply=Read(process,TimeSpan.FromSeconds(20));
        process.StandardInput.Close();
        if(!process.WaitForExit(5000)||process.ExitCode!=0)throw new IOException("Dry-run helper did not complete.");
        return reply;
    }
    public void Dispose()
    {
        lock(_gate)
        {
            if(_closed)return;_closed=true;_heartbeat.Dispose();
            try
            {
                try{_process.StandardInput.Close();}catch(IOException){}
                if(!_process.WaitForExit(20000)||_process.ExitCode!=0||MacDisplayGuardProtocol.RecoveryPending)
                    throw new IOException("macOS display recovery requires local attention.");
            }
            finally{_process.Dispose();}
        }
    }
}

public static class MacDisplayGuardHost
{
    private static void Reply(MacGuardReply reply)
    {Console.WriteLine(JsonSerializer.Serialize(reply,MacDisplayGuardProtocol.Json));Console.Out.Flush();}
    private static string? ReadLine(TimeSpan timeout)=>Task.Run(Console.ReadLine).WaitAsync(timeout).GetAwaiter().GetResult();
    public static int Run(bool recover)
    {
        // Keep the lock file inode stable across processes. FileShare.None
        // enforces an exclusive local guard; it is not recovery state.
        try
        {
            using var ownership=new FileStream(MacDisplayGuardProtocol.LockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var engine=new MacDisplayGuardEngine(MacDisplayGuardProtocol.JournalPath,new QuartzModeBackend());
            if(recover){var result=engine.Restore();Reply(result);return result.Ok?0:1;}
            bool ownsLease=false,restored=true;
            try
            {
                var line=ReadLine(TimeSpan.FromSeconds(15));
                if(line is null||line.Length>65536)throw new InvalidDataException("Missing display lease request.");
                var spec=JsonSerializer.Deserialize<MacDisplayLeaseSpec>(line,MacDisplayGuardProtocol.Json)
                    ??throw new InvalidDataException("Invalid display lease request.");
                if(MacDisplayGuardProtocol.RecoveryPending)throw new InvalidOperationException("Recover the previous display lease first.");
                ownsLease=!spec.DryRun;
                var state=engine.Apply(spec);
                Reply(new(true,spec.DryRun?"Restorable mode validated without display mutation.":"Display lease active.",state));
                if(spec.DryRun)return 0;
                while(true)
                {
                    line=ReadLine(TimeSpan.FromSeconds(12));
                    if(line is null)break;
                    if(line.Length>65536||!engine.IsCurrent())break;
                    if(line=="keepalive")continue;
                    if(!line.StartsWith("resize ",StringComparison.Ordinal))throw new InvalidDataException("Invalid display guard command.");
                    var resize=JsonSerializer.Deserialize<MacModeRequest>(line[7..],MacDisplayGuardProtocol.Json)
                        ??throw new InvalidDataException("Missing resize command.");
                    Reply(engine.Resize(resize));
                }
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or TimeoutException or JsonException)
            {Reply(new(false,"Display guard: "+ex.Message));}
            finally
            {
                if(ownsLease)
                {
                    try{restored=engine.Restore().Ok;}
                    catch(Exception){restored=false;}
                }
            }
            return restored?0:1;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {Reply(new(false,"Display guard unavailable: "+ex.Message));return 1;}
    }
}
