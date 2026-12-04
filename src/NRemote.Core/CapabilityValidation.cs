using NRemote.Protocol;

namespace NRemote.Core;

internal static class CapabilityValidation
{
    public static void Validate(Capabilities capabilities)
    {
        if (capabilities.HostOs.Length > 256 || capabilities.Displays.Count > 32 ||
            capabilities.FileSessionToken.Length is not (0 or FileTransferProtocol.TokenBytes) ||
            capabilities.ResumeToken.Length is not (0 or 32) ||
            capabilities.InputSessionToken.Length is not (0 or InputChannelScope.TokenBytes) ||
            !capabilities.DesktopStreaming && capabilities.InputSessionToken.Length != 0)
            throw new InvalidDataException("Host capabilities exceed limits.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var display in capabilities.Displays)
        {
            if (display.Id.Length is 0 or > 128 || display.Name.Length is 0 or > 256 ||
                display.Id.Any(char.IsControl) || display.Name.Any(char.IsControl) ||
                !ids.Add(display.Id) || display.Modes.Count > 2048 ||
                display.DpiX is < 48 or > 960 || display.DpiY is < 48 or > 960 ||
                display.X is < -262144 or > 262144 || display.Y is < -262144 or > 262144 ||
                !ValidMode(display.Current) || display.Modes.Any(x => !ValidMode(x)) ||
                display.Scales.Count > 128 || display.Scales.Any(s => !ValidScale(s) || s.Mode.RefreshMillihz != display.Current.RefreshMillihz) ||
                display.Scales.GroupBy(s => (s.Mode.Width,s.Mode.Height,s.Mode.RefreshMillihz,s.DpiPercent)).Any(g => g.Count() != 1) ||
                !display.ScaleUsesModes && display.Scales.Any(s => !s.Mode.Equals(display.Current)))
                throw new InvalidDataException("Host returned invalid display capabilities.");
        }
    }

    private static bool ValidScale(SystemScale scale) =>
        scale.Mode is { Width: >= 320 and <= 8192, Height: >= 200 and <= 8192,
            RefreshMillihz: >= 1000 and <= 240000 } mode &&
        (mode.Width & 1) == 0 && (mode.Height & 1) == 0 &&
        scale.DpiPercent is >= 100 and <= 500 &&
        scale.LogicalWidth is >= 1 and <= 8192 && scale.LogicalHeight is >= 1 and <= 8192 &&
        Math.Abs((long)scale.LogicalWidth * scale.DpiPercent - (long)mode.Width * 100) <= scale.DpiPercent / 2 &&
        Math.Abs((long)scale.LogicalHeight * scale.DpiPercent - (long)mode.Height * 100) <= scale.DpiPercent / 2;

    private static bool ValidMode(DisplayMode? mode) =>
        mode is { Width: >= 32 and <= 16384, Height: >= 32 and <= 16384,
            RefreshMillihz: >= 1000 and <= 1000000 };
}