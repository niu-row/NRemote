namespace NRemote.Core;

/// <summary>Permissions granted locally to an authenticated peer. Pairing alone grants none.</summary>
[Flags]
public enum DeviceAccess : uint
{
    None = 0,
    Connect = 1,
    View = 2,
    Input = 4,
    Clipboard = 8,
    Audio = 16,
    PhysicalMode = 32,
    VirtualDisplay = 64,
    DynamicResolution = 128,
    SystemScale = 256,
    FollowDpi = 512,
    FileRequests = 1024,
    PrimaryWorkspace = 2048,
}

public static class DeviceAuthorization
{
    public static readonly (DeviceAccess Access, string Label)[] Options =
    [
        (DeviceAccess.Connect, "允许此设备直接连接"),
        (DeviceAccess.View, "观看桌面"),
        (DeviceAccess.Input, "键盘与鼠标控制"),
        (DeviceAccess.Clipboard, "手动读写文本剪贴板"),
        (DeviceAccess.Audio, "共享系统音频"),
        (DeviceAccess.PhysicalMode, "临时修改物理显示模式"),
        (DeviceAccess.VirtualDisplay, "启用独立虚拟显示器"),
        (DeviceAccess.PrimaryWorkspace, "虚拟主屏切换及应用窗口迁移"),
        (DeviceAccess.DynamicResolution, "自动跟随分辨率与刷新率"),
        (DeviceAccess.SystemScale, "调整被控系统缩放"),
        (DeviceAccess.FollowDpi, "自动跟随系统缩放"),
        (DeviceAccess.FileRequests, "文件请求（每个文件仍需本机确认）"),
    ];
    public const DeviceAccess All = (DeviceAccess)4095;
    public const DeviceAccess AllDesktop = All & ~DeviceAccess.FileRequests;
    public const string PersistentDesktopNotice =
        "始终允许此设备远控：后续可直接连接、观看及控制键鼠，使用文本剪贴板、系统声音、物理显示调整、虚拟主屏切换及窗口迁移、虚拟扩展屏、分辨率和系统缩放跟随。无需重复批准；可在可信设备中缩减或撤销。文件仍逐项确认。";

    public static DeviceAccess Normalize(DeviceAccess access)
    {
        if ((access & ~All) != 0) return DeviceAccess.None;
        if ((access & DeviceAccess.Connect) == 0) return DeviceAccess.None;
        if ((access & DeviceAccess.View) == 0) return access & (DeviceAccess.Connect | DeviceAccess.FileRequests);
        if ((access & DeviceAccess.VirtualDisplay) == 0) access &= ~DeviceAccess.PrimaryWorkspace;
        if ((access & DeviceAccess.DynamicResolution) == 0) access &= ~DeviceAccess.FollowDpi;
        return access;
    }

    public static DeviceAccess Required(DesktopPermissionRequest request)
    {
        var access = DeviceAccess.Connect | DeviceAccess.View;
        if (request.RequestInput) access |= DeviceAccess.Input;
        if (request.RequestClipboard) access |= DeviceAccess.Clipboard;
        if (request.RequestAudio) access |= DeviceAccess.Audio;
        if (request.Configuration?.Action == DisplayAction.ChangePhysicalMode ||
            request.DynamicFollow && request.Configuration?.Action is not (DisplayAction.CreateSuperScreen or DisplayAction.CreateVirtualExtension))
            access |= DeviceAccess.PhysicalMode;
        if (request.Configuration?.Action is DisplayAction.CreateSuperScreen or DisplayAction.CreateVirtualExtension)
            access |= DeviceAccess.VirtualDisplay;
        if (request.Configuration?.Action == DisplayAction.CreateSuperScreen) access |= DeviceAccess.PrimaryWorkspace;
        if (request.DynamicFollow) access |= DeviceAccess.DynamicResolution;
        if (request.RequestScale || request.Configuration?.DpiPercent > 0 || request.FollowDpi) access |= DeviceAccess.SystemScale;
        if (request.FollowDpi) access |= DeviceAccess.FollowDpi;
        return access;
    }

    public static string Describe(DeviceAccess access) => access == DeviceAccess.None ? "仅配对，尚未长期授权" :
        string.Join("、", Options.Where(x => (access & x.Access) != 0).Select(x => x.Label));
}

public enum ApprovalChoice { Deny, Once, Always }
