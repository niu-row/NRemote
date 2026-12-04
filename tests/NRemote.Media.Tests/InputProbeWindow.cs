#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using NRemote.Core;
using NRemote.Protocol;

// Acceptance only: every permitted event is a fixed scripted event aimed at
// our own window on the independently leased virtual output. Never use the
// user's applications as input targets.
internal sealed class SuperProbeSession(IHostDesktopSession inner, Action<DesktopOffer> verify, bool inputProbe, bool latencyProbe=false) : IHostDesktopSession
{
    private InputProbeWindow? _window;
    private int _step;
    public DesktopOffer Offer=>inner.Offer;
    public bool IsHealthy=>inner.IsHealthy;
    public CursorState ReadCursor(ulong knownShape)=>inner.ReadCursor(knownShape);
    public Task ApplyAnswerAsync(DesktopAnswer answer,CancellationToken ct)=>inner.ApplyAnswerAsync(answer,ct);
    public async Task<DesktopOffer> ResizeAsync(DesktopResize request,CancellationToken ct)
    {
        if(_window is not null)throw new InvalidOperationException("Input verification must follow the final resize.");
        var result=await inner.ResizeAsync(request,ct);
        if(result.Accepted)verify(result);
        return result;
    }
    public void HandleInput(InputBatch batch)
    {
        int count=latencyProbe?1+LatencyInputScript.Samples:InputProbeScript.Count;
        if(!inputProbe||_step>=count||!Offer.VirtualDisplayUsed||!Offer.Display.ManagedVirtual)
            throw new InvalidOperationException("Unexpected input in the isolated verification session.");
        var expected=latencyProbe&&_step>0?LatencyInputScript.Tap():InputProbeScript.Batch(_step,Offer.Display);
        if(!batch.Events.SequenceEqual(expected.Events))
            throw new InvalidOperationException("Unexpected event in the isolated verification session.");
        _window??=new InputProbeWindow(Offer.Display,latencyProbe);
        if(latencyProbe&&_step>0)_window.SendLatency(_step,batch,inner.HandleInput);
        else _window.Send(_step,batch,inner.HandleInput);
        _step++;
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            _window?.RestoreCursor();
            try
            {
                if(inner is NRemote.Windows.WindowsDesktopSession windows)
                    Console.WriteLine("HOST TIMING "+windows.Timing().SenderSummary);
            }
            finally { await inner.DisposeAsync(); }
            if(inputProbe&&!latencyProbe&&_step==InputProbeScript.Count)
            {
                _window!.VerifyReleased();
                Console.WriteLine("PASS held remote F13 released by desktop stop; no pressed probe key remains.");
            }
            if(latencyProbe&&_step==1+LatencyInputScript.Samples)
                Console.WriteLine($"PASS {LatencyInputScript.Samples} real F13 taps restricted to the isolated marker window.");
        }
        finally{_window?.Dispose();}
    }
}

internal sealed class InputProbeWindow : IDisposable
{
    private readonly Thread _thread;
    private readonly TaskCompletionSource<nint> _ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _stop=new(false);
    private readonly WindowProc _proc;
    private readonly string _class="NRemote.InputProbe."+Guid.NewGuid().ToString("N");
    private Point _target;
    private readonly Point _secondTarget,_original;
    private readonly int _left,_top;
    private int _moves,_downs,_ups,_wheel,_keyDown,_keyUp;
    private readonly nint _hwnd;
    private readonly bool _latency;
    private bool _dark;
    private const int F13=0x7c;
    public InputProbeWindow(Display display,bool latency=false)
    {
        _latency=latency;
        if(!display.ManagedVirtual||display.Current.Width<640||display.Current.Height<480)
            throw new InvalidOperationException("A dedicated virtual monitor is required for input verification.");
        _left=display.X+64;_top=display.Y+64;
        _target=new(display.X+200,display.Y+150);_secondTarget=new(display.X+360,display.Y+270);
        if(!GetCursorPos(out _original))throw new InvalidOperationException("Cannot snapshot the pointer.");
        _proc=Handle;
        _thread=new Thread(Pump){IsBackground=true};
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        try{_hwnd=_ready.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();}
        catch{_stop.Set();_thread.Join();_stop.Dispose();throw;}
    }
    private void Pump()
    {
        nint hwnd=0;
        var module=GetModuleHandleW(null);
        var cls=new WindowClass{Size=(uint)Marshal.SizeOf<WindowClass>(),Proc=Marshal.GetFunctionPointerForDelegate(_proc),
            Instance=module,Background=6,Cursor=LoadCursorW(0,32515),ClassName=_class};
        bool registered=RegisterClassExW(ref cls)!=0;
        try
        {
            if(!registered)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            hwnd=CreateWindowExW(0x88,_class,"NRemote isolated input verification",0x80000000,
                _left,_top,400,300,0,0,module,0);
            if(hwnd==0)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            ShowWindow(hwnd,4); // SW_SHOWNOACTIVATE: a test click, not a forced focus steal.
            _ready.TrySetResult(hwnd);
            nint[] handles=[_stop.WaitHandle.SafeWaitHandle.DangerousGetHandle()];
            while(!_stop.IsSet)
            {
                while(PeekMessageW(out var m,0,0,0,1)){TranslateMessage(ref m);DispatchMessageW(ref m);}
                if(MsgWaitForMultipleObjectsEx(1,handles,uint.MaxValue,0x04ff,4)==uint.MaxValue)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        catch(Exception ex){_ready.TrySetException(ex);}
        finally{if(hwnd!=0)DestroyWindow(hwnd);if(registered)UnregisterClassW(_class,module);}
    }
    private nint Handle(nint hwnd,uint message,nuint w,nint l)
    {
        switch(message)
        {
            case 0x200:Interlocked.Increment(ref _moves);break;
            case 0x201:Interlocked.Increment(ref _downs);break;
            case 0x202:Interlocked.Increment(ref _ups);break;
            case 0x20a:Interlocked.Add(ref _wheel,unchecked((short)(w>>16)));return 0;
            case 0x14 when _latency:
                if(GetClientRect(hwnd,out var rect))FillRect((nint)w,in rect,GetStockObject(_dark?4:0));
                return 1;
            case 0x100 when w==F13:
                Interlocked.Increment(ref _keyDown);
                if(_latency&&((long)l&(1L<<30))==0)
                {
                    _dark=!_dark;
                    InvalidateRect(hwnd,0,true);UpdateWindow(hwnd);
                }
                return 0;
            case 0x101 when w==F13:Interlocked.Increment(ref _keyUp);return 0;
        }
        return DefWindowProcW(hwnd,message,w,l);
    }
    private static bool Down(int vk)=>(GetAsyncKeyState(vk)&0x8000)!=0;
    private static void Check(bool ok,string message){if(!ok)throw new IOException(message);}
    private static void WaitFor(Func<bool> condition,string message)
    {
        var start=Stopwatch.StartNew();
        while(!condition())
        {
            if(start.Elapsed>TimeSpan.FromSeconds(2))throw new IOException(message);
            Thread.Sleep(10);
        }
    }
    private bool AtTarget()=>GetCursorPos(out var p)&&p.X==_target.X&&p.Y==_target.Y;
    private bool SafeTarget()=>IsWindow(_hwnd)&&WindowFromPoint(_target)==_hwnd;
    private bool Focused()=>GetForegroundWindow()==_hwnd;
    private static bool OtherKeysDown()=>new[]{1,2,4,5,6,0x10,0x11,0x12,0x5b,0x5c}.Any(Down);
    public void Send(int step,InputBatch batch,Action<InputBatch> send)
    {
        Check(SafeTarget()&&!OtherKeysDown(),"Probe window covered, closed or local input held; stopped without injecting input.");
        if(step==0)
        {
            var info=new LastInput{Size=(uint)Marshal.SizeOf<LastInput>()};
            Check(GetLastInputInfo(ref info)&&unchecked((uint)Environment.TickCount-info.Time)>=1200&&
                !Down(F13)&&MapVirtualKeyW(0x64,1)==F13,"Local input is active or the probe key cannot be verified.");
        }
        else Check(AtTarget(),"Pointer moved locally; stopped input verification.");
        if(step>=2)Check(Focused(),"Probe window lost foreground; no keyboard or wheel event injected.");
        if(step is 3 or 5)Check(!Down(F13),"Probe key already held.");
        if(step==1)
        {
            Check(WindowFromPoint(_secondTarget)==_hwnd,"Second target is not inside the isolated window.");
            _target=_secondTarget;
        }
        send(batch);
        switch(step)
        {
            case 0:WaitFor(()=>AtTarget()&&Focused()&&Volatile.Read(ref _moves)>0&&Volatile.Read(ref _downs)==1&&Volatile.Read(ref _ups)==1,"First move and click in one batch did not reach the isolated screen.");break;
            case 1:WaitFor(()=>AtTarget()&&Focused()&&Volatile.Read(ref _downs)==2&&Volatile.Read(ref _ups)==2,"Probe did not receive click and foreground.");break;
            case 2:WaitFor(()=>Volatile.Read(ref _wheel)==120,"Probe did not receive remote wheel delta.");break;
            case 3:WaitFor(()=>Down(F13)&&Volatile.Read(ref _keyDown)==1,"Probe did not receive F13 down.");break;
            case 4:WaitFor(()=>!Down(F13)&&Volatile.Read(ref _keyUp)==1,"Release-all did not release the held key.");break;
            case 5:WaitFor(()=>Down(F13)&&Volatile.Read(ref _keyDown)==2,"Probe did not receive final held key.");break;
        }
        if(step==4)Console.WriteLine("PASS real remote mouse coordinates, click, wheel, F13 and release-all on isolated virtual display.");
    }
    public void SendLatency(int step,InputBatch batch,Action<InputBatch> send)
    {
        Check(_latency&&SafeTarget()&&AtTarget()&&Focused()&&!OtherKeysDown()&&!Down(F13),
            "Marker window lost exclusive input target; no input injected.");
        Check(Volatile.Read(ref _keyDown)==step-1&&Volatile.Read(ref _keyUp)==step-1,"Unexpected marker input.");
        send(batch);
        WaitFor(()=>Volatile.Read(ref _keyDown)==step&&Volatile.Read(ref _keyUp)==step&&!Down(F13),
            "Marker did not receive complete F13 tap.");
    }
    public void RestoreCursor()
    {
        if(AtTarget()&&SafeTarget()&&!OtherKeysDown())SetCursorPos(_original.X,_original.Y);
    }
    public void VerifyReleased()=>WaitFor(()=>!Down(F13)&&Volatile.Read(ref _keyUp)>=2,"Desktop stop failed to release the probe key.");
    public void Dispose(){_stop.Set();_thread.Join();_stop.Dispose();GC.KeepAlive(_proc);}

    [StructLayout(LayoutKind.Sequential)] private readonly struct Point(int x,int y){public readonly int X=x,Y=y;}
    [StructLayout(LayoutKind.Sequential)] private struct Rect{public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)] private struct LastInput{public uint Size,Time;}
    [StructLayout(LayoutKind.Sequential)] private struct Message{public nint Hwnd;public uint Id;public nuint W;public nint L;public uint Time;public Point Point;public uint Private;}
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProc(nint hwnd,uint message,nuint w,nint l);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] private struct WindowClass
    {
        public uint Size,Style;public nint Proc;public int ClsExtra,WndExtra;
        public nint Instance,Icon,Cursor,Background;
        [MarshalAs(UnmanagedType.LPWStr)]public string? MenuName,ClassName;
        public nint SmallIcon;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern ushort RegisterClassExW(ref WindowClass cls);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern bool UnregisterClassW(string cls,nint instance);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern nint CreateWindowExW(uint ex,string cls,string title,uint style,int x,int y,int w,int h,nint parent,nint menu,nint instance,nint arg);
    [DllImport("user32.dll")]private static extern nint LoadCursorW(nint instance,nint name);
    [DllImport("user32.dll")]private static extern bool ShowWindow(nint hwnd,int command);
    [DllImport("user32.dll")]private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")]private static extern nint DefWindowProcW(nint hwnd,uint msg,nuint w,nint l);
    [DllImport("user32.dll",SetLastError=true)]private static extern uint MsgWaitForMultipleObjectsEx(uint count,nint[] handles,uint timeout,uint wakeMask,uint flags);
    [DllImport("user32.dll")]private static extern bool GetClientRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")]private static extern int FillRect(nint dc,in Rect rect,nint brush);
    [DllImport("gdi32.dll")]private static extern nint GetStockObject(int index);
    [DllImport("user32.dll")]private static extern bool InvalidateRect(nint hwnd,nint rect,bool erase);
    [DllImport("user32.dll")]private static extern bool UpdateWindow(nint hwnd);
    [DllImport("user32.dll")]private static extern bool PeekMessageW(out Message msg,nint hwnd,uint min,uint max,uint remove);
    [DllImport("user32.dll")]private static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32.dll")]private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")]private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]private static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")]private static extern nint WindowFromPoint(Point p);
    [DllImport("user32.dll")]private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")]private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")]private static extern uint MapVirtualKeyW(uint code,uint mapType);
}
#endif
