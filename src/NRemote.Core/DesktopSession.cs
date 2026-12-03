using System.Net;
using NRemote.Protocol;

namespace NRemote.Core;

public sealed record DesktopPermissionRequest(ConnectionApproval Peer, Display Display, bool RequestInput,
    uint Fps, uint Bitrate, DisplayPlan? Configuration = null, bool DynamicFollow = false, bool FollowDpi = false, bool RequestClipboard = false, bool RequestAudio = false, VideoCodec Codec = VideoCodec.H264Main, bool RequestScale = false);
public delegate Task<bool> DesktopApprovalHandler(DesktopPermissionRequest request, CancellationToken ct);

public interface IHostDesktopSession : IAsyncDisposable
{
    DesktopOffer Offer { get; }
    bool IsHealthy { get; }
    Task ApplyAnswerAsync(DesktopAnswer answer, CancellationToken ct);
    void HandleInput(InputBatch batch);
    Task<DesktopOffer> ResizeAsync(DesktopResize request, CancellationToken ct);
    CursorState ReadCursor(ulong knownShape) => throw new InvalidOperationException("Separate cursor unavailable.");
}

public delegate Task<IHostDesktopSession?> HostDesktopFactory(DesktopStart request, ConnectionApproval peer,
    IPAddress localAddress, IPAddress remoteAddress, CancellationToken ct);

public static class DesktopProtocol
{
    public const uint MaxSdpLength = 64 * 1024;
    public const int MaxInputEvents = 64;

    public static void Validate(DesktopStart start)
    {
        if (start.DisplayId.Length is 0 or > 128 || start.DisplayId.Any(char.IsControl) ||
            !Enum.IsDefined(start.Codec) || start.Fps is < 1 or > 144 || start.Bitrate is < 1_000_000 or > 150_000_000)
            throw new InvalidDataException("Invalid desktop stream parameters.");
        ValidateIntent(start.DisplayIntent);
    }

    public static void Validate(DesktopOffer offer, DesktopStart request)
    {
        if (!offer.Accepted) throw new InvalidOperationException("Desktop request declined: " + offer.Reason);
        ValidateSdp(offer.Sdp);
        if (offer.Codec != request.Codec || !Enum.IsDefined(offer.Codec) ||
            offer.Generation == 0 || offer.Display is null || (!offer.VirtualDisplayUsed && offer.Display.Id != request.DisplayId) ||
            offer.Width is < 32 or > 8192 || offer.Height is < 32 or > 8192 ||
            (offer.Width & 1) != 0 || (offer.Height & 1) != 0 ||
            offer.Fps is < 1 or > 144 || offer.Fps > request.Fps ||
            offer.Bitrate is < 1_000_000 or > 150_000_000 || offer.Bitrate > request.Bitrate ||
            offer.InputGranted && !request.RequestInput ||
            offer.SeparateCursor && (!request.RequestSeparateCursor || !offer.InputGranted) ||
            offer.ClipboardGranted && !request.RequestClipboard ||
            offer.AudioGranted && !request.RequestAudio ||
            offer.ScaleGranted != request.RequestScale ||
            offer.ScaleGranted && (!offer.ConfigurationApplied || offer.Display.Scales.Count < 2) ||
            offer.Display.Current is null || offer.Display.Current.Width != offer.Width ||
            offer.Display.Current.Height != offer.Height)
            throw new InvalidDataException("Invalid negotiated desktop stream.");
        var intent = request.DisplayIntent;
        var policy = (ResolutionPolicy)(int)(intent?.Policy ?? 0);
        var allowVirtual = policy == ResolutionPolicy.VirtualExtension ||
            policy != ResolutionPolicy.FollowRemote && intent?.AllowSuperScreen == true;
        if (offer.VirtualDisplayUsed && (!allowVirtual || !offer.Display.ManagedVirtual || !offer.ConfigurationApplied) ||
            policy == ResolutionPolicy.VirtualExtension && (!offer.VirtualDisplayUsed||offer.Display.Primary) ||
            policy is not (ResolutionPolicy.FollowRemote or ResolutionPolicy.VirtualExtension) && intent?.AllowSuperScreen==true &&
                (!offer.VirtualDisplayUsed||!offer.Display.Primary) ||
            policy != ResolutionPolicy.FollowRemote && (intent?.Mode is not { } mode ||
                offer.Width != mode.Width || offer.Height != mode.Height ||
                Math.Abs((long)offer.Display.Current.RefreshMillihz - mode.RefreshMillihz) > 1000) ||
            intent is { DpiPercent: > 0 } &&
                (Math.Round(offer.Display.DpiX * 100.0 / 96.0) != intent.DpiPercent ||
                 Math.Round(offer.Display.DpiY * 100.0 / 96.0) != intent.DpiPercent) ||
            intent is null && offer.ConfigurationApplied && !offer.ScaleGranted ||
            offer.DynamicFollow && (intent?.DynamicFollow != true || !offer.ConfigurationApplied))
            throw new InvalidDataException("Negotiated display configuration differs from the approved request.");
        var caps = new Capabilities();
        caps.Displays.Add(offer.Display);
        CapabilityValidation.Validate(caps);
        if (offer.ScaleGranted && !offer.Display.Scales.Any(s => SystemScaling.IsCurrent(offer.Display,s)))
            throw new InvalidDataException("The current layout is missing from restorable scale options.");
    }

    public const int MaxCursorDimension = 128;
    public static void ValidateCursor(CursorState state, DesktopOffer offer, ulong knownShape)
    {
        if(!offer.SeparateCursor||state.Generation!=offer.Generation||
            state.OnDisplay&&(state.X<0||state.Y<0||state.X>=offer.Width||state.Y>=offer.Height)||
            (!state.OnDisplay&&(state.X!=0||state.Y!=0))||
            state.Shape==0&&(state.Width!=0||state.Height!=0||state.HotspotX!=0||state.HotspotY!=0||state.Rgba.Length!=0)||
            state.Shape!=0&&(!state.OnDisplay||!state.Visible||state.Width is <1 or >MaxCursorDimension||state.Height is <1 or >MaxCursorDimension||
                state.HotspotX>=state.Width||state.HotspotY>=state.Height||
                (state.Shape==knownShape?state.Rgba.Length!=0:state.Rgba.Length!=checked((int)(state.Width*state.Height*4)))))
            throw new InvalidDataException("Invalid separate cursor state.");
    }

    public static void ValidateIntent(DisplayIntent? intent)
    {
        if (intent is null) return;
        var policy = (ResolutionPolicy)(int)intent.Policy;
        if (intent.DynamicFollow && policy is not (ResolutionPolicy.FollowControllerDisplay or ResolutionPolicy.FollowViewport) ||
            intent.FollowDpi && (!intent.DynamicFollow || intent.DpiPercent == 0))
            throw new InvalidDataException("Invalid dynamic display authorization.");
        if (!Enum.IsDefined(policy) ||
            intent.DpiPercent != 0 && intent.DpiPercent is < 100 or > 500)
            throw new InvalidDataException("Invalid resolution policy or DPI.");
        if ((ResolutionPolicy)(int)intent.Policy != ResolutionPolicy.FollowRemote &&
            (intent.Mode is not { Width: >= 320 and <= 8192, Height: >= 200 and <= 8192,
                RefreshMillihz: >= 1000 and <= 240000 } mode ||
             (mode.Width & 1) != 0 || (mode.Height & 1) != 0))
            throw new InvalidDataException("Invalid requested desktop mode.");
    }

    public static DesktopStart ResizeRequest(DesktopStart approved, DesktopOffer active, DesktopResize resize)
    {
        if (resize.Generation != active.Generation || resize.Generation == uint.MaxValue || resize.Mode is null)
            throw new InvalidDataException("Stale display generation or missing mode.");
        var next = approved.Clone();
        if (resize.SystemScale)
        {
            if (!approved.RequestScale || !active.ScaleGranted ||
                !active.Display.Scales.Any(s => s.Mode.Equals(resize.Mode) && s.DpiPercent == resize.DpiPercent) ||
                !active.Display.ScaleUsesModes && !active.Display.Current.Equals(resize.Mode))
                throw new InvalidDataException("System scale change is not authorized or available.");
            next.DisplayIntent ??= new DisplayIntent();
            // A manual scale selection may choose a different native backing mode
            // on Quartz. Keep the approved virtual target and resolution-follow scope.
            if (next.DisplayIntent.Policy == DisplayResolutionPolicy.ResolutionKeepRemote)
                next.DisplayIntent.Policy = DisplayResolutionPolicy.ResolutionCustom;
        }
        else
        {
            if (!active.DynamicFollow || approved.DisplayIntent is not { DynamicFollow: true } intent)
                throw new InvalidDataException("Dynamic resolution changes were not authorized.");
            // A separately approved Windows scale can remain in force
            // while resolution following continues. This authorizes only
            // the already-applied DPI, not another unadvertised scale.
            bool keepScale = approved.RequestScale && active.ScaleGranted && !active.Display.ScaleUsesModes &&
                resize.DpiPercent != 0 &&
                Math.Round(active.Display.DpiX * 100.0 / 96.0) == resize.DpiPercent &&
                Math.Round(active.Display.DpiY * 100.0 / 96.0) == resize.DpiPercent;
            if (!keepScale && ((!intent.FollowDpi && resize.DpiPercent != intent.DpiPercent) ||
                (intent.FollowDpi && resize.DpiPercent == 0)))
                throw new InvalidDataException("Dynamic DPI change was not authorized.");
        }
        next.DisplayIntent.Mode = resize.Mode.Clone();
        next.DisplayIntent.DpiPercent = resize.DpiPercent;
        Validate(next);
        return next;
    }

    public static void ValidateResizeOffer(DesktopOffer offer, DesktopStart next, DesktopOffer previous)
    {
        Validate(offer, next);
        if (offer.Generation != previous.Generation + 1 || offer.DynamicFollow != previous.DynamicFollow ||
            offer.ScaleGranted != previous.ScaleGranted || offer.Display.ScaleUsesModes != previous.Display.ScaleUsesModes ||
            offer.VirtualDisplayUsed != previous.VirtualDisplayUsed ||
            offer.Display.Id != previous.Display.Id ||
            offer.Display.X != previous.Display.X || offer.Display.Y != previous.Display.Y ||
            offer.InputGranted != previous.InputGranted ||
            offer.ClipboardGranted != previous.ClipboardGranted ||
            offer.AudioGranted != previous.AudioGranted)
            throw new InvalidDataException("Resize changed the approved display or input scope.");
    }

    public static DisplayRequest ToDisplayRequest(DesktopStart request, Display display)
    {
        ValidateIntent(request.DisplayIntent);
        var intent = request.DisplayIntent;
        var policy = (ResolutionPolicy)(int)(intent?.Policy ?? 0);
        var mode = policy == ResolutionPolicy.FollowRemote ? display.Current : intent!.Mode;
        return new(policy, new((int)mode.Width, (int)mode.Height), (int)mode.RefreshMillihz,
            (int)(intent?.DpiPercent ?? 0), intent?.AllowSuperScreen == true);
    }

    public static DisplayIntent ToIntent(DisplayRequest request) => new()
    {
        Policy = (DisplayResolutionPolicy)(int)request.Policy,
        Mode = request.Policy == ResolutionPolicy.FollowRemote ? null : new DisplayMode
        {
            Width = checked((uint)request.Size.Width), Height = checked((uint)request.Size.Height),
            RefreshMillihz = checked((uint)request.RefreshMilliHz)
        },
        DpiPercent = checked((uint)request.DpiPercent), AllowSuperScreen = request.AllowSuperScreen
    };

    public static void ValidateSdp(string sdp)
    {
        if (sdp.Length is 0 or > (int)MaxSdpLength || sdp.Any(c => c > 127 || c == '\0'))
            throw new InvalidDataException("Invalid SDP.");
    }

    public static void Validate(InputBatch batch)
    {
        if (batch.Events.Count is 0 or > MaxInputEvents)
            throw new InvalidDataException("Invalid input batch.");
        foreach (var item in batch.Events)
        {
            var valid = item.Kind switch
            {
                InputKind.InputMove => item.X is >= -262144 and <= 262144 && item.Y is >= -262144 and <= 262144,
                InputKind.InputButton => item.Code is >= 1 and <= 5,
                InputKind.InputWheel => item.Wheel is >= -1200 and <= 1200 && item.Wheel != 0,
                InputKind.InputKey => item.Code is >= 1 and <= 127,
                InputKind.InputReleaseAll => true,
                _ => false
            };
            if (!valid) throw new InvalidDataException("Invalid input event.");
        }
    }
}
