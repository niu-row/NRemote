using NRemote.Windows;
using System.Runtime.InteropServices;
using System.Diagnostics;

internal static class WorkspaceVerification
{
    private static void Check(bool condition,string message)
    {
        if(!condition)throw new InvalidOperationException(message);
    }

    private static DisplayState Physical(string id,int x,int y,uint width,uint height,uint dpi)=>new()
    {
        Adapter="adapter-"+id,Monitor="monitor-"+id,Source=id,Name=id,TargetId=1,Active=1,MutableMode=1,
        X=x,Y=y,Rotation=1,Mode=new(width,height,60000),DpiSupported=1,DpiPercent=dpi,DpiMin=100,DpiMax=300
    };

    private sealed class Backend(DisplayState[] physical,DisplayState virtualBefore):IDisplayLeaseBackend
    {
        public DisplayState[] Physical=physical.ToArray();
        public DisplayState Virtual=virtualBefore;
        public bool FailAfterSwitch,Cursor=true,ChangeDpi;
        public int MoveCount,RestoreCount;
        public WorkspaceWindows.Snapshot[] Windows=[];
        public WorkspaceWindows.Snapshot[] Restored=[];
        public DisplayState? Find(DisplayState target)=>Virtual.SameTarget(target)?Virtual:
            Physical.Where(x=>x.SameTarget(target)).Select(x=>(DisplayState?)x).SingleOrDefault();
        public DisplayState[] ActivePhysical()=>Physical.ToArray();
        public void Validate(DisplayState expected,PhysicalMode mode,int x,int y,bool enabled=true)
        {
            Check(Virtual.SameLayout(expected)&&(!enabled||mode.Valid),"Stale simulated target.");
        }
        public void Configure(DisplayState expected,PhysicalMode mode,int x,int y,bool enabled=true)
        {
            Validate(expected,mode,x,y,enabled);
            Virtual.Active=enabled?1u:0u;Virtual.Mode=mode;Virtual.X=x;Virtual.Y=y;Virtual.Rotation=1;
        }
        public void Workspace(DisplayState expected,PhysicalMode mode,DisplayState[] before,DisplayState[] after,bool enabled,bool apply)
        {
            Check(before.Length==Physical.Length&&before.All(s=>Physical.Any(x=>x.SameLayout(s)&&x.DpiPercent==s.DpiPercent)),"Wrong original physical topology.");
            Validate(expected,mode,0,0,enabled);
            if(!apply)return;
            Physical=after.ToArray();
            Configure(expected,mode,0,0,enabled);
            if(ChangeDpi)Physical[0].DpiPercent=200;
            if(FailAfterSwitch){FailAfterSwitch=false;throw new IOException("Simulated crash after CCD switch.");}
        }
        public void SetDpi(DisplayState expected,uint percent)
        {
            if(Virtual.SameTarget(expected))Virtual.DpiPercent=percent;
            else Physical[Array.FindIndex(Physical,s=>s.SameTarget(expected))].DpiPercent=percent;
        }
        public WorkspaceWindows.Snapshot[] CaptureWindows()=>Windows;
        public void MoveWindows(WorkspaceWindows.Snapshot[] windows,DisplayState target)
        {
            Check(target.Active==1&&target.ManagedVirtual==1&&target.X==0&&target.Y==0,"Not a primary workspace.");
            MoveCount+=windows.Length;
        }
        public void RestoreWindows(WorkspaceWindows.Snapshot[] windows){RestoreCount+=windows.Length;Restored=windows;}
        public bool CursorOn(DisplayState target)=>Cursor;
    }

    private static WorkspaceWindows.Snapshot Window(long id,int left,int top,int width,int height)
    {
        var r=new WorkspaceWindows.Rect{Left=left,Top=top,Right=left+width,Bottom=top+height};
        var p=new WorkspaceWindows.Placement{Length=44,ShowCommand=1,Normal=new(){Left=left+100,Top=top+100,Right=left+600,Bottom=top+400}};
        return new(id,123,id,"probe",p,r,r,144);
    }

    public static void Run()
    {
        var root=Path.Combine(Path.GetTempPath(),"NRemote.Workspace."+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path=Path.Combine(root,"lease.json");
            var physical=new[]{Physical("left",-1920,200,1920,1080,125),Physical("main",0,0,2560,1440,150)};
            var parked=Physical("virtual",0,0,2880,1800,150);
            parked.ManagedVirtual=1;parked.Active=0;
            var backend=new Backend(physical,parked);
            var initial=Window(1,0,0,2560,1440);
            backend.Windows=[initial];
            var spec=new DisplayLeaseSpec(parked,new(2880,1800,60000),0,0,200,Dynamic:true,PrimaryWorkspace:true);
            var dry=new DisplayGuardEngine(path,backend).Apply(spec with {DryRun=true});
            Check(dry.Active==1&&backend.Virtual.Active==0&&!File.Exists(path)&&backend.MoveCount==0,"Dry run changed workspace.");
            var engine=new DisplayGuardEngine(path,backend);
            backend.ChangeDpi=true;
            var active=engine.Apply(spec);
            Check(active.Active==1&&active.DpiPercent==200&&backend.Physical[0].X==-4480&&backend.Physical[1].X==-2560&&
                backend.Physical[0].DpiPercent==125&&backend.MoveCount==1&&engine.IsCurrent(),"Primary workspace activation failed.");
            backend.Windows=[initial,Window(2,-2560,0,2560,1440)];
            engine.MaintainWorkspace();engine.MaintainWorkspace();
            Check(backend.MoveCount==2,"Newly opened window was not routed exactly once.");
            backend.Cursor=false;backend.Windows=[..backend.Windows,Window(3,-2560,0,2560,1440)];
            engine.MaintainWorkspace();backend.Cursor=true;engine.MaintainWorkspace();
            Check(backend.MoveCount==2,"Local physical window was routed.");
            Check(engine.Resize(new(new(2560,1600,60000),175,false)).Ok,"Primary resize failed.");
            Check(new DisplayGuardEngine(path,backend).Restore().Ok&&!File.Exists(path)&&backend.Virtual.Active==0&&
                physical.Zip(backend.Physical).All(x=>x.First.SameLayout(x.Second)&&x.First.DpiPercent==x.Second.DpiPercent)&&
                backend.Restored.Length==2&&backend.Restored[1].Original.Normal.Left==100,"Primary topology or window restoration failed.");
            backend.Windows=[initial];backend.FailAfterSwitch=true;
            try {new DisplayGuardEngine(path,backend).Apply(spec);throw new InvalidOperationException("Expected interrupted switch.");}
            catch(IOException){}
            Check(new DisplayGuardEngine(path,backend).Restore().Ok&&!File.Exists(path)&&backend.Virtual.Active==0&&
                physical.Zip(backend.Physical).All(x=>x.First.SameLayout(x.Second)&&x.First.DpiPercent==x.Second.DpiPercent),
                "Interrupted primary activation was not restored.");
            backend.ChangeDpi=false;
            engine=new DisplayGuardEngine(path,backend);
            engine.Apply(spec);
            backend.FailAfterSwitch=true;
            Check(!engine.Restore().Ok&&File.Exists(path),"Interrupted rollback incorrectly completed.");
            Check(new DisplayGuardEngine(path,backend).Restore().Ok&&!File.Exists(path)&&backend.Virtual.Active==0,
                "Interrupted rollback did not recover.");
            Console.WriteLine("PASS primary workspace preflight, multi-monitor placement, new-window routing, dynamic resize, journal replay and interrupted activation/rollback.");
        }
        finally {Directory.Delete(root,true);}
    }

    public static void RunLive()
    {
        var before=DisplayTopology.Read().Where(s=>s.Active!=0).ToArray();
        var original=before.Single(s=>s.X==0&&s.Y==0);
        var parked=DisplayTopology.Read().Single(s=>s.Active==0&&s.ManagedVirtual!=0&&s.MutableMode!=0);
        Check(!DisplayGuardProtocol.RecoveryPending,"Existing lease must be restored.");
        var spec=new DisplayLeaseSpec(parked,new(2880,1800,60000),0,0,200,Dynamic:true,PrimaryWorkspace:true);
        using(var dry=DisplayGuardClient.Open(spec with {DryRun=true}))
            Check(dry.State.Active==1&&dry.Healthy,"Native primary preflight failed.");
        using var probe=new HiddenWindow(true,original.X+128,original.Y+128);
        var placement=Position(probe.Handle);
        Check(placement.Left>=original.X&&placement.Left<original.X+original.Mode.Width,"Probe must start on original monitor.");
        using(var lease=DisplayGuardClient.Open(spec))
        {
            var active=lease.State;
            Check(active.Active==1&&active.X==0&&active.Y==0&&active.DpiPercent==200,"Virtual primary configuration incorrect.");
            Wait(()=>MonitorName(probe.Handle).Equals(active.Source,StringComparison.OrdinalIgnoreCase),lease,"Original application window did not move to primary workspace.");
            Console.WriteLine("PASS native primary switch and existing window relocation.");
            // Launch a new ordinary window on the translated physical monitor.
            // Do not inject any input into user windows; test cursor condition
            // is checked by the simulated backend.
            var physical=DisplayTopology.Find(original)!.Value;
            Check(physical.X<0&&physical.Mode.Matches(original.Mode)&&physical.DpiPercent==original.DpiPercent,"Physical monitor mode/scale changed.");
            Check(lease.Resize(new(2560,1600,60000),175,true).Ok&&lease.Resize(new(2560,1600,60000),175,false).Ok,
                "Native primary workspace resize failed.");
            Check(lease.State.X==0&&lease.State.Y==0&&lease.Healthy,"Resize lost primary lease.");
            Console.WriteLine("PASS native primary workspace dynamic mode and scale change.");
        }
        Wait(()=>MonitorName(probe.Handle).Equals(original.Source,StringComparison.OrdinalIgnoreCase)&&
            Position(probe.Handle).Left==placement.Left&&Position(probe.Handle).Top==placement.Top,null,
            "Original application position not restored.");
        var restored=DisplayTopology.Read();
        Check(restored.Count(s=>s.Active!=0)==before.Length&&before.All(old=>restored.Any(x=>x.SameLayout(old)&&x.DpiPercent==old.DpiPercent))&&
            restored.Any(x=>x.SameTarget(parked)&&x.Active==0)&&!DisplayGuardProtocol.RecoveryPending,"Physical topology not restored.");
        Console.WriteLine("PASS original application position, physical primary, topology and DPI restored; virtual output parked.");
    }

    private static void Wait(Func<bool> predicate,DisplayGuardClient? lease,string message)
    {
        var time=Stopwatch.StartNew();
        while(!predicate())
        {
            if(time.Elapsed>TimeSpan.FromSeconds(4)||lease is not null&&!lease.Healthy)throw new InvalidOperationException(message);
            Thread.Sleep(100);
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect{public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct Info{public uint Size;public Rect Bounds,Work;public uint Flags;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string Name;}
    [DllImport("user32.dll")]private static extern nint MonitorFromWindow(nint window,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern bool GetMonitorInfoW(nint monitor,ref Info info);
    [DllImport("user32.dll")]private static extern bool GetWindowRect(nint window,out Rect rect);
    private static string MonitorName(nint window)
    {
        var info=new Info{Size=(uint)Marshal.SizeOf<Info>()};
        return GetMonitorInfoW(MonitorFromWindow(window,2),ref info)?info.Name:"";
    }
    private static Rect Position(nint window)=>GetWindowRect(window,out var r)?r:throw new InvalidOperationException("Probe window lost.");
}
