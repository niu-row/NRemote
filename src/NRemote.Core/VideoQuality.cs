using NRemote.Protocol;

namespace NRemote.Core;

public static class VideoQuality
{
    public static string Label(VideoCodec codec) => codec switch
    {
        VideoCodec.H264Main => "H.264 Main",
        VideoCodec.HevcMain => "HEVC Main",
        VideoCodec.Hevc444 => "HEVC 4:4:4",
        VideoCodec.HevcHdr10 => "HEVC HDR10",
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    public static string PixelFormat(VideoCodec codec) => codec switch
    {
        VideoCodec.H264Main or VideoCodec.HevcMain => "SDR / 8-bit / 4:2:0",
        VideoCodec.Hevc444 => "SDR / 4:4:4 / 10-bit coded",
        VideoCodec.HevcHdr10 => "HDR / PQ BT.2020 / 10-bit / 4:2:0",
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    public static bool CanEncode(Display display, VideoCodec codec) => codec switch
    {
        VideoCodec.H264Main => true,
        VideoCodec.HevcMain => display.HevcMain,
        VideoCodec.Hevc444 => display.Hevc444,
        VideoCodec.HevcHdr10 => display.HevcHdr10,
        _ => false
    };
}
