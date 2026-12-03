using System.Runtime.InteropServices;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct DesktopEncodeResult
{
    public uint Stage;
    public int Error;
    public uint Width, Height, FramesIn, FramesOut, Keyframes;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Adapter;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Encoder;
}

public static class DesktopVideoProbe
{
    [DllImport("NRemote.Native.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int nr_desktop_encode_probe(string displayId, uint fps, uint bitrate, out DesktopEncodeResult result);

    /// <summary>Read-only local capture and encoding; discards every encoded packet.</summary>
    public static DesktopEncodeResult Run(string displayId, uint fps, uint bitrate)
    {
        var hr = nr_desktop_encode_probe(displayId, fps, bitrate, out var result);
        result.Error = hr;
        return result;
    }
}
