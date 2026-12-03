using System.Net;
using System.Runtime.InteropServices;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct RtcVideoResult
{
    public uint Stage;
    public int Error;
    public uint Encoded, Received, Decoded, Rendered, ForeignCandidateRejected;
    public ulong Bytes;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Adapter;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256, ArraySubType = UnmanagedType.U1)] private byte[] _detail;
    public readonly string Detail => _detail is null ? "" : System.Text.Encoding.UTF8.GetString(_detail, 0,
        Array.IndexOf(_detail, (byte)0) is var end && end >= 0 ? end : _detail.Length);
}

public static class RtcVideoProbe
{
    [DllImport("NRemote.Native.dll", ExactSpelling = true)]
    private static extern int nr_rtc_video_probe([MarshalAs(UnmanagedType.LPUTF8Str)] string address,
        uint width, uint height, out RtcVideoResult result);

    public static RtcVideoResult Run(IPAddress address, uint width, uint height)
    {
        var hr = nr_rtc_video_probe(address.ToString(), width, height, out var result);
        result.Error = hr;
        return result;
    }
}
