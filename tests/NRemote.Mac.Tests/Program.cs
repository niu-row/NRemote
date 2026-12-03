using NRemote.Mac;

var root=Path.Combine(Path.GetTempPath(),"NRemote.MacDisplayVerify."+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var original=Mode(3,2880,1800,1440,900);
    var target=Mode(0,1920,1200,960,600);
    var next=Mode(2,2560,1600,1280,800);
    var local=Mode(4,3360,2100,1680,1050);
    var lowDpi=Mode(7,2560,1600,2560,1600);
    var backend=new FakeModes(original,target,next,local,lowDpi);
    var path=Path.Combine(root,"lease.json");
    MacDisplayGuardEngine Engine()=>new(path,backend);
    var guard=Engine();
    Check(guard.Apply(new(original,target,true,true)).Same(original)&&backend.Writes==0&&!File.Exists(path),"Dry run mutated state.");
    Check(guard.Apply(new(original,target,true)).Same(target)&&File.Exists(path),"Initial lease failed.");
    Check(guard.Resize(new(next.Width,next.Height,next.RefreshMillihz,true)).Ok&&backend.State.Same(target),"Validation mutated display.");
    Check(guard.Resize(new(next.Width,next.Height,next.RefreshMillihz,false)).State!.Value.Same(next),"Resize failed.");
    Check(guard.Restore().Ok&&backend.State.Same(original)&&!File.Exists(path),"Original mode lost across resize.");

    guard=Engine();guard.Apply(new(original,original,true));
    Check(guard.Resize(new(next.Width,next.Height,next.RefreshMillihz,true,100)).Ok&&backend.State.Same(original),"Scale preflight mutated state.");
    Check(guard.Resize(new(next.Width,next.Height,next.RefreshMillihz,false,100)).State!.Value.Same(lowDpi),"Native scale change failed.");
    Check(guard.Resize(new(next.Width,next.Height,next.RefreshMillihz,false,200)).State!.Value.Same(next),"HiDPI restoration failed.");
    Check(guard.Restore().Ok&&backend.State.Same(original)&&!File.Exists(path),"Scale-only lease lost original layout.");

    guard=Engine();backend.FailAfterWrite=true;
    try{guard.Apply(new(original,target,true));throw new Exception("Injected mode write did not fail.");}
    catch(IOException){}
    Check(backend.State.Same(target)&&File.Exists(path),"Interrupted transition journal missing.");
    Check(Engine().Restore().Ok&&backend.State.Same(original)&&!File.Exists(path),"Interrupted mode transition not recovered.");

    guard=Engine();guard.Apply(new(original,target));
    backend.State=local;
    Check(!guard.IsCurrent(),"Local mode change not detected.");
    Check(Engine().Restore().Ok&&backend.State.Same(local)&&!File.Exists(path),"Local mode change overwritten.");

    backend.State=original;guard=Engine();guard.Apply(new(original,target));
    backend.Available=false;
    Check(!Engine().Restore().Ok&&File.Exists(path),"Missing topology discarded recovery.");
    backend.Available=true;
    Check(Engine().Restore().Ok&&backend.State.Same(original)&&!File.Exists(path),"Deferred topology recovery failed.");
    Console.WriteLine("PASS macOS display guard dry run, dynamic resolution and scale leases, interrupted transaction, local override and deferred recovery.");
}
finally{Directory.Delete(root,true);}

static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
static MacModeState Mode(int id,uint w,uint h,uint lw,uint lh)=>new()
{Id=1,Uuid="01234567-89AB-CDEF-0123-456789ABCDEF",ModeId=id,Width=w,Height=h,LogicalWidth=lw,LogicalHeight=lh,RefreshMillihz=60000};

sealed class FakeModes:IMacModeBackend
{
    private readonly MacModeState[] _modes;
    public MacModeState State;
    public bool Available=true,FailAfterWrite;
    public int Writes;
    public FakeModes(params MacModeState[] modes){_modes=modes;State=modes[0];}
    public MacModeState? Current(uint id)=>Available&&id==State.Id?State:null;
    public MacDisplayLeaseSpec Plan(uint id,uint width,uint height,uint rate,bool dynamic=false,uint dpiPercent=0)
    {
        if(!Available||id!=State.Id)throw new InvalidOperationException("Unavailable topology.");
        var target=_modes.SingleOrDefault(x=>x.Width==width&&x.Height==height&&x.RefreshMillihz==rate&&
            (dpiPercent==0?x.Width*State.LogicalWidth==State.Width*x.LogicalWidth:x.Width*100==dpiPercent*x.LogicalWidth));
        if(!target.Valid)throw new InvalidOperationException("Unsupported mode.");
        return new(State,target,dynamic);
    }
    public void Configure(MacModeState expected,MacModeState target,bool validateOnly)
    {
        if(!Available||!expected.Same(State)||!_modes.Any(x=>x.Same(target)))
            throw new InvalidOperationException("Unexpected display state.");
        if(validateOnly)return;
        State=target;++Writes;
        if(FailAfterWrite){FailAfterWrite=false;throw new IOException("Injected failure after mode commit.");}
    }
}
