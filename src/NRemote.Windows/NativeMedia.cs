using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential)]
public struct MediaInfo
{
    public uint Width, Height, Fps, Bitrate, Audio, Codec, Cursorless;
}

[StructLayout(LayoutKind.Sequential)]
public struct MediaStats
{
    public uint State;
    public int Error;
    public ulong Frames, Bytes, Dropped, Processed;
    public uint FailureStage;
    public int LastError;
    public readonly bool Open => State == 1 && Error >= 0;
    public readonly bool Failed => State == 2 || Error < 0;
}

internal sealed class MediaHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public MediaHandle() : base(true) { }
    protected override bool ReleaseHandle() { MediaNative.nr_media_close(handle); return true; }
}

internal static class MediaNative
{
    private const string Dll = "NRemote.Native.dll";
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_host_open([MarshalAs(UnmanagedType.LPWStr)] string displayId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string local, [MarshalAs(UnmanagedType.LPUTF8Str)] string remote,
        uint fps, uint bitrate, uint audio, uint codec, uint cursorless, out MediaHandle handle, out MediaInfo info);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_view_open(nint window,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string local, [MarshalAs(UnmanagedType.LPUTF8Str)] string remote,
        in MediaInfo info, out MediaHandle handle);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_local_description(MediaHandle media, [Out] byte[] output, uint capacity, out uint length);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_remote_description(MediaHandle media, byte[] input, uint length);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_stats(MediaHandle media, out MediaStats stats);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_timing(MediaHandle media, out MediaTiming timing);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int nr_media_viewport(MediaHandle media, in MediaViewport viewport);
    [DllImport(Dll, ExactSpelling = true)]
    internal static extern void nr_media_close(nint handle);
    [DllImport(Dll, ExactSpelling = true)] internal static extern uint nr_video_encode([MarshalAs(UnmanagedType.LPWStr)] string display,uint width,uint height,uint codec);
    [DllImport(Dll, ExactSpelling = true)] internal static extern uint nr_video_decode(uint width,uint height,uint codec,nint window);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_media_audio_probe(uint capture);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_media_audio_stats(MediaHandle handle, out AudioMediaStats stats);
    [DllImport(Dll, ExactSpelling = true)] internal static extern int nr_media_audio_mute(MediaHandle handle, uint muted);
}

public sealed class NativeMedia : IDisposable
{
    private readonly MediaHandle _handle;
    private NativeMedia(MediaHandle handle, MediaInfo info) { _handle = handle; Info = info; }
    public MediaInfo Info { get; }

    public static bool EncodeAvailable(Display display, VideoCodec codec) =>
        codec == VideoCodec.H264Main || MediaNative.nr_video_encode(display.Id, display.Current.Width, display.Current.Height,(uint)codec) != 0;
    public static bool DecodeAvailable(uint width, uint height, VideoCodec codec,nint window=0) =>
        codec == VideoCodec.H264Main || MediaNative.nr_video_decode(width,height,(uint)codec,window) != 0;
    public static bool AudioAvailable(bool capture)
    {
        try { return MediaNative.nr_media_audio_probe(capture ? 1u : 0u) >= 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }
    public AudioMediaStats AudioStats()
    {
        Marshal.ThrowExceptionForHR(MediaNative.nr_media_audio_stats(_handle, out var stats));
        return stats;
    }
    public void SetMuted(bool muted) => Marshal.ThrowExceptionForHR(MediaNative.nr_media_audio_mute(_handle, muted ? 1u : 0u));
    public static NativeMedia OpenHost(string displayId, IPAddress local, IPAddress remote, uint fps, uint bitrate, bool audio = false, VideoCodec codec = VideoCodec.H264Main, bool cursorless = false)
    {
        var hr = MediaNative.nr_media_host_open(displayId, local.ToString(), remote.ToString(), fps, bitrate, audio ? 1u : 0u, (uint)codec, cursorless?1u:0u,
            out var handle, out var info);
        if (hr < 0) { handle?.Dispose(); Marshal.ThrowExceptionForHR(hr); }
        return new(handle!, info);
    }

    public static NativeMedia OpenView(nint window, IPAddress local, IPAddress remote, DesktopOffer offer)
    {
        var info = new MediaInfo { Width = offer.Width, Height = offer.Height, Fps = offer.Fps, Bitrate = offer.Bitrate, Audio = offer.AudioGranted ? 1u : 0u, Codec = (uint)offer.Codec };
        var hr = MediaNative.nr_media_view_open(window, local.ToString(), remote.ToString(), in info, out var handle);
        if (hr < 0) { handle?.Dispose(); Marshal.ThrowExceptionForHR(hr); }
        return new(handle!, info);
    }

    public string LocalDescription()
    {
        var bytes = new byte[65536];
        Marshal.ThrowExceptionForHR(MediaNative.nr_media_local_description(_handle, bytes, (uint)bytes.Length, out var length));
        var result = Encoding.ASCII.GetString(bytes, 0, checked((int)length));
        DesktopProtocol.ValidateSdp(result);
        return result;
    }

    public void SetRemoteDescription(string sdp)
    {
        DesktopProtocol.ValidateSdp(sdp);
        var bytes = Encoding.ASCII.GetBytes(sdp);
        Marshal.ThrowExceptionForHR(MediaNative.nr_media_remote_description(_handle, bytes, (uint)bytes.Length));
    }

    public MediaStats Stats()
    {
        Marshal.ThrowExceptionForHR(MediaNative.nr_media_stats(_handle, out var stats));
        return stats;
    }

    public MediaTiming Timing()
    {
        Marshal.ThrowExceptionForHR(MediaNative.nr_media_timing(_handle, out var timing));
        return timing;
    }

    public void SetViewport(MediaViewport viewport) =>
        Marshal.ThrowExceptionForHR(MediaNative.nr_media_viewport(_handle, in viewport));

    public void Dispose() => _handle.Dispose();
}

public sealed class WindowsDesktopSession : IHostDesktopSession
{
    private NativeMedia? _media;
    private InputLease? _input;
    private readonly IDisplayLease? _displayGuard;
    private readonly DesktopStart _approved;
    private readonly IPAddress _local, _remote;
    private bool _answered, _disposed;
    private long _lastResize;
    public DesktopOffer Offer { get; private set; }
    public MediaTiming Timing() => _media?.Timing() ?? default;
    public bool IsHealthy
    {
        get
        {
            if (_disposed || _media is null) return false;
            var stats = _media.Stats();
            if (stats.Failed)
            {
                System.Diagnostics.Trace.TraceWarning("Desktop media failed: generation {0}, stage {1}, HRESULT 0x{2:X8}, last 0x{3:X8}.",
                    Offer.Generation, stats.FailureStage, stats.Error, stats.LastError);
                return false;
            }
            if (_displayGuard is not null && !_displayGuard.Healthy)
            {
                System.Diagnostics.Trace.TraceWarning("Display lease ended: generation {0}.", Offer.Generation);
                return false;
            }
            return true;
        }
    }

    private WindowsDesktopSession(NativeMedia media, DesktopOffer offer, InputLease? input,
        IDisplayLease? guard, DesktopStart approved, IPAddress local, IPAddress remote)
    {
        _media = media; Offer = offer; _input = input; _displayGuard = guard;
        _approved = approved.Clone(); _local = local; _remote = remote;
    }

    private static Display ReadLeasedDisplay(IDisplayLease guard)
    {
        var state = guard.State;
        var current = WindowsDisplayCatalog.Read().SingleOrDefault(x => x.Id == state.Source)
            ?? throw new InvalidOperationException("The leased display is not available for capture.");
        if (current.Current.Width != state.Mode.Width || current.Current.Height != state.Mode.Height ||
            Math.Abs((long)current.Current.RefreshMillihz - state.Mode.RefreshMilliHz) > 1000 ||
            current.X != state.X || current.Y != state.Y)
            throw new InvalidOperationException("The desktop changed after applying the display lease.");
        current.ManagedVirtual = state.ManagedVirtual != 0;
        current.CanChangeMode = state.MutableMode != 0;
        current.CanChangeDpi = state.DpiSupported != 0;
        DisplayTopology.DescribeScales(current,state);
        return current;
    }

    private static (NativeMedia Media, DesktopOffer Offer, InputLease? Input) OpenMedia(
        Display display, DesktopStart request, IPAddress local, IPAddress remote,
        bool virtualUsed, bool configured, bool dynamic, uint generation, bool inputGranted, CancellationToken ct)
    {
        NativeMedia? media = null;
        InputLease? input = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var fps = Math.Min(request.Fps, Math.Max(1, display.Current.RefreshMillihz / 1000));
            media = NativeMedia.OpenHost(display.Id, local, remote, fps, request.Bitrate, request.RequestAudio, request.Codec,request.RequestSeparateCursor&&inputGranted);
            if (media.Info.Width != display.Current.Width || media.Info.Height != display.Current.Height)
                throw new InvalidOperationException("Display size changed during media initialization.");
            var offer = new DesktopOffer
            {
                Accepted = true, Codec = request.Codec, Display = display, Width = media.Info.Width, Height = media.Info.Height,
                Fps = media.Info.Fps, Bitrate = media.Info.Bitrate, Sdp = media.LocalDescription(),
                InputGranted = inputGranted, ClipboardGranted = request.RequestClipboard, AudioGranted = request.RequestAudio, VirtualDisplayUsed = virtualUsed, ConfigurationApplied = configured,
                DynamicFollow = dynamic, Generation = generation, ScaleGranted = request.RequestScale, SeparateCursor = media.Info.Cursorless!=0
            };
            if (inputGranted) input = new InputLease(display);
            ct.ThrowIfCancellationRequested();
            DesktopProtocol.Validate(offer, request);
            var result = (media, offer, input);
            media = null; input = null;
            return result;
        }
        finally { try { input?.Dispose(); } finally { media?.Dispose(); } }
    }

    public static Task<IHostDesktopSession?> StartAsync(DesktopStart request, ConnectionApproval peer,
        IPAddress local, IPAddress remote, DesktopApprovalHandler approve, CancellationToken ct) =>
        StartAsync(request, peer, local, remote, approve, new GuardDisplayLeaseProvider(), ct);

    internal static async Task<IHostDesktopSession?> StartAsync(DesktopStart request, ConnectionApproval peer,
        IPAddress local, IPAddress remote, DesktopApprovalHandler approve, IDisplayLeaseProvider leaseProvider, CancellationToken ct)
    {
        DesktopProtocol.Validate(request);
        var capabilities = WindowsDisplayCatalog.Capabilities();
        if (request.RequestAudio && !capabilities.SystemAudio) throw new InvalidOperationException("System audio capture endpoint unavailable.");
        var display = capabilities.Displays.FirstOrDefault(x => x.Id == request.DisplayId)
            ?? throw new InvalidOperationException("Selected display is no longer active.");
        if (!VideoQuality.CanEncode(display,request.Codec)) throw new InvalidOperationException("Requested encoder unavailable on the selected display adapter.");
        if (request.RequestScale && display.Scales.Count < 2)
            throw new InvalidOperationException("Restorable system scaling is unavailable on this display.");
        var desired = DesktopProtocol.ToDisplayRequest(request, display);
        bool dynamic = request.DisplayIntent?.DynamicFollow == true;
        var spec = leaseProvider.Prepare(display, desired, ct, dynamic || request.RequestScale);
        var effective = display.Clone();
        if (spec is { Before.Active: 1 }) effective.CanChangeMode = true;
        var plan = DisplayPlanner.Plan(effective, desired, capabilities.VirtualDisplay, dynamic);
        if (plan.Action == DisplayAction.Unsupported) throw new InvalidOperationException(plan.Reason);
        if ((dynamic || request.RequestScale) && spec is null) throw new InvalidOperationException("Live display changes require an independent display lease.");
        if (!await approve(new(peer, display, request.RequestInput, request.Fps, request.Bitrate, plan,
                dynamic, request.DisplayIntent?.FollowDpi == true, request.RequestClipboard, request.RequestAudio, request.Codec, request.RequestScale), ct)
            .WaitAsync(ct).ConfigureAwait(false)) return null;
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            IDisplayLease? guard = null;
            try
            {
                var current = WindowsDisplayCatalog.Read().FirstOrDefault(x => x.Id == display.Id)
                    ?? throw new InvalidOperationException("Display changed after approval.");
                if (current.X != display.X || current.Y != display.Y || !current.Current.Equals(display.Current))
                    throw new InvalidOperationException("Display changed after approval.");
                bool virtualUsed = spec is { Before.Active: 0 };
                if (spec is not null)
                {
                    guard = leaseProvider.Open(spec, ct);
                    current = ReadLeasedDisplay(guard);
                }
                var (media, offer, input) = OpenMedia(current, request, local, remote,
                    virtualUsed, guard is not null, dynamic, 1, request.RequestInput, ct);
                var result = new WindowsDesktopSession(media, offer, input, guard, request, local, remote);
                guard = null;
                return result;
            }
            finally { guard?.Dispose(); }
        }, ct).ConfigureAwait(false);
    }

    public Task ApplyAnswerAsync(DesktopAnswer answer, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (_answered || _media is null || answer.Generation != Offer.Generation)
                throw new InvalidOperationException("Desktop answer is not for the active media generation.");
            if (_displayGuard is not null && !_displayGuard.Healthy)
                throw new IOException("Display lease ended during media negotiation.");
            _media.SetRemoteDescription(answer.Sdp);
            _answered = true;
        }, ct);

    public CursorState ReadCursor(ulong knownShape)
    {
        if(!_answered||!Offer.SeparateCursor||_input is null)throw new InvalidOperationException("Separate cursor unavailable.");
        return _input.ReadCursor(Offer.Generation,knownShape);
    }

    public void HandleInput(InputBatch batch)
    {
        if (!_answered || _input is null || _media is null || !_media.Stats().Open ||
            batch.Generation != Offer.Generation)
            throw new InvalidOperationException("Desktop input is not ready or authorized.");
        _input.Send(batch);
    }

    public Task<DesktopOffer> ResizeAsync(DesktopResize request, CancellationToken ct)
    {
        var previous = Offer;
        var next = DesktopProtocol.ResizeRequest(_approved, previous, request);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var guard = _displayGuard ?? throw new InvalidOperationException("Display lease is unavailable.");
            if (!_answered || _media is null || !_media.Stats().Open)
                return new DesktopOffer { Accepted = false, Reason = "The current media is not ready." };
            if (_lastResize != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastResize) < TimeSpan.FromSeconds(2))
                return new DesktopOffer { Accepted = false, Reason = "Display changes are rate limited." };
            _lastResize = System.Diagnostics.Stopwatch.GetTimestamp();
            var mode = new PhysicalMode(request.Mode);
            var validation = guard.Resize(mode, request.DpiPercent, validateOnly: true);
            if (!validation.Ok) return new DesktopOffer { Accepted = false, Reason = validation.Message };
            ct.ThrowIfCancellationRequested();

            // From this point forward a failure ends the session. The original
            // display lease is still owned by the same independent process.
            _answered = false;
            CloseMedia();
            var applied = guard.Resize(mode, request.DpiPercent, validateOnly: false);
            if (!applied.Ok) throw new IOException("The display changed during resize: " + applied.Message);
            var display = ReadLeasedDisplay(guard);
            var (media, offer, input) = OpenMedia(display, next, _local, _remote,
                previous.VirtualDisplayUsed, true, previous.DynamicFollow, checked(previous.Generation + 1), previous.InputGranted, ct);
            _media = media; _input = input;
            DesktopProtocol.ValidateResizeOffer(offer, next, previous);
            Offer = offer;
            return offer;
        }, ct);
    }

    private void CloseMedia()
    {
        var input = _input; _input = null;
        var media = _media; _media = null;
        try { input?.Dispose(); }
        finally { media?.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await Task.Run(CloseMedia).ConfigureAwait(false); }
        finally { if (_displayGuard is not null) await Task.Run(_displayGuard.Dispose).ConfigureAwait(false); }
    }
}
