using System.Runtime.InteropServices;

// The window is never visible or activated. It exists only as a real DXGI target.
internal sealed class HiddenWindow : IDisposable
{
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly TaskCompletionSource<nint> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    public nint Handle { get; }

    private readonly bool _visible;
    private readonly int _x,_y;
    public HiddenWindow(bool workspaceProbe=false,int x=0,int y=0)
    {
        _visible=workspaceProbe;_x=x;_y=y;
        _thread = new Thread(Pump) { IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        try { Handle = _ready.Task.GetAwaiter().GetResult(); }
        catch { _stop.Set(); _thread.Join(); _stop.Dispose(); throw; }
    }

    private void Pump()
    {
        var hwnd = CreateWindowExW(_visible?0u:0x08000080u, "STATIC", "NRemote verification",
            _visible?0x00CF0000u:0x80000000u,_x,_y,800,500,0,0,0,0);
        if (hwnd == 0)
        {
            _ready.TrySetException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            return;
        }
        if(_visible)ShowWindow(hwnd,4);
        _ready.SetResult(hwnd);
        try
        {
            while (!_stop.IsSet)
            {
                while (PeekMessageW(out var msg, 0, 0, 0, 1))
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
                _stop.Wait(5);
            }
        }
        finally { DestroyWindow(hwnd); }
    }

    public void Dispose() { _stop.Set(); _thread.Join(); _stop.Dispose(); }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Hwnd; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd,int command);
}
