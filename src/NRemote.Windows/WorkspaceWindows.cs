using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NRemote.Windows;

// All coordinates are physical desktop pixels or Win32 WINDOWPLACEMENT
// workspace coordinates. Never restore a reused HWND in a different process.
internal static class WorkspaceWindows
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Placement
    {
        public uint Length, Flags, ShowCommand;
        public Point Min, Max;
        public Rect Normal;
    }
    internal sealed record Snapshot(long Window, uint Pid, long Started, string Class,
        Placement Original, Rect Screen, Rect Work, uint Dpi);
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Bounds, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
    }
    private delegate bool EnumWindow(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(nint window);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassNameW(nint window, System.Text.StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint window, ref Placement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint window, in Placement placement);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window,uint attribute,out int result,int size);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out Point point);

    internal static bool CursorOn(DisplayState display) =>
        GetPhysicalCursorPos(out var point) && point.X>=display.X && point.Y>=display.Y &&
        (long)point.X<display.X+(long)display.Mode.Width && (long)point.Y<display.Y+(long)display.Mode.Height;

    internal static Snapshot ForOriginalLayout(Snapshot window,int dx,int dy)
    {
        static Rect Shift(Rect r,int x,int y) => new(){Left=r.Left+x,Right=r.Right+x,Top=r.Top+y,Bottom=r.Bottom+y};
        var placement=window.Original;
        placement.Normal=Shift(placement.Normal,dx,dy);
        // A maximized or minimized window's normal rectangle determines the
        // monitor on restoration. Do not carry a shifted maximized origin.
        placement.Max=new Point{X=-1,Y=-1};
        return window with { Original=placement,Screen=Shift(window.Screen,dx,dy),Work=Shift(window.Work,dx,dy) };
    }

    private static MonitorInfo Monitor(nint handle)
    {
        var info = new MonitorInfo { Size=(uint)Marshal.SizeOf<MonitorInfo>() };
        if (handle==0 || !GetMonitorInfoW(handle,ref info)) throw new InvalidOperationException("Workspace monitor unavailable.");
        return info;
    }
    private static string Class(nint window)
    {
        var name = new System.Text.StringBuilder(256);
        return GetClassNameW(window,name,name.Capacity)>0?name.ToString():"";
    }
    private static long Started(uint pid)
    {
        try
        {
            using var process=Process.GetProcessById(checked((int)pid));
            // Host permission prompts and recovery controls must stay local.
            if(process.ProcessName.Equals("NRemote.App",StringComparison.OrdinalIgnoreCase)||
               process.ProcessName.Equals("NRemote.DisplayGuard",StringComparison.OrdinalIgnoreCase))return 0;
            return process.StartTime.ToFileTimeUtc();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return 0; }
    }
    private static bool Matches(Snapshot s)
    {
        var window=(nint)s.Window;
        return GetWindowThreadProcessId(window,out uint pid)!=0 && pid==s.Pid &&
            Started(pid)==s.Started && Class(window)==s.Class;
    }
    internal static Snapshot[] Capture()
    {
        var list=new List<Snapshot>();
        EnumWindows((window,parameter) =>
        {
            if(!IsWindowVisible(window)||window==GetShellWindow()||GetWindow(window,4)!=0||
               (GetWindowLongPtr(window,-20).ToInt64()&0x80)!=0||GetWindowTextLengthW(window)==0||
               (DwmGetWindowAttribute(window,14,out int cloaked,sizeof(int))==0&&cloaked!=0))return true;
            var type=Class(window);
            if(type is "" or "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")return true;
            if(GetWindowThreadProcessId(window,out uint pid)==0||pid==Environment.ProcessId)return true;
            var started=Started(pid);
            if(started==0)return true;
            var placement=new Placement { Length=(uint)Marshal.SizeOf<Placement>() };
            if(!GetWindowPlacement(window,ref placement)||placement.Normal.Width<=0||placement.Normal.Height<=0)return true;
            var monitorHandle=MonitorFromWindow(window,2);
            var monitor=new MonitorInfo{Size=(uint)Marshal.SizeOf<MonitorInfo>()};
            if(monitorHandle==0||!GetMonitorInfoW(monitorHandle,ref monitor)||monitor.Work.Width<=0||monitor.Work.Height<=0)return true;
            var dpi=GetDpiForWindow(window);
            // DPI-unaware windows report 96, but their physical placement is
            // measured in our per-monitor-aware guard process.
            if(GetDpiForMonitor(monitorHandle,0,out var actual,out _)>=0&&actual>0)dpi=actual;
            list.Add(new(window.ToInt64(),pid,started,type,placement,monitor.Bounds,monitor.Work,dpi==0?96:dpi));
            return list.Count<512;
        },0);
        return list.ToArray();
    }

    internal static void Move(Snapshot[] windows,DisplayState target)
    {
        var handle=MonitorFromPoint(new Point{X=target.X+1,Y=target.Y+1},0);
        var monitor=Monitor(handle);
        if(!string.Equals(monitor.Name,target.Source,StringComparison.OrdinalIgnoreCase)||(monitor.Flags&1)==0)
            throw new InvalidOperationException("Virtual workspace is not the primary monitor.");
        uint dpi=target.DpiPercent==0?96:(uint)Math.Round(target.DpiPercent*96.0/100.0);
        foreach(var s in windows)
        {
            if(!Matches(s))continue;
            var p=s.Original;
            // WINDOWPLACEMENT uses workspace coordinates. Convert the saved
            // normal rectangle to a relative physical work-area position,
            // then clamp it to the destination work area at the new DPI.
            var scale=(double)dpi/Math.Max(1,s.Dpi);
            int width=Math.Clamp((int)Math.Round(p.Normal.Width*scale),1,monitor.Work.Width);
            int height=Math.Clamp((int)Math.Round(p.Normal.Height*scale),1,monitor.Work.Height);
            int left=Math.Clamp((int)Math.Round((p.Normal.Left-s.Screen.Left)*scale),0,monitor.Work.Width-width);
            int top=Math.Clamp((int)Math.Round((p.Normal.Top-s.Screen.Top)*scale),0,monitor.Work.Height-height);
            p.Normal=new Rect{Left=monitor.Bounds.Left+left,Top=monitor.Bounds.Top+top,
                Right=monitor.Bounds.Left+left+width,Bottom=monitor.Bounds.Top+top+height};
            p.Max=new Point{X=-1,Y=-1};
            p.Flags=(p.Flags&2)|4; // WPF_ASYNCWINDOWPLACEMENT, retain restore-to-maximized
            p.ShowCommand=p.ShowCommand switch { 1=>4u,2=>7u,_=>p.ShowCommand };
            if(!SetWindowPlacement((nint)s.Window,in p))
                Trace.TraceWarning("Workspace window could not be relocated (PID {0}).",s.Pid);
        }
    }

    internal static void Restore(Snapshot[] windows)
    {
        foreach(var s in windows)
        {
            if(!Matches(s))continue;
            var p=s.Original;
            p.Flags=(p.Flags&2)|4;
            p.ShowCommand=p.ShowCommand switch { 1=>4u,2=>7u,_=>p.ShowCommand };
            if(!SetWindowPlacement((nint)s.Window,in p))
                Trace.TraceWarning("Workspace window could not be restored (PID {0}).",s.Pid);
        }
    }
}
