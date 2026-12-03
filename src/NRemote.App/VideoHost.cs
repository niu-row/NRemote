using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using NRemote.Core;

namespace NRemote.App;

internal enum PointerKind { Move, Button, Wheel }
internal readonly record struct VideoPointer(PointerKind Kind, int X, int Y, uint Code = 0, bool Down = false, int Wheel = 0);
internal readonly record struct VideoKey(uint ScanCode, bool Extended, bool Down);

internal sealed class VideoHost : HwndHost
{
    private nint _window;
    private bool _releasingCapture;
    public nint NativeWindow => _window;
    public event Action<VideoPointer>? Pointer;
    public event Action<VideoKey>? Key;
    public event Action? InputReleased;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        const uint style = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000 | 0x00010000 | 0x00000004;
        _window = CreateWindowExW(0, "STATIC", "", style, 0, 0, 1, 1, hwndParent.Handle, 0, 0, 0);
        if (_window == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new HandleRef(this, _window);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        _window = 0;
    }

    public PixelSize PhysicalSize()
    {
        return _window != 0 && GetClientRect(_window, out var rect)
            ? new PixelSize(rect.Right - rect.Left, rect.Bottom - rect.Top) : default;
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        if (_window == 0) return false;
        SetFocus(_window);
        return true;
    }

    protected override bool TranslateAcceleratorCore(ref MSG msg, ModifierKeys modifiers) =>
        HandleKey(msg.message, msg.lParam) || base.TranslateAcceleratorCore(ref msg, modifiers);

    private bool HandleKey(int msg, nint lparam)
    {
        if (msg is not (0x0100 or 0x0101 or 0x0104 or 0x0105)) return false;
        var bits = unchecked((ulong)lparam.ToInt64());
        var scan = (uint)((bits >> 16) & 0xff);
        if (scan is >= 1 and <= 127)
        {
            Key?.Invoke(new(scan, (bits & 0x01000000) != 0, msg is 0x0100 or 0x0104));
            return true;
        }
        return false;
    }

    protected override nint WndProc(nint hwnd, int msg, nint wparam, nint lparam, ref bool handled)
    {
        if (HandleKey(msg, lparam)) { handled = true; return 0; }
        if (msg is 0x0008 or 0x001F || msg == 0x0215 && !_releasingCapture) InputReleased?.Invoke(); // focus/capture loss
        int x = unchecked((short)(lparam.ToInt64() & 0xffff));
        int y = unchecked((short)((lparam.ToInt64() >> 16) & 0xffff));
        if (msg == 0x0200)
        {
            Pointer?.Invoke(new(PointerKind.Move, x, y));
            handled = true; return 0;
        }
        if (msg == 0x020A)
        {
            var point = new Point { X = x, Y = y };
            if (ScreenToClient(hwnd, ref point))
                Pointer?.Invoke(new(PointerKind.Wheel, point.X, point.Y,
                    Wheel: unchecked((short)((wparam.ToInt64() >> 16) & 0xffff))));
            handled = true; return 0;
        }
        uint code = msg switch
        {
            0x0201 or 0x0202 or 0x0203 => 1,
            0x0204 or 0x0205 or 0x0206 => 2,
            0x0207 or 0x0208 or 0x0209 => 3,
            0x020B or 0x020C or 0x020D => ((wparam.ToInt64() >> 16) & 0xffff) == 1 ? 4u : 5u,
            _ => 0
        };
        if (code != 0)
        {
            bool down = msg is 0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020B or 0x020D;
            if (down) { SetFocus(hwnd); SetCapture(hwnd); }
            Pointer?.Invoke(new(PointerKind.Button, x, y, code, down));
                        if (!down && (wparam.ToInt64() & 0x73) == 0 && GetCapture() == hwnd)
            {
                _releasingCapture = true;
                try { ReleaseCapture(); } finally { _releasingCapture = false; }
            }
            handled = true;
            return code >= 4 ? 1 : 0;
        }
        return base.WndProc(hwnd, msg, wparam, lparam, ref handled);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReleaseCapture();
}
