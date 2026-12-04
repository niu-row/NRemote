using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Mac;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct MacDisplay
{
    public uint Id, Width, Height, RefreshMillihz, Dpi, Primary;
    public int X, Y;
    public double LogicalX, LogicalY, LogicalWidth, LogicalHeight;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
    public readonly DisplayMode Current => new() { Width = Width, Height = Height, RefreshMillihz = RefreshMillihz };
    public readonly string WireId => "cg:" + Id.ToString(CultureInfo.InvariantCulture);
}
[StructLayout(LayoutKind.Sequential)]
public struct MacMode { public uint Width, Height, RefreshMillihz; }

[Flags]
public enum MacPermissions : uint { None = 0, ScreenRecording = 1, Accessibility = 2 }

public static class MacPlatform
{
    internal const string Library = "libNRemote.Mac.Platform.dylib";
    [DllImport(Library)] private static extern int nr_mac_displays([Out] MacDisplay[] displays, uint capacity, out uint count);
    [DllImport(Library)] private static extern int nr_mac_modes(uint id, [Out] MacMode[] modes, uint capacity, out uint count);
    [DllImport(Library)] private static extern MacPermissions nr_mac_permissions();
    [DllImport(Library)] private static extern void nr_mac_request_permission(MacPermissions permission);

    public static string DataDirectory
    {
        get
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "NRemote");
            Directory.CreateDirectory(path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }
    internal static void Check(int code, string operation)
    {
        if (code != 0) throw new InvalidOperationException($"{operation} failed ({code}).");
    }
    public static MacPermissions Permissions => nr_mac_permissions();
    public static void RequestPermission(MacPermissions permission) => nr_mac_request_permission(permission);
    public static MacDisplay[] Displays()
    {
        var values = new MacDisplay[32];
        Check(nr_mac_displays(values, (uint)values.Length, out var count), "Enumerating active displays");
        return values[..checked((int)count)];
    }
    public static Display Describe(MacDisplay d,bool leased=false)
    {
        var display = new Display
        {
            Id = d.WireId, Name = d.Name, X = d.X, Y = d.Y, Primary = d.Primary != 0,
            Current = d.Current, DpiX = d.Dpi, DpiY = d.Dpi,
            // Physical mode changes require a restorable, independent Quartz lease.
            CanChangeMode = leased || MacDisplayGuardProtocol.CanChange(d), CanChangeDpi = false, ManagedVirtual = false, ScaleUsesModes=true
        };
        var modes = new MacMode[2048];
        if (nr_mac_modes(d.Id, modes, (uint)modes.Length, out var count) == 0)
            display.Modes.AddRange(modes.Take(checked((int)count)).Select(x => new DisplayMode
            { Width = x.Width, Height = x.Height, RefreshMillihz = x.RefreshMillihz }));
        if(display.CanChangeMode)
        {
            var scales=QuartzModeBackend.Scales(d.Id);
            if(scales.Length>=2)display.Scales.AddRange(scales);
        }
        return display;
    }
    public static Capabilities Capabilities()
    {
        var caps = new Capabilities { HostOs = "macOS " + Environment.OSVersion.Version,
            DesktopStreaming = MacMedia.Available && Permissions.HasFlag(MacPermissions.ScreenRecording) };
        caps.SystemAudio = caps.DesktopStreaming && MacMedia.AudioAvailable(true);
        foreach(var display in Displays())
        {
            var d=Describe(display);
            if(caps.DesktopStreaming)
            {
                d.HevcMain=MacMedia.EncodeAvailable(display,VideoCodec.HevcMain);
                d.Hevc444=MacMedia.EncodeAvailable(display,VideoCodec.Hevc444);
                d.HevcHdr10=MacMedia.EncodeAvailable(display,VideoCodec.HevcHdr10);
            }
            caps.Displays.Add(d);
        }
        caps.DisplayConfiguration = caps.Displays.Any(x=>x.CanChangeMode);
        return caps;
    }
}

public sealed class KeychainIdentityStore(bool interactive = true, bool requireExisting = false) : IDeviceIdentityStore
{
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_identity_load([Out] byte[] data, uint capacity, out uint count, uint interactive);
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_identity_create(byte[] data, uint count, uint interactive);
    public byte[]? Load()
    {
        var buffer = new byte[65536];
        try
        {
            var code = nr_mac_identity_load(buffer, (uint)buffer.Length, out var length, interactive ? 1u : 0u);
            if (code == 1)
            {
                if (requireExisting)
                    throw new InvalidOperationException("找不到原设备身份，但仍存在配对记录。请恢复原钥匙串身份，不会自动生成新身份。");
                return null;
            }
            if (code is -25308 or -25293 or -128)
                throw new InvalidOperationException("设备身份需要 macOS 钥匙串授权。请点击授权按钮并完成系统确认。");
            MacPlatform.Check(code, "Reading device identity from Keychain");
            return buffer[..checked((int)length)];
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    public void Create(ReadOnlySpan<byte> pfx)
    {
        var bytes = pfx.ToArray();
        try { MacPlatform.Check(nr_mac_identity_create(bytes, (uint)bytes.Length, interactive ? 1u : 0u), "Creating device identity in Keychain"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
