using System.Runtime.InteropServices;
using NRemote.Protocol;

namespace NRemote.Core;

/// <summary>Shared integer render rectangles; both native ABIs use this exact layout.
/// Input is mapped using the same clipped rectangles, not a separate zoom calculation.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MediaViewport
{
    public uint Width, Height, FrameWidth, FrameHeight;
    public int SourceLeft, SourceTop, SourceRight, SourceBottom;
    public int DestLeft, DestTop, DestRight, DestBottom;

    public static MediaViewport Create(ViewportTransform transform, PixelSize frame, PixelSize viewport)
    {
        var c = transform.Content;
        var left = Math.Clamp(c.X, 0, viewport.Width);
        var top = Math.Clamp(c.Y, 0, viewport.Height);
        var right = Math.Clamp(c.X + c.Width, 0, viewport.Width);
        var bottom = Math.Clamp(c.Y + c.Height, 0, viewport.Height);
        return new()
        {
            Width = (uint)viewport.Width, Height = (uint)viewport.Height,
            FrameWidth = (uint)frame.Width, FrameHeight = (uint)frame.Height,
            SourceLeft = Math.Clamp((int)Math.Round((left - c.X) * frame.Width / c.Width), 0, frame.Width),
            SourceTop = Math.Clamp((int)Math.Round((top - c.Y) * frame.Height / c.Height), 0, frame.Height),
            SourceRight = Math.Clamp((int)Math.Round((right - c.X) * frame.Width / c.Width), 0, frame.Width),
            SourceBottom = Math.Clamp((int)Math.Round((bottom - c.Y) * frame.Height / c.Height), 0, frame.Height),
            DestLeft = (int)Math.Round(left), DestTop = (int)Math.Round(top),
            DestRight = (int)Math.Round(right), DestBottom = (int)Math.Round(bottom)
        };
    }

    public readonly void AppendPointer(InputBatch batch, int x, int y, PixelSize actual, Display display, InputEvent? action = null)
    {
        if (TryMap(x, y, actual, display, out var p))
        {
            var move = new InputEvent { Kind = InputKind.InputMove, X = p.X, Y = p.Y };
            if (batch.Events.Count > 0 && batch.Events[^1].Kind == InputKind.InputMove) batch.Events[^1] = move;
            else batch.Events.Add(move);
            if (action is not null) batch.Events.Add(action);
        }
        else if (action is { Kind: InputKind.InputButton, Down: false }) batch.Events.Add(action);
    }

    public readonly bool TryMap(int x, int y, PixelSize actual, Display display, out (int X, int Y) point)
    {
        point = default;
        if (!actual.Valid || Width != actual.Width || Height != actual.Height ||
            FrameWidth is < 32 or > 16384 || FrameHeight is < 32 or > 16384 ||
            display.Current is not { Width: >= 32 and <= 16384, Height: >= 32 and <= 16384 } desktop ||
            SourceLeft < 0 || SourceTop < 0 || SourceRight > FrameWidth || SourceBottom > FrameHeight ||
            SourceRight <= SourceLeft || SourceBottom <= SourceTop ||
            DestLeft < 0 || DestTop < 0 || DestRight > Width || DestBottom > Height ||
            DestRight <= DestLeft || DestBottom <= DestTop ||
            x < DestLeft || y < DestTop || x >= DestRight || y >= DestBottom)
            return false;
        long dw = DestRight - DestLeft, dh = DestBottom - DestTop;
        long sourceX = SourceLeft * dw + (x - DestLeft) * (long)(SourceRight - SourceLeft);
        long sourceY = SourceTop * dh + (y - DestTop) * (long)(SourceBottom - SourceTop);
        var px = sourceX * desktop.Width / (dw * FrameWidth);
        var py = sourceY * desktop.Height / (dh * FrameHeight);
        point = (checked(display.X + (int)Math.Min(px, desktop.Width - 1)),
                 checked(display.Y + (int)Math.Min(py, desktop.Height - 1)));
        return true;
    }
}
