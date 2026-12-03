using NRemote.Protocol;

namespace NRemote.Core;

public static class SystemScaling
{
    public static string Label(Display display,SystemScale scale) => display.ScaleUsesModes
        ? $"{scale.LogicalWidth}×{scale.LogicalHeight}  ·  {scale.DpiPercent}%  ·  采集 {scale.Mode.Width}×{scale.Mode.Height}"
        : $"{scale.DpiPercent}%  ·  逻辑 {scale.LogicalWidth}×{scale.LogicalHeight}";

    public static bool IsCurrent(Display display,SystemScale scale) =>
        scale.Mode.Equals(display.Current) &&
        Math.Round(display.DpiX*100.0/96.0)==scale.DpiPercent &&
        Math.Round(display.DpiY*100.0/96.0)==scale.DpiPercent;

    public static string Current(Display display)
    {
        uint percent=(uint)Math.Round(display.DpiX*100.0/96.0);
        if(!display.ScaleUsesModes)return $"{percent}%";
        var scale=display.Scales.FirstOrDefault(s=>IsCurrent(display,s));
        if(scale is not null)return $"{scale.LogicalWidth}×{scale.LogicalHeight}";
        return $"{Math.Round(display.Current.Width*96.0/display.DpiX):0}×{Math.Round(display.Current.Height*96.0/display.DpiY):0}";
    }
}
