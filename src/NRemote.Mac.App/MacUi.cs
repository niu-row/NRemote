using NRemote.Protocol;
using System.Runtime.InteropServices;
using System.Text.Json;
using NRemote.Mac;
using NRemote.Core;

namespace NRemote.Mac.App;

internal static class MacUi
{
    private const string Library="libNRemote.Mac.Platform.dylib";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Callback(int kind,nint text,long a,long b);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VideoCallback(int kind,int x,int y,uint code,int value,nint raster);
    [DllImport(Library,EntryPoint="nr_mac_ui_run")] private static extern int RunNative(Callback callback,uint deferredIdentity);
    internal static int Run(Callback callback,bool deferredIdentity=false)=>RunNative(callback,deferredIdentity?1u:0u);
    [DllImport(Library,EntryPoint="nr_mac_ui_startup")] internal static extern void Startup(int state,[MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    [DllImport(Library,EntryPoint="nr_mac_ui_status")] internal static extern void Status([MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    [DllImport(Library,EntryPoint="nr_mac_ui_host")] internal static extern void Host(int enabled,[MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    [DllImport(Library,EntryPoint="nr_mac_ui_devices")] private static extern void SetDevices([MarshalAs(UnmanagedType.LPUTF8Str)] string json);
    [DllImport(Library,EntryPoint="nr_mac_ui_peer")] private static extern void SetPeer([MarshalAs(UnmanagedType.LPUTF8Str)] string json);
    [DllImport(Library,EntryPoint="nr_mac_ui_approve")] internal static extern void Approve(long id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,[MarshalAs(UnmanagedType.LPUTF8Str)] string message,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string allow,int persistent);
    [DllImport(Library,EntryPoint="nr_mac_ui_edit_access")] internal static extern void EditAccess(long id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,[MarshalAs(UnmanagedType.LPUTF8Str)] string options);
    [DllImport(Library,EntryPoint="nr_mac_ui_cancel_approval")] internal static extern void CancelApproval(long id);
    [DllImport(Library,EntryPoint="nr_mac_ui_quit")] internal static extern void Quit();
    [DllImport(Library,EntryPoint="nr_mac_ui_video_open")] internal static extern nint OpenVideo([MarshalAs(UnmanagedType.LPUTF8Str)] string title,VideoCallback callback);
    [DllImport(Library,EntryPoint="nr_mac_ui_video_close")] internal static extern void CloseVideo(nint view);
    [DllImport(Library,EntryPoint="nr_mac_ui_video_status")] internal static extern void VideoStatus(nint view,[MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    [DllImport(Library,EntryPoint="nr_mac_ui_video_input")] internal static extern void VideoInput(nint view,uint enabled);
    [DllImport(Library,EntryPoint="nr_mac_ui_video_cursor")]
    private static extern void SetVideoCursor(nint view,uint enabled,uint visible,uint onDisplay,int x,int y,
        ulong shape,uint width,uint height,uint hx,uint hy,byte[] rgba,uint length);
    internal static void VideoCursor(nint view,NRemote.Protocol.CursorState? state,bool enabled)
    {
        if(state is null){SetVideoCursor(view,enabled?1u:0u,1,0,0,0,0,0,0,0,0,[],0);return;}
        var bytes=state.Rgba.ToByteArray();
        SetVideoCursor(view,enabled?1u:0u,state.Visible?1u:0u,state.OnDisplay?1u:0u,state.X,state.Y,
            state.Shape,state.Width,state.Height,state.HotspotX,state.HotspotY,bytes,(uint)bytes.Length);
    }
    [DllImport(Library,EntryPoint="nr_mac_ui_video_audio")] internal static extern void VideoAudio(nint view,uint enabled,uint muted);
    [DllImport(Library,EntryPoint="nr_mac_ui_video_system_scale")] private static extern void SetVideoScale(nint view,[MarshalAs(UnmanagedType.LPUTF8Str)] string json);
    internal static void VideoScale(nint view,DesktopOffer? offer,bool enabled)
    {
        SetVideoScale(view,JsonSerializer.Serialize(new
        {
            enabled=enabled&&offer?.ScaleGranted==true,
            generation=offer?.Generation??0,
            title=offer is null?"系统缩放":"系统缩放 "+SystemScaling.Current(offer.Display),
            mode=offer?.Display.ScaleUsesModes==true,
            dynamic=offer?.DynamicFollow==true,
            options=offer?.Display.Scales.Select(s=>new {label=SystemScaling.Label(offer.Display,s),current=SystemScaling.IsCurrent(offer.Display,s)})
        }));
    }
    [DllImport(Library,EntryPoint="nr_mac_ui_video_clipboard")] internal static extern void VideoClipboard(nint view,uint enabled);
    [DllImport(Library)] private static extern int nr_mac_ui_video_size(nint view,out uint width,out uint height);
    [DllImport(Library)] private static extern int nr_mac_ui_video_display(nint view,out MacDisplay display);
    internal static PixelSize VideoSize(nint view) => nr_mac_ui_video_size(view,out var w,out var h)==0?new((int)w,(int)h):default;
    internal static MacDisplay VideoDisplay(nint view) => nr_mac_ui_video_display(view,out var d)==0?d:throw new InvalidOperationException("无法读取主控显示器。");
    [DllImport(Library,EntryPoint="nr_mac_ui_local")] internal static extern void Local(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,[MarshalAs(UnmanagedType.LPUTF8Str)] string addresses);
    internal static void Devices(IEnumerable<DiscoveredDevice> devices,Func<string,bool>? trusted=null)=>SetDevices(JsonSerializer.Serialize(devices.Select(d=>new
    {id=d.Id,name=d.Name,address=d.Address.ToString(),port=d.Port,trusted=trusted?.Invoke(d.Id)==true})));
    [DllImport(Library,EntryPoint="nr_mac_ui_trusted")] private static extern void SetTrusted([MarshalAs(UnmanagedType.LPUTF8Str)] string json);
    [DllImport(Library,EntryPoint="nr_mac_ui_engine")] private static extern void SetEngine([MarshalAs(UnmanagedType.LPUTF8Str)] string json);
    [DllImport(Library,EntryPoint="nr_mac_ui_connecting")] internal static extern void Connecting(int active);
    [DllImport(Library,EntryPoint="nr_mac_ui_viewer")] internal static extern void Viewer(int active);
    internal static void Trusted(IEnumerable<TrustedDevice> devices)=>SetTrusted(JsonSerializer.Serialize(devices.Select(d=>new
    {id=d.Id,name=d.Name,pairedAt=d.PairedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),access=d.AccessSummary})));
    internal static void Engine()
    {
        var available=MacMedia.Available;
        var permissions=MacPlatform.Permissions;
        SetEngine(JsonSerializer.Serialize(new {
            recovery=MacDisplayGuardProtocol.RecoveryPending,
            state=(MacDisplayGuardProtocol.RecoveryPending?"存在待恢复的显示租约 · ":"")+
                (available?"原生媒体组件已加载":"原生媒体组件未加载")+" · VideoToolbox / Metal"+
                (permissions.HasFlag(MacPermissions.ScreenRecording)?" · 屏幕录制已授权":" · 屏幕录制未授权"),
            displays=MacPlatform.Displays().Select(d=>new {
                id=d.WireId,name=d.Name+(d.Primary!=0?" · 主屏":""),detail=$"{d.Width} × {d.Height}  ·  {d.RefreshMillihz/1000.0:0.##} Hz",
                summary=$"缩放 {d.Dpi/96.0:P0} · {MacPlatform.Describe(d).Modes.Count} 个模式"
            })
        }));
    }
    internal static void Peer(ControlSession? peer,ControllerPreset? preset=null,bool quick=false,bool resuming=false)
    {
        var caps=peer?.Capabilities;
        SetPeer(JsonSerializer.Serialize(new {
            connected=peer is not null,quick,resuming, preset=preset is null?null:new {
                display=preset.DisplayId,fps=preset.Fps,bitrate=preset.Bitrate,codec=preset.Codec,input=preset.Input,
                clipboard=preset.Clipboard,audio=preset.Audio,policy=preset.Policy,dpi=preset.Dpi,scale=preset.Scale,superScreen=preset.SuperScreen
            }, name=peer is null?"尚未连接其他设备":peer.PeerName+" · "+caps!.HostOs,
            stream=caps?.DesktopStreaming==true&&MacMedia.Available,config=caps?.DisplayConfiguration==true,files=peer?.FilesAvailable==true,
            dpi=caps?.DpiChange==true,virtualDisplay=caps?.VirtualDisplay==true,clipboard=caps?.ClipboardText==true,audio=caps?.SystemAudio==true&&MacMedia.AudioAvailable(false),
            displays=caps?.Displays.Select(d=>new{id=d.Id,primary=d.Primary,label=$"{d.Name} · {d.Current.Width}×{d.Current.Height}",canChangeMode=d.CanChangeMode,canChangeDpi=d.CanChangeDpi,canScale=d.Scales.Count>=2,hevc=d.HevcMain&&MacMedia.DecodeAvailable(VideoCodec.HevcMain),hevc444=d.Hevc444&&MacMedia.DecodeAvailable(VideoCodec.Hevc444),hevcHdr10=d.HevcHdr10&&MacMedia.DecodeAvailable(VideoCodec.HevcHdr10)})
        }));
    }
}
