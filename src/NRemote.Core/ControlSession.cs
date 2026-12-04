using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

public sealed class ControlSession : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FileTransferClient? _files;
    private readonly InputChannelClient? _input;
    private int _closed, _faulted;
    private readonly CancellationTokenSource _operationsStop = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _encryption;
    private bool _desktopActive;
    private DesktopStart? _approvedDesktop;
    private DesktopOffer? _activeOffer;

    internal ControlSession(TcpClient tcp, SslStream ssl, string peerId, string peerName, Capabilities capabilities,
        DeviceIdentity identity, TrustStore trust)
    {
        _tcp = tcp; _ssl = ssl; _encryption = ssl.SslProtocol + " / " + ssl.NegotiatedCipherSuite; PeerId = peerId; PeerName = peerName; Capabilities = capabilities;
        PeerAddress = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.ToString();
        if (capabilities.FileSessionToken.Length == FileTransferProtocol.TokenBytes)
            _files = new FileTransferClient(identity, trust, peerId, peerName,
                ((IPEndPoint)tcp.Client.LocalEndPoint!).Address, (IPEndPoint)tcp.Client.RemoteEndPoint!, capabilities.FileSessionToken);
        if(capabilities.InputSessionToken.Length==InputChannelScope.TokenBytes)
            _input=new InputChannelClient(identity,peerId,((IPEndPoint)tcp.Client.LocalEndPoint!).Address,
                (IPEndPoint)tcp.Client.RemoteEndPoint!,capabilities.InputSessionToken,_operationsStop.Token,BreakTransport);
        Capabilities.InputSessionToken=ByteString.Empty;
        // Do not expose or retain the capability in public UI-facing state.
        Capabilities.FileSessionToken = ByteString.Empty;
        ResumeToken = capabilities.ResumeToken;
        Capabilities.ResumeToken = ByteString.Empty;
    }

    internal ByteString ResumeToken { get; }
    public bool CanResume => ResumeToken.Length == 32;
    public string PeerId { get; }
    public string PeerName { get; }
    public string PeerAddress { get; }
    public Capabilities Capabilities { get; }
    public string Encryption => _encryption;
    public bool FilesAvailable => _files is not null && Volatile.Read(ref _closed) == 0 && Volatile.Read(ref _faulted) == 0;

    public Task<FileTransferResult> SendFileAsync(string path, Action<FileTransferProgress>? report = null, CancellationToken ct = default)
    {
        EnsureUsable();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return (_files ?? throw new InvalidOperationException("File transfer unavailable.")).RunAsync(path, null, report, ct);
    }
    public Task<FileTransferResult> ReceiveFileAsync(Func<FileTransferRequest, CancellationToken, Task<string?>> choose,
        Action<FileTransferProgress>? report = null, CancellationToken ct = default)
    {
        EnsureUsable();
        ArgumentNullException.ThrowIfNull(choose);
        return (_files ?? throw new InvalidOperationException("File transfer unavailable.")).RunAsync(null, choose, report, ct);
    }

    private void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        if (Volatile.Read(ref _faulted) != 0) throw new IOException("Control transport is no longer synchronized.");
    }

    private void BreakTransport()
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 0)
        {
            _input?.Abort();
            _tcp.Dispose();
        }
    }

    private async ValueTask<WireOperation?> EnterAsync(int seconds, CancellationToken ct, bool opportunistic = false)
    {
        EnsureUsable();
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _operationsStop.Token);
        bool acquired = false;
        try
        {
            if (opportunistic)
            {
                if (!await _gate.WaitAsync(0, deadline.Token).ConfigureAwait(false))
                {
                    deadline.Dispose();
                    return null;
                }
            }
            else await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            acquired = true;
            EnsureUsable();
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            return new WireOperation(this, deadline);
        }
        catch
        {
            if (acquired) _gate.Release();
            deadline.Dispose();
            throw;
        }
    }

    private sealed class WireOperation(ControlSession owner, CancellationTokenSource deadline) : IDisposable
    {
        private bool _started, _completed;
        internal CancellationToken Token => deadline.Token;
        internal ValueTask WriteAsync(Envelope message)
        {
            Token.ThrowIfCancellationRequested();
            _started = true;
            return FrameCodec.WriteAsync(owner._ssl, message, Token);
        }
        internal ValueTask<Envelope> ReadAsync() => FrameCodec.ReadAsync(owner._ssl, Token);
        internal Task<bool> ReadDecisionAsync() => SecureHandshake.ReadDecisionAsync(owner._ssl, Token);
        internal T Complete<T>(T result) { _completed = true; return result; }
        internal void Complete() => _completed = true;
        public void Dispose()
        {
            try { if (_started && !_completed) owner.BreakTransport(); }
            finally { deadline.Dispose(); owner._gate.Release(); }
        }
    }

    public async Task<TimeSpan> PingAsync(CancellationToken ct = default)
    {
        using var wire = (await EnterAsync(5, ct).ConfigureAwait(false))!;
        var nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
        var start = Stopwatch.GetTimestamp();
        await wire.WriteAsync(new Envelope { Ping = new Heartbeat { Nonce = nonce } }).ConfigureAwait(false);
        var result = await wire.ReadAsync().ConfigureAwait(false);
        if (result.PayloadCase != Envelope.PayloadOneofCase.Pong || result.Pong.Nonce != nonce)
            throw new InvalidDataException("Unexpected heartbeat response.");
        return wire.Complete(Stopwatch.GetElapsedTime(start));
    }

    public async Task<DesktopOffer> StartDesktopAsync(DesktopStart request,
        Func<DesktopOffer, IPAddress, IPAddress, CancellationToken, Task<DesktopAnswer>> createAnswer,
        CancellationToken ct = default)
    {
        DesktopProtocol.Validate(request);
        if (!Capabilities.DesktopStreaming) throw new InvalidOperationException("Desktop streaming is unavailable.");
        if (request.RequestClipboard && !Capabilities.ClipboardText)
            throw new InvalidOperationException("Peer does not support clipboard text transfer.");
        if (request.RequestAudio && !Capabilities.SystemAudio)
            throw new InvalidOperationException("Peer does not support system audio.");
        if (request.RequestScale && !Capabilities.Displays.Any(d => d.Id == request.DisplayId && d.Scales.Count >= 2))
            throw new InvalidOperationException("Peer does not offer restorable system scale changes.");
        if (!Capabilities.Displays.Any(d => d.Id == request.DisplayId && VideoQuality.CanEncode(d, request.Codec)))
            throw new InvalidOperationException("Peer display does not advertise the requested video profile.");
        using var wire = (await EnterAsync(110, ct).ConfigureAwait(false))!;
        if (_desktopActive) throw new InvalidOperationException("A desktop session is already active.");
        using var input=_input is null?null:await _input.EnterTransitionAsync(wire.Token).ConfigureAwait(false);
        await wire.WriteAsync(new Envelope { DesktopStart = request }).ConfigureAwait(false);
        var response = await wire.ReadAsync().ConfigureAwait(false);
        if (response.PayloadCase != Envelope.PayloadOneofCase.DesktopOffer)
            throw new InvalidDataException("Expected desktop offer.");
        var offer = response.DesktopOffer;
        if (!offer.Accepted) return wire.Complete(offer);
        DesktopProtocol.Validate(offer, request);
        if (offer.Generation != 1) throw new InvalidDataException("Unexpected first media generation.");
        await AnswerAsync(wire, offer, createAnswer).ConfigureAwait(false);
        if(offer.InputGranted&&input is null)throw new InvalidDataException("Missing dedicated input channel.");
        if(input is not null)await input.ActivateAsync(offer.InputGranted?offer.Generation:0,wire.Token).ConfigureAwait(false);
        _desktopActive = true;
        _approvedDesktop = request.Clone();
        _activeOffer = offer.Clone();
        return wire.Complete(offer);
    }

    private async Task AnswerAsync(WireOperation wire, DesktopOffer offer,
        Func<DesktopOffer, IPAddress, IPAddress, CancellationToken, Task<DesktopAnswer>> createAnswer)
    {
        var local = ((IPEndPoint)_tcp.Client.LocalEndPoint!).Address;
        var remote = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
        var answer = await createAnswer(offer, local, remote, wire.Token).ConfigureAwait(false);
        DesktopProtocol.ValidateSdp(answer.Sdp);
        answer.Generation = offer.Generation;
        await wire.WriteAsync(new Envelope { DesktopAnswer = answer }).ConfigureAwait(false);
        if (!await wire.ReadDecisionAsync().ConfigureAwait(false))
            throw new AuthenticationException("Desktop negotiation rejected.");
    }

    public async Task<DesktopOffer> ResizeDesktopAsync(DisplayMode mode, uint dpi,
        Func<DesktopOffer, IPAddress, IPAddress, CancellationToken, Task<DesktopAnswer>> createAnswer,
        CancellationToken ct = default, bool systemScale = false)
    {
        using var wire = (await EnterAsync(45, ct).ConfigureAwait(false))!;
        if (!_desktopActive || _approvedDesktop is null || _activeOffer is null)
            throw new InvalidOperationException("No active desktop to resize.");
        var resize = new DesktopResize { Mode = mode.Clone(), DpiPercent = dpi, Generation = _activeOffer.Generation, SystemScale = systemScale };
        var next = DesktopProtocol.ResizeRequest(_approvedDesktop, _activeOffer, resize);
        using var input=_input is null?null:await _input.EnterTransitionAsync(wire.Token).ConfigureAwait(false);
        await wire.WriteAsync(new Envelope { DesktopResize = resize }).ConfigureAwait(false);
        var response = await wire.ReadAsync().ConfigureAwait(false);
        if (response.PayloadCase != Envelope.PayloadOneofCase.DesktopOffer)
            throw new InvalidDataException("Expected resize offer.");
        var offer = response.DesktopOffer;
        if (!offer.Accepted) return wire.Complete(offer); // Preflight rejection preserves previous media.
        DesktopProtocol.ValidateResizeOffer(offer, next, _activeOffer);
        await AnswerAsync(wire, offer, createAnswer).ConfigureAwait(false);
        if(offer.InputGranted&&input is null)throw new InvalidDataException("Missing dedicated input channel.");
        if(input is not null)await input.ActivateAsync(offer.InputGranted?offer.Generation:0,wire.Token).ConfigureAwait(false);
        _activeOffer = offer.Clone();
        return wire.Complete(offer);
    }

    public Task SendInputAsync(InputBatch batch, CancellationToken ct = default)
    {
        EnsureUsable();
        DesktopProtocol.Validate(batch);
        return (_input??throw new InvalidOperationException("Remote input is not authorized.")).SendAsync(batch,ct,true);
    }

    // For the interactive viewer: return once written, with bounded
    // outstanding acknowledgements. Stop/resize automatically fence input.
    public Task QueueInputAsync(InputBatch batch,CancellationToken ct=default)
    {
        EnsureUsable();
        DesktopProtocol.Validate(batch);
        return (_input??throw new InvalidOperationException("Remote input is not authorized.")).SendAsync(batch,ct,false);
    }

    public double InputAcknowledgementMs=>_input?.AcknowledgementMs??0;

    public async Task<CursorState?> ReadCursorAsync(ulong knownShape, CancellationToken ct = default)
    {
        // Opportunistic cursor polling never queues behind another transaction.
        using var wire = await EnterAsync(5, ct, opportunistic: true).ConfigureAwait(false);
        if (wire is null || !_desktopActive || _activeOffer?.SeparateCursor != true) return null;
        await wire.WriteAsync(new Envelope { CursorQuery = new CursorQuery {
            Generation = _activeOffer.Generation, KnownShape = knownShape } }).ConfigureAwait(false);
        var result = await wire.ReadAsync().ConfigureAwait(false);
        if (result.PayloadCase != Envelope.PayloadOneofCase.CursorState)
            throw new InvalidDataException("Expected cursor state.");
        DesktopProtocol.ValidateCursor(result.CursorState, _activeOffer, knownShape);
        return wire.Complete(result.CursorState);
    }

    public async Task<ClipboardTransferResult> ExchangeClipboardAsync(string? outgoingText, CancellationToken ct = default)
    {
        var data = outgoingText is null ? ByteString.Empty : ClipboardProtocol.Encode(outgoingText);
        using var wire = (await EnterAsync(5, ct).ConfigureAwait(false))!;
        if (!_desktopActive || _activeOffer?.ClipboardGranted != true || !Capabilities.ClipboardText)
            return new(false, Reason: "Clipboard permission not granted.");
        var exchange = new ClipboardExchange { Generation = _activeOffer.Generation, Read = outgoingText is null, Utf8Text = data };
        await wire.WriteAsync(new Envelope { ClipboardExchange = exchange }).ConfigureAwait(false);
        var response = await wire.ReadAsync().ConfigureAwait(false);
        if (response.PayloadCase != Envelope.PayloadOneofCase.ClipboardResult)
            throw new InvalidDataException("Expected clipboard response.");
        return wire.Complete(ClipboardProtocol.ReadResult(response.ClipboardResult, exchange.Read));
    }

    public async Task StopDesktopAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _faulted) != 0) return;
        using var wire = (await EnterAsync(25, ct).ConfigureAwait(false))!;
        if (!_desktopActive) return;
        using var input=_input is null?null:await _input.EnterTransitionAsync(wire.Token).ConfigureAwait(false);
        await wire.WriteAsync(new Envelope { DesktopStop = new DesktopStop() }).ConfigureAwait(false);
        if (!await wire.ReadDecisionAsync().ConfigureAwait(false))
            throw new AuthenticationException("Desktop stop rejected.");
        if(input is not null)await input.ActivateAsync(0,wire.Token).ConfigureAwait(false);
        _desktopActive = false;
        _approvedDesktop = null; _activeOffer = null;
        wire.Complete();
    }

    public ValueTask DisposeAsync() => EndAsync(true);
    public ValueTask AbortAsync() => EndAsync(false);

    // The first caller owns the shutdown mode. Every caller joins the same
    // cleanup task before releasing its own resources or the device identity.
    private ValueTask EndAsync(bool graceful)
    {
        if (Interlocked.CompareExchange(ref _closed, 1, 0) == 0) _ = EndOwnedAsync(graceful);
        return new(_ended.Task);
    }

    private async Task EndOwnedAsync(bool graceful)
    {
        try
        {
            if (!graceful) BreakTransport();
            var files = _files?.CloseAsync() ?? Task.CompletedTask;
            try
            {
                if (graceful && Volatile.Read(ref _faulted) == 0)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref _faulted) == 0)
                            await FrameCodec.WriteAsync(_ssl, new Envelope { Close = new Close { Reason = "Disconnected" } },
                                deadline.Token).ConfigureAwait(false);
                    }
                    finally { _gate.Release(); }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
            finally
            {
                BreakTransport();
                var inputClose=_input?.CloseAsync()??Task.CompletedTask;
                try
                {
                    try { await _operationsStop.CancelAsync().ConfigureAwait(false); }
                    finally
                    {
                        // Join all active wire work before disposing SSL.
                        await _gate.WaitAsync().ConfigureAwait(false);
                        try { await _ssl.DisposeAsync().ConfigureAwait(false); }
                        finally { _gate.Release(); }
                    }
                }
                finally
                {
                    try { await files.ConfigureAwait(false); }
                    finally
                    {
                        try{await inputClose.ConfigureAwait(false);}
                        finally{_operationsStop.Dispose();}
                    }
                }
            }
            _ended.TrySetResult();
        }
        catch (Exception ex) { _ended.TrySetException(ex); }
    }
}
