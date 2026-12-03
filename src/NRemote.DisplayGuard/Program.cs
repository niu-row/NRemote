using System.Text;
using System.Text.Json;
using NRemote.Windows;

using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 4096, leaveOpen: false);
Console.OutputEncoding = new UTF8Encoding(false);
var command = args.Length == 1 ? args[0] : "";
if (command is not ("--lease" or "--recover" or "--emergency-restore" or "--provider-status" or "--park-virtual"))
{
    Reply(new(false, "Use --recover or --emergency-restore for recovery, --provider-status or --park-virtual for local provider management."));
    return 2;
}
if (!DisplayGuardProtocol.IsConsole) { Reply(new(false, "Display changes require the active console session.")); return 2; }
if (command == "--emergency-restore")
{
    try { using var stop = EventWaitHandle.OpenExisting(DisplayGuardProtocol.StopEventName); stop.Set(); }
    catch (WaitHandleCannotBeOpenedException) { }
}
using var mutex = new Mutex(false, DisplayGuardProtocol.MutexName);
bool acquired;
try { acquired = mutex.WaitOne(command == "--emergency-restore" ? TimeSpan.FromSeconds(20) : TimeSpan.Zero); }
catch (AbandonedMutexException) { acquired = true; }
if (!acquired) { Reply(new(false, "A display lease is already active.")); return 3; }
try
{
    if (command is "--provider-status" or "--park-virtual")
    {
        try
        {
            if (DisplayGuardProtocol.RecoveryPending) throw new InvalidOperationException("Recover the prior display lease first.");
            var topology=DisplayTopology.Read();
            var target=topology.SingleOrDefault(x=>x.ManagedVirtual!=0);
            if (target.ManagedVirtual==0||target.Active==0&&target.MutableMode==0) throw new InvalidOperationException("No unique, available enrolled virtual monitor.");
            if(command=="--provider-status"||target.Active==0)
            { Reply(new(true,target.Active==0?"Provider ready (disconnected).":"Provider ready (active).",target)); return 0; }
            var physical=topology.Where(x=>x.Active!=0&&x.ManagedVirtual==0).ToArray();
            var current=WindowsDisplayCatalog.Read();
            // A newly attached virtual target may be cloned onto the physical
            // primary's source. The source must survive, and no other target
            // may be disconnected or reconfigured by this operation.
            if(physical.Length==0||current.All(d=>!d.Primary||!physical.Any(s=>DisplayTopology.IsCurrent(s,d.Id)))||
                current.Any(d=>d.Primary&&DisplayTopology.IsCurrent(target,d.Id)&&!physical.Any(s=>DisplayTopology.IsCurrent(s,d.Id))))
                throw new InvalidOperationException("A separate surviving primary display path is required before parking.");
            DisplayTopology.Validate(target,target.Mode,target.X,target.Y,enabled:false);
            DisplayTopology.Configure(target,target.Mode,target.X,target.Y,enabled:false);
            var until=System.Diagnostics.Stopwatch.StartNew();
            do
            {
                var now=DisplayTopology.Read();
                var parked=now.SingleOrDefault(x=>x.SameTarget(target));
                if(parked.ManagedVirtual!=0&&parked.Active==0&&
                    now.Count(x=>x.Active!=0)==physical.Length&&
                    physical.All(old=>now.Any(x=>x.SameLayout(old)&&x.DpiPercent==old.DpiPercent)))
                { Reply(new(true,"Provider parked; all other active displays unchanged.",parked));return 0; }
                Thread.Sleep(100);
            }while(until.Elapsed<TimeSpan.FromSeconds(4));
            throw new InvalidOperationException("Provider parking could not be verified. Inspect the local display configuration.");
        }
        catch(Exception ex){Reply(new(false,ex.Message));return 1;}
    }
    var engine = new DisplayGuardEngine();
    if (command != "--lease")
    {
        var recovery = engine.Restore(); Reply(recovery); return recovery.Ok ? 0 : 1;
    }
    using var emergency = new EventWaitHandle(false, EventResetMode.ManualReset, DisplayGuardProtocol.StopEventName);
    emergency.Reset();
    bool ownsLease = false;
    try
    {
        // Recovery journal may belong to a crashed prior lease; do not overwrite it.
        if (DisplayGuardProtocol.RecoveryPending)
            throw new InvalidOperationException("Run local recovery before applying another display lease.");
        var line = input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        if (line is null || line.Length > 64 * 1024) throw new InvalidDataException("Invalid local display lease request.");
        var spec = JsonSerializer.Deserialize<DisplayLeaseSpec>(line, DisplayGuardProtocol.Json)
            ?? throw new InvalidDataException("Invalid local display lease request.");
        ownsLease = true;
        var state = engine.Apply(spec);
        Reply(new(true, spec.DryRun ? "Display configuration validated without changes." : "Display lease active.", state));
        // The process is independent of the UI. EOF, expired heartbeat, emergency
        // event or local pipe failure all take the same deterministic restore path.
        var pending = input.ReadLineAsync();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(45);
        while (!emergency.WaitOne(100))
        {
            if (pending.IsCompleted)
            {
                var next = pending.GetAwaiter().GetResult();
                if (next == "keepalive")
                {
                    if (!spec.DryRun)
                    {
                        if(!engine.IsCurrent())break;
                        engine.MaintainWorkspace();
                    }
                    deadline.Restart(); limit = TimeSpan.FromSeconds(12);
                }
                else if (next is { Length: <= 4096 } && next.StartsWith("resize ", StringComparison.Ordinal) && !spec.DryRun)
                {
                    var resize = JsonSerializer.Deserialize<DisplayGuardResize>(next[7..], DisplayGuardProtocol.Json)
                        ?? throw new InvalidDataException("Invalid resize request.");
                    var reply = engine.Resize(resize);
                    Reply(reply);
                    // The host may be reconstructing its GPU/ICE media session.
                    deadline.Restart(); limit = TimeSpan.FromSeconds(45);
                }
                else break;
                pending = input.ReadLineAsync();
            }
            if (deadline.Elapsed >= limit) break;
        }
        var result = engine.Restore();
        Reply(result);
        return result.Ok ? 0 : 1;
    }
    catch (Exception ex)
    {
        var restore = ownsLease ? engine.Restore() : new DisplayGuardReply(true, "");
        try { Reply(new(false, ex.Message + (restore.Ok ? "" : " " + restore.Message))); }
        catch (IOException) { }
        return 1;
    }
}
finally { mutex.ReleaseMutex(); }

static void Reply(DisplayGuardReply reply)
{
    Console.WriteLine(JsonSerializer.Serialize(reply, DisplayGuardProtocol.Json));
    Console.Out.Flush();
}
