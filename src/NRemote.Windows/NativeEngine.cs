using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NRemote.Protocol;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeMode
{
    public uint Width, Height, RefreshMilliHz;
    public readonly DisplayMode ToProtocol() => new()
    {
        Width = Width, Height = Height, RefreshMillihz = RefreshMilliHz
    };
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeDisplay
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Id;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
    public int X, Y;
    public NativeMode Current;
    public uint DpiX, DpiY, Primary, ModeCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct CaptureFrameInfo
{
    public uint Width, Height, Rotation, AccumulatedFrames;
    public long PresentQpc;
}

[StructLayout(LayoutKind.Sequential)]
public struct CodecInventory
{
    public uint H264HardwareEncoders, H264HardwareDecoders;
    public uint HevcHardwareEncoders, HevcHardwareDecoders;
    public uint H264SoftwareEncoders, H264SoftwareDecoders;
    public uint HevcSoftwareEncoders, HevcSoftwareDecoders;
}

internal sealed class DisplaySnapshotHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public DisplaySnapshotHandle() : base(true) { }
    protected override bool ReleaseHandle() { NativeMethods.nr_display_snapshot_close(handle); return true; }
}

internal sealed class CaptureHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public CaptureHandle() : base(true) { }
    protected override bool ReleaseHandle() { NativeMethods.nr_capture_close(handle); return true; }
}

internal static class NativeMethods
{
    private const string Dll = "NRemote.Native.dll";
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_display_snapshot_open(out DisplaySnapshotHandle snapshot);
    [DllImport(Dll, ExactSpelling = true)] internal static extern void nr_display_snapshot_close(IntPtr snapshot);
    [DllImport(Dll, ExactSpelling = true)] internal static extern uint nr_display_count(DisplaySnapshotHandle snapshot);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_display_get(DisplaySnapshotHandle snapshot, uint index, out NativeDisplay display);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_display_mode_get(DisplaySnapshotHandle snapshot, uint display, uint index, out NativeMode mode);
    [DllImport(Dll, ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern int nr_display_id_for_window(IntPtr hwnd, StringBuilder id, uint capacity);
    [DllImport(Dll, ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern int nr_capture_open(string displayId, out CaptureHandle capture);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_capture_next(CaptureHandle capture, uint timeoutMs, out CaptureFrameInfo frame);
    [DllImport(Dll, ExactSpelling = true)] internal static extern void nr_capture_close(IntPtr capture);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_codec_probe(out CodecInventory probe);
}

public static class WindowsDisplayCatalog
{
    public static Display[] Read()
    {
        Marshal.ThrowExceptionForHR(NativeMethods.nr_display_snapshot_open(out var snapshot));
        using (snapshot)
        {
            var displays = new List<Display>();
            for (uint i = 0; i < NativeMethods.nr_display_count(snapshot); ++i)
            {
                Marshal.ThrowExceptionForHR(NativeMethods.nr_display_get(snapshot, i, out var d));
                var display = new Display
                {
                    Id = d.Id, Name = d.Name, X = d.X, Y = d.Y, Current = d.Current.ToProtocol(),
                    DpiX = d.DpiX, DpiY = d.DpiY, Primary = d.Primary != 0
                };
                for (uint j = 0; j < d.ModeCount; j++)
                {
                    Marshal.ThrowExceptionForHR(NativeMethods.nr_display_mode_get(snapshot, i, j, out var mode));
                    display.Modes.Add(mode.ToProtocol());
                }
                displays.Add(display);
            }
            return displays.ToArray();
        }
    }

    public static Display? ForWindow(IntPtr hwnd)
    {
        var id = new StringBuilder(32);
        Marshal.ThrowExceptionForHR(NativeMethods.nr_display_id_for_window(hwnd, id, (uint)id.Capacity));
        var displays = Read();
        return displays.FirstOrDefault(x => string.Equals(x.Id, id.ToString(), StringComparison.OrdinalIgnoreCase))
            ?? displays.FirstOrDefault(x => x.Primary);
    }

    public static Capabilities Capabilities()
    {
        var caps = new Capabilities
        {
            DesktopStreaming = true, VirtualDisplay = false, DpiChange = false, SystemAudio = NativeMedia.AudioAvailable(true),
            HostOs = Environment.OSVersion.VersionString
        };
        var displays = Read();
        if (DisplayGuardProtocol.Available && !DisplayGuardProtocol.RecoveryPending)
        {
            try
            {
                var topology = DisplayTopology.Read();
                caps.DisplayConfiguration = false;
                caps.VirtualDisplay = topology.Count(x => x.Active == 0 && x.ManagedVirtual != 0 && x.MutableMode != 0) == 1;
                caps.DisplayConfiguration = caps.VirtualDisplay;
                foreach (var display in displays)
                {
                    var matches = topology.Where(x => DisplayTopology.IsCurrent(x, display.Id)).ToArray();
                    if (matches.Length != 1) continue;
                    var state = matches[0];
                    display.ManagedVirtual = state.ManagedVirtual != 0;
                    display.CanChangeMode = state.MutableMode != 0;
                    display.CanChangeDpi = state.DpiSupported != 0;
                    DisplayTopology.DescribeScales(display,state);
                    caps.DpiChange |= display.CanChangeDpi;
                    caps.DisplayConfiguration |= display.CanChangeMode;
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                caps.DisplayConfiguration = false;
                caps.VirtualDisplay = false;
                caps.DpiChange = false;
            }
        }
        foreach (var display in displays)
        {
            display.HevcMain=NativeMedia.EncodeAvailable(display,VideoCodec.HevcMain);
            display.Hevc444=NativeMedia.EncodeAvailable(display,VideoCodec.Hevc444);
            display.HevcHdr10=NativeMedia.EncodeAvailable(display,VideoCodec.HevcHdr10);
        }
        caps.Displays.AddRange(displays);
        return caps;
    }
}

public static class WindowsCodecInventory
{
    public static CodecInventory Read()
    {
        Marshal.ThrowExceptionForHR(NativeMethods.nr_codec_probe(out var probe));
        return probe;
    }
}

/// <summary>DXGI acquisition is thread-affine. Frames remain GPU textures; no pixels enter managed memory.</summary>
public sealed class DesktopCapture : IDisposable
{
    private readonly CaptureHandle _capture;
    private readonly int _thread = Environment.CurrentManagedThreadId;

    public DesktopCapture(string displayId)
    {
        Marshal.ThrowExceptionForHR(NativeMethods.nr_capture_open(displayId, out _capture));
    }

    public bool TryAcquire(uint timeoutMs, out CaptureFrameInfo info)
    {
        if (Environment.CurrentManagedThreadId != _thread)
            throw new InvalidOperationException("Capture must be used on its owning thread.");
        var hr = NativeMethods.nr_capture_next(_capture, timeoutMs, out info);
        Marshal.ThrowExceptionForHR(hr);
        return hr == 0;
    }

    public void Dispose() => _capture.Dispose();
}
