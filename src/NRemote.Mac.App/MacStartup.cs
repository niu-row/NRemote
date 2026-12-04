namespace NRemote.Mac.App;

// The window and event loop must exist before any identity/keychain work.
// A blocked native authentication call cannot own the application's quit
// path. Late completions never publish services after the user has exited.
internal sealed class MacStartup
{
    private readonly object _gate=new();
    private NRemoteApplication? _app;
    private bool _initializing,_closed,_sleeping;
    private readonly MacUi.Callback _callback;

    public MacStartup()=>_callback=OnUi;

    public int Run()
    {
        try{return MacUi.Run(_callback,deferredIdentity:true);}
        finally
        {
            NRemoteApplication? app;
            lock(_gate){_closed=true;app=_app;_app=null;}
            app?.Dispose();
            GC.KeepAlive(_callback);
        }
    }

    private void OnUi(int kind,nint text,long a,long b)
    {
        NRemoteApplication? app;
        lock(_gate)
        {
            if(_closed)return;
            app=_app;
            if(kind==19)_sleeping=true;
            else if(kind==20)_sleeping=false;
            if(app is null)
            {
                if(kind==7){_closed=true;MacUi.Quit();return;}
                if(kind is not (1 or 18)||_initializing)return;
                _initializing=true;
                bool interactive=kind==18;
                MacUi.Startup(1,interactive?"请完成 macOS 钥匙串授权，可随时退出 NRemote。":"正在读取本机设备身份...");
                _=Task.Run(()=>Initialize(interactive));
                return;
            }
        }
        app.OnUi(kind,text,a,b);
    }

    private void Initialize(bool interactive)
    {
        NRemoteApplication? app=null;
        try
        {
            app=new NRemoteApplication(interactive);
            lock(_gate)
            {
                if(_closed)return;
                _app=app;app=null;_initializing=false;
                MacUi.Startup(3,"设备身份已就绪。");
                if(_sleeping)_app.OnUi(19,0,0,0);
                _app.OnUi(1,0,0,0);
            }
        }
        catch(Exception ex)
        {
            lock(_gate)
            {
                _initializing=false;
                if(!_closed)MacUi.Startup(2,"设备身份未就绪："+ex.Message);
            }
        }
        finally{app?.Dispose();}
    }
}
