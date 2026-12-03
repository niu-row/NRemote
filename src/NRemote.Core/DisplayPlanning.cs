using NRemote.Protocol;

namespace NRemote.Core;

public readonly record struct PixelSize(int Width, int Height)
{
    public bool Valid => Width is >= 32 and <= 16384 && Height is >= 32 and <= 16384;
}

public readonly record struct PixelPoint(double X, double Y);

public readonly record struct ViewRect(double X, double Y, double Width, double Height)
{
    public bool Contains(PixelPoint p) => p.X >= X && p.X < X + Width && p.Y >= Y && p.Y < Y + Height;
}

public enum ViewScaleMode { Fit, ActualPixels, Fill, Stretch, Custom }

/// <summary>
/// All inputs are physical pixels. WPF DIPs must be converted before constructing the transform.
/// Host origin is independent from the decoded frame's resolution (streaming may downscale).
/// </summary>
public sealed class ViewportTransform
{
    private readonly PixelSize _frame;
    private readonly PixelSize _desktop;
    private readonly int _originX, _originY;
    public ViewRect Content { get; }
    public ViewRect Viewport { get; }

    public ViewportTransform(PixelSize frame, PixelSize desktop, PixelSize viewport,
        int originX, int originY, ViewScaleMode mode, double zoom = 1, PixelPoint pan = default)
    {
        if (!frame.Valid || !desktop.Valid || !viewport.Valid)
            throw new ArgumentOutOfRangeException(nameof(frame), "Invalid pixel dimensions.");
        if (!double.IsFinite(zoom) || zoom is < .25 or > 4 ||
            !double.IsFinite(pan.X) || !double.IsFinite(pan.Y))
            throw new ArgumentOutOfRangeException(nameof(zoom));
        _frame = frame; _desktop = desktop; _originX = originX; _originY = originY;
        Viewport = new(0, 0, viewport.Width, viewport.Height);
        var sx = (double)viewport.Width / frame.Width;
        var sy = (double)viewport.Height / frame.Height;
        (double x, double y) = mode switch
        {
            ViewScaleMode.Fit => (Math.Min(sx, sy), Math.Min(sx, sy)),
            ViewScaleMode.ActualPixels => (1, 1),
            ViewScaleMode.Fill => (Math.Max(sx, sy), Math.Max(sx, sy)),
            ViewScaleMode.Stretch => (sx, sy),
            ViewScaleMode.Custom => (zoom, zoom),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var w = frame.Width * x;
        var h = frame.Height * y;
        var cx = (viewport.Width - w) / 2;
        var cy = (viewport.Height - h) / 2;
        // A small image is centered; a large image may pan only across its visible bounds.
        var left = w > viewport.Width ? Math.Clamp(cx + pan.X, viewport.Width - w, 0) : cx;
        var top = h > viewport.Height ? Math.Clamp(cy + pan.Y, viewport.Height - h, 0) : cy;
        Content = new(left, top, w, h);
    }

    public PixelPoint FrameToViewport(PixelPoint p) =>
        new(Content.X + p.X * Content.Width / _frame.Width,
            Content.Y + p.Y * Content.Height / _frame.Height);

    public bool TryMapToDesktop(PixelPoint p, out (int X, int Y) desktop)
    {
        desktop = default;
        if (!Viewport.Contains(p) || !Content.Contains(p)) return false;
        var x = (int)Math.Floor((p.X - Content.X) * _desktop.Width / Content.Width);
        var y = (int)Math.Floor((p.Y - Content.Y) * _desktop.Height / Content.Height);
        desktop = (checked(_originX + Math.Clamp(x, 0, _desktop.Width - 1)),
            checked(_originY + Math.Clamp(y, 0, _desktop.Height - 1)));
        return true;
    }
}

public enum ResolutionPolicy { FollowRemote, FollowControllerDisplay, FollowViewport, Custom, VirtualExtension }
public enum DisplayAction { Preserve, ChangePhysicalMode, CreateSuperScreen, CreateVirtualExtension, Unsupported }

public sealed record DisplayRequest(ResolutionPolicy Policy, PixelSize Size,
    int RefreshMilliHz, int DpiPercent, bool AllowSuperScreen);
public sealed record DisplayPlan(DisplayAction Action, DisplayMode? Mode, int DpiPercent, string Reason);

public static class DisplayPlanner
{
    public static DisplayPlan Plan(Display display, DisplayRequest request, bool virtualProviderAvailable, bool dynamic = false)
    {
        if (display.Current is null) throw new ArgumentException("Display has no active mode.", nameof(display));
        if (request.DpiPercent != 0 && request.DpiPercent is < 100 or > 500)
            throw new ArgumentOutOfRangeException(nameof(request), "DPI must be 0 (preserve) or 100–500%.");
        if (request.Policy == ResolutionPolicy.FollowRemote)
            return new(DisplayAction.Preserve, display.Current.Clone(), request.DpiPercent, "Keep remote display mode.");
        if (!request.Size.Valid || request.RefreshMilliHz is < 1000 or > 1000000)
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid target mode.");

        var desired = new DisplayMode { Width = (uint)request.Size.Width, Height = (uint)request.Size.Height,
            RefreshMillihz = (uint)request.RefreshMilliHz };
        if (request.Policy == ResolutionPolicy.VirtualExtension)
            return virtualProviderAvailable
                ? new(DisplayAction.CreateVirtualExtension, desired, request.DpiPercent, "Add virtual monitor.")
                : new(DisplayAction.Unsupported, desired, request.DpiPercent, "No independent virtual display provider is available.");

        // Super screen is an explicit workspace choice, not a fallback
        // whose behavior depends on the physical monitor's supported modes.
        if(request.AllowSuperScreen)
            return virtualProviderAvailable
                ? new(DisplayAction.CreateSuperScreen,desired,request.DpiPercent,"Use the virtual display as primary workspace.")
                : new(DisplayAction.Unsupported,desired,request.DpiPercent,"No dedicated virtual display provider is available.");

        // Windows often reports 59/60 Hz or 119/120 Hz for equivalent modes.
        var matched = display.Modes.Append(display.Current)
            .Where(x => x.Width == desired.Width && x.Height == desired.Height &&
                Math.Abs((long)x.RefreshMillihz - desired.RefreshMillihz) <= 1000)
            .OrderBy(x => Math.Abs((long)x.RefreshMillihz - desired.RefreshMillihz)).FirstOrDefault();
        if (matched is not null)
        {
            bool same = matched.Width == display.Current.Width && matched.Height == display.Current.Height &&
                Math.Abs((long)matched.RefreshMillihz - display.Current.RefreshMillihz) <= 1000;
            if (display.CanChangeMode || same && !dynamic && request.DpiPercent == 0)
                return new(same ? DisplayAction.Preserve : DisplayAction.ChangePhysicalMode,
                    matched.Clone(), request.DpiPercent, "The selected display supports the requested mode.");
        }

        return new(DisplayAction.Unsupported, desired, request.DpiPercent, "Physical monitor does not support the target mode.");
    }
}
