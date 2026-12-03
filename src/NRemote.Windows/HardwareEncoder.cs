using System.Runtime.InteropServices;
using NRemote.Protocol;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct HardwareEncodeResult
{
    public uint Stage;
    public int Error;
    public uint FramesIn, FramesOut, Bytes, Keyframes, DecodedFrames, RenderedFrames;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Adapter;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Encoder;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Decoder;
}

public static class HardwareEncoder
{
    [DllImport("NRemote.Native.dll", ExactSpelling = true)]
    private static extern int nr_video_codec_probe(uint width,uint height,uint fps,uint bitrate,uint codec,uint loopback,out HardwareEncodeResult result);
    public static HardwareEncodeResult LoopbackProbe(uint width,uint height,uint fps,uint bitrate,VideoCodec codec=VideoCodec.H264Main)
    {
        var hr=nr_video_codec_probe(width,height,fps,bitrate,(uint)codec,1,out var result);
        result.Error=hr;return result;
    }
    public static HardwareEncodeResult Probe(uint width,uint height,uint fps,uint bitrate,VideoCodec codec=VideoCodec.H264Main)
    {
        var hr=nr_video_codec_probe(width,height,fps,bitrate,(uint)codec,0,out var result);
        result.Error=hr;return result;
    }
}
