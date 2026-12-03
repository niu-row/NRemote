using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Mac;

[StructLayout(LayoutKind.Sequential)]
public struct MacMediaInfo { public uint Width, Height, Fps, Bitrate, Audio, Codec; }
[StructLayout(LayoutKind.Sequential)]
public struct MacMediaStats
{
    public uint State;
    public int Error;
    public ulong Frames, Bytes, Dropped, Processed;
    public readonly bool Open => State == 1 && Error == 0;
    public readonly bool Failed => State == 2 || Error != 0;
}
internal sealed class MacMediaHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public MacMediaHandle() : base(true) { }
    protected override bool ReleaseHandle() { MacMedia.Close(handle); return true; }
}
public sealed class MacMedia : IDisposable
{
    private const string Library = "libNRemote.Mac.Media.dylib";
    private readonly MacMediaHandle _handle;
    private MacMedia(MacMediaHandle handle) => _handle = handle;
    private static readonly Lazy<bool> _available = new(() =>
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(13)) return false;
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Library), out var handle)) return false;
        NativeLibrary.Free(handle); return true;
    });
    public static bool Available => _available.Value;
    [DllImport(Library)] private static extern uint nr_mac_media_codec(uint encode,uint codec,uint width,uint height,uint display);
    public static bool EncodeAvailable(MacDisplay display,VideoCodec codec)=>Available&&(codec==VideoCodec.H264Main||nr_mac_media_codec(1,(uint)codec,display.Width,display.Height,display.Id)!=0);
    public static bool DecodeAvailable(VideoCodec codec)=>Available&&(codec==VideoCodec.H264Main||nr_mac_media_codec(0,(uint)codec,0,0,0)!=0);
    [DllImport(Library)] private static extern int nr_mac_media_audio_probe(uint capture);
    [DllImport(Library)] private static extern int nr_mac_media_audio_stats(MacMediaHandle handle,out AudioMediaStats stats);
    [DllImport(Library)] private static extern int nr_mac_media_audio_mute(MacMediaHandle handle,uint muted);
    public static bool AudioAvailable(bool capture)=>Available&&nr_mac_media_audio_probe(capture?1u:0u)==0;
    public AudioMediaStats AudioStats()
    {
        MacPlatform.Check(nr_mac_media_audio_stats(_handle,out var stats),"Reading audio statistics");return stats;
    }
    public void SetMuted(bool muted)=>MacPlatform.Check(nr_mac_media_audio_mute(_handle,muted?1u:0u),"Changing local audio mute");

    [DllImport(Library)] private static extern int nr_mac_media_host(uint display,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string local,[MarshalAs(UnmanagedType.LPUTF8Str)] string remote,
        in MacMediaInfo info,out MacMediaHandle handle);
    [DllImport(Library)] private static extern int nr_mac_media_view(nint view,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string local,[MarshalAs(UnmanagedType.LPUTF8Str)] string remote,
        in MacMediaInfo info,out MacMediaHandle handle);
    [DllImport(Library)] private static extern int nr_mac_media_local(MacMediaHandle handle,[Out] byte[] data,uint capacity,out uint length);
    [DllImport(Library)] private static extern int nr_mac_media_remote(MacMediaHandle handle,byte[] data,uint length);
    [DllImport(Library)] private static extern int nr_mac_media_stats(MacMediaHandle handle,out MacMediaStats stats);
    [DllImport(Library)] private static extern int nr_mac_media_timing(MacMediaHandle handle,out MediaTiming timing);
    [DllImport(Library)] private static extern int nr_mac_media_viewport(MacMediaHandle handle,in MediaViewport viewport);
    [DllImport(Library,EntryPoint="nr_mac_media_close")] internal static extern void Close(nint handle);
    public static MacMedia Host(MacDisplay display, IPAddress local, IPAddress remote, MacMediaInfo info)
    {
        var result = nr_mac_media_host(display.Id,local.ToString(),remote.ToString(),in info,out var handle);
        if (result != 0) { handle?.Dispose(); MacPlatform.Check(result,"Starting ScreenCaptureKit/VideoToolbox host"); }
        return new(handle!);
    }
    public static MacMedia View(nint view, IPAddress local, IPAddress remote, MacMediaInfo info)
    {
        var result = nr_mac_media_view(view,local.ToString(),remote.ToString(),in info,out var handle);
        if (result != 0) { handle?.Dispose(); MacPlatform.Check(result,"Starting VideoToolbox receiver"); }
        return new(handle!);
    }
    public string LocalDescription()
    {
        var data = new byte[65536];
        MacPlatform.Check(nr_mac_media_local(_handle,data,(uint)data.Length,out var length),"Gathering ICE");
        var sdp = Encoding.ASCII.GetString(data,0,checked((int)length));
        DesktopProtocol.ValidateSdp(sdp); return sdp;
    }
    public void SetRemoteDescription(string sdp)
    {
        DesktopProtocol.ValidateSdp(sdp); var data=Encoding.ASCII.GetBytes(sdp);
        MacPlatform.Check(nr_mac_media_remote(_handle,data,(uint)data.Length),"Applying peer SDP");
    }
    public MacMediaStats Stats()
    {
        MacPlatform.Check(nr_mac_media_stats(_handle,out var result),"Reading media statistics");return result;
    }
    public MediaTiming Timing()
    {
        MacPlatform.Check(nr_mac_media_timing(_handle,out var timing),"Reading media timing");return timing;
    }
    public void SetViewport(MediaViewport viewport) => MacPlatform.Check(nr_mac_media_viewport(_handle,in viewport),"Updating video viewport");
    public void Dispose() => _handle.Dispose();
}

[StructLayout(LayoutKind.Sequential)]
internal struct MacInputEvent { public uint Kind;public int X,Y;public uint Code,Down,Extended;public int Wheel; }
internal sealed class MacInputHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public MacInputHandle() : base(true) { }
    protected override bool ReleaseHandle() { MacInput.Close(handle); return true; }
}
internal sealed class MacInput : IDisposable
{
    private readonly MacInputHandle _handle;
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_input_open(in MacDisplay display,out MacInputHandle handle);
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_input_send(MacInputHandle handle,[In] MacInputEvent[] events,uint count);
    [DllImport(MacPlatform.Library,EntryPoint="nr_mac_input_close")] internal static extern void Close(nint handle);
    public MacInput(MacDisplay display) => MacPlatform.Check(nr_mac_input_open(in display,out _handle),"Opening authorized macOS input lease");
    public void Send(InputBatch batch)
    {
        DesktopProtocol.Validate(batch);
        var events=batch.Events.Select(e=>new MacInputEvent {Kind=(uint)e.Kind,X=e.X,Y=e.Y,Code=e.Code,
            Down=e.Down?1u:0u,Extended=e.Extended?1u:0u,Wheel=e.Wheel}).ToArray();
        MacPlatform.Check(nr_mac_input_send(_handle,events,(uint)events.Length),"Applying authorized remote input");
    }
    public void Dispose()=>_handle.Dispose();
}
