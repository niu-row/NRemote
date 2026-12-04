using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

public sealed record HostConnectionState(string Status, string? PeerName = null, string? PeerId = null);

public sealed class HostServer : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trust;
    private readonly ApprovalHandler _approve;
    private readonly Func<Capabilities> _capabilities;
    private readonly Func<IPAddress, bool> _addressPolicy;
    private readonly HostDesktopFactory? _desktopFactory;
    private readonly ITextClipboard? _clipboard;
    private readonly IFileTransferInteraction? _files;
    private FileTransferScope? _fileScope;
    private InputChannelScope? _inputScope;
    private int _controlBusy;
    private readonly object _controlGate = new();
    private bool _suspended;
    private long _admissionEpoch;
    private CancellationTokenSource? _activeControl;
    private string? _activePeer;
    private sealed record Continuation(string Id, ByteString Token, long Revision, DateTimeOffset Expires);
    private Continuation? _continuation;
    private readonly Func<ConnectionApproval, bool>? _allowFileRequests;
    private int _recoveryRequired;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private Task? _acceptLoop;
    private readonly List<Task> _connections = [];
    private int _started;
    private int _disposed;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action<HostConnectionState>? StateChanged;

    public HostServer(DeviceIdentity identity, TrustStore trust, ApprovalHandler approve,
        Func<Capabilities> capabilities, IPEndPoint? endpoint = null, Func<IPAddress, bool>? addressPolicy = null, HostDesktopFactory? desktopFactory = null, ITextClipboard? clipboard = null, IFileTransferInteraction? files = null, Func<ConnectionApproval, bool>? allowFileRequests = null)
    {
        _identity = identity; _trust = trust; _approve = approve; _capabilities = capabilities;
        _addressPolicy = addressPolicy ?? LanNetwork.IsOnLink;
        _desktopFactory = desktopFactory; _clipboard = clipboard; _files = files; _allowFileRequests = allowFileRequests;
        _listener = new TcpListener(endpoint ?? new IPEndPoint(IPAddress.Any, LanNetwork.ControlPort));
        _listener.ExclusiveAddressUse = true;
    }

    public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;
    public bool IsRunning => Volatile.Read(ref _started) == 1 && Volatile.Read(ref _disposed) == 0 && _acceptLoop is { IsCompleted: false };

    public bool CanAcceptConnections => IsRunning && !Volatile.Read(ref _suspended) && Volatile.Read(ref _recoveryRequired) == 0;

    // A system suspend is an intentional local security boundary, not a
    // transient network loss. Existing grants stay intact, but live leases,
    // continuations and handshakes from the previous awake period do not.
    public void SetSuspended(bool suspended)
    {
        lock (_controlGate)
        {
            if (_suspended == suspended || Volatile.Read(ref _disposed) != 0) return;
            Volatile.Write(ref _suspended, suspended);
            ++_admissionEpoch;
            if (suspended)
            {
                _continuation = null;
                _activeControl?.Cancel();
                if (IsRunning) StateChanged?.Invoke(new("Suspended"));
            }
            else if (IsRunning && _controlBusy == 0 && Volatile.Read(ref _recoveryRequired) == 0)
                StateChanged?.Invoke(new("Listening"));
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            throw new InvalidOperationException("Host already started.");
        try { _listener.Start(8); }
        catch { Volatile.Write(ref _started, 0); throw; }
        _trust.AccessReduced += DisconnectPeer;
        _acceptLoop = AcceptAsync(_stop.Token);
        StateChanged?.Invoke(new("Listening"));
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var remote = client.Client.RemoteEndPoint as IPEndPoint;
                // Limit simultaneous TLS handshakes and data/control
                // connections. The authenticated control role stays exclusive.
                _connections.RemoveAll(task =>
                {
                    if (!task.IsCompleted) return false;
                    _ = task.Exception; // Observe failed handlers before removing them.
                    return true;
                });
                if (remote is null || !_addressPolicy(remote.Address) || _connections.Count >= 4)
                {
                    client.Dispose();
                    continue;
                }
                long epoch;
                lock (_controlGate)
                {
                    if (_suspended || Volatile.Read(ref _recoveryRequired) != 0)
                    {
                        client.Dispose();
                        continue;
                    }
                    epoch = _admissionEpoch;
                }
                client.NoDelay = true;
                _connections.Add(RouteAsync(client, remote, epoch, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (SocketException)
        {
            _listener.Stop();
            StateChanged?.Invoke(new("ListenerFailed"));
        }
    }

    public void DisconnectPeer(string id)
    {
        lock (_controlGate)
        {
            if (string.Equals(_continuation?.Id, id, StringComparison.OrdinalIgnoreCase)) _continuation = null;
            if (string.Equals(_activePeer, id, StringComparison.OrdinalIgnoreCase)) _activeControl?.Cancel();
        }
    }

    public void DisconnectCurrent()
    {
        lock (_controlGate)
        {
            _continuation = null;
            _activeControl?.Cancel();
        }
    }

    public void CancelFileTransfer() => Volatile.Read(ref _fileScope)?.CancelCurrent();

    private async Task RouteAsync(TcpClient tcp, IPEndPoint endpoint, long epoch, CancellationToken stop)
    {
        using (tcp)
        {
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                await using var ssl = await SecureHandshake.AuthenticateServerAsync(tcp, _identity, handshake.Token).ConfigureAwait(false);
                var id = DeviceIdentity.Fingerprint(ssl.RemoteCertificate!);
                if (id == _identity.Id) throw new AuthenticationException("Self-connection rejected.");
                var first = await FrameCodec.ReadAsync(ssl, handshake.Token).ConfigureAwait(false);
                handshake.CancelAfter(Timeout.InfiniteTimeSpan);
                lock (_controlGate)
                    if (_suspended || epoch != _admissionEpoch) return;
                if (first.PayloadCase == Envelope.PayloadOneofCase.FileOpen)
                {
                    var scope = Volatile.Read(ref _fileScope);
                    if (scope is null) await FileTransferWire.WriteDecisionAsync(ssl, false, stop).ConfigureAwait(false);
                    else await scope.HandleAsync(tcp, ssl, id, first.FileOpen, stop).ConfigureAwait(false);
                    return;
                }
                if(first.PayloadCase==Envelope.PayloadOneofCase.InputOpen)
                {
                    var scope=Volatile.Read(ref _inputScope);
                    if(scope is null)await SecureHandshake.WriteDecisionAsync(ssl,false,stop).ConfigureAwait(false);
                    else await scope.HandleAsync(tcp,ssl,id,first.InputOpen,stop).ConfigureAwait(false);
                    return;
                }
                var hello = SecureHandshake.ValidateHello(first);
                using var control = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var revision = _trust.Revision(id);
                bool handled = false;
                lock (_controlGate)
                {
                    if (_suspended || epoch != _admissionEpoch || _controlBusy != 0) return;
                    _controlBusy = 1;
                    _activeControl = control; _activePeer = id;
                }
                try
                {
                    if (hello.ResumeToken.Length != 0)
                    {
                        bool permitted;
                        lock (_controlGate)
                        {
                            var grant = _continuation;
                            permitted = grant is not null && grant.Expires > DateTimeOffset.UtcNow &&
                                grant.Revision == revision && string.Equals(grant.Id, id, StringComparison.OrdinalIgnoreCase) &&
                                CryptographicOperations.FixedTimeEquals(grant.Token.Span, hello.ResumeToken.Span);
                        }
                        if (!permitted || !_trust.Allows(id, DeviceAccess.Connect)) return;
                    }
                    // A failed cleanup may leave a modified physical or virtual
                    // desktop. Require local intervention before accepting another session.
                    if (Volatile.Read(ref _recoveryRequired) == 0 && _trust.Revision(id) == revision)
                    {
                        handled = true;
                        await HandleControlAsync(tcp, ssl, endpoint, id, hello, revision, control.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    lock (_controlGate)
                    {
                        _activeControl = null; _activePeer = null;
                        _controlBusy = 0;
                        if (handled && !_suspended && Volatile.Read(ref _recoveryRequired) == 0 && !_stop.IsCancellationRequested)
                            StateChanged?.Invoke(new("Listening"));
                    }
                }
            }
            catch (Exception ex) when (FileTransferWire.ExpectedFailure(ex)) { }
        }
    }

    private async Task HandleControlAsync(TcpClient tcp, System.Net.Security.SslStream ssl,
        IPEndPoint endpoint, string id, Hello remote, long revision, CancellationToken stop)
    {
        IHostDesktopSession? desktop = null;
        FileTransferScope? fileScope = null;
        InputChannelScope? inputScope=null;
        bool cleanupFailed = false;
        bool interrupted = false;
        ByteString resumeToken = ByteString.Empty;
        bool resuming = remote.ResumeToken.Length != 0;

        async Task EndDesktopAsync()
        {
            inputScope?.Detach(false);
            var ending = desktop;
            desktop = null; // Exactly one owner disposes the session.
            if (ending is null) return;
            try { await ending.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                cleanupFailed = true;
                Volatile.Write(ref _recoveryRequired, 1);
                System.Diagnostics.Trace.TraceWarning("Desktop cleanup failed: {0}, HRESULT 0x{1:X8}, generation {2}.",
                    ex.GetType().Name, ex.HResult, ending.Offer.Generation);
                throw;
            }
        }
        try
        {
            ConnectionApproval? peer = null;
            using (var approval = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                approval.CancelAfter(TimeSpan.FromSeconds(90));
                var ct = approval.Token;
                var local = SecureHandshake.NewHello(_identity);
                await FrameCodec.WriteAsync(ssl, new Envelope { Hello = local }, ct).ConfigureAwait(false);
                var code = SecureHandshake.Code(id, _identity.Id, remote, local);
                if (!resuming && !_trust.Allows(id, DeviceAccess.Connect)) StateChanged?.Invoke(new("AwaitingApproval", remote.Name, id));
                peer = new(id, remote.Name, endpoint.Address.ToString(), code, _trust.Contains(id), resuming);
                if(!await SecureHandshake.ExchangeDecisionsAsync(ssl,
                    localToken=>_approve(peer,localToken),ct).ConfigureAwait(false))return;
                var caps = _capabilities().Clone();
                caps.DesktopStreaming &= _desktopFactory is not null;
                caps.ClipboardText = caps.DesktopStreaming && _clipboard is not null;
                caps.SystemAudio &= caps.DesktopStreaming;
                stop.ThrowIfCancellationRequested();
                if (!_trust.RememberIfCurrent(id, remote.Name, revision))
                    throw new AuthenticationException("Device authorization revoked.");
                lock (_controlGate)
                {
                    stop.ThrowIfCancellationRequested();
                    _continuation = null;
                }
                // Issued on every approved connection, but only retained for
                // an unexpected interruption and an explicit durable grant.
                resumeToken = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32));
                caps.ResumeToken = resumeToken;
                caps.InputSessionToken=ByteString.Empty;
                if(caps.DesktopStreaming)
                {
                    inputScope=new InputChannelScope(id,((IPEndPoint)tcp.Client.LocalEndPoint!).Address,
                        endpoint.Address,_trust,stop,tcp.Dispose,revision);
                    Volatile.Write(ref _inputScope,inputScope);
                    caps.InputSessionToken=inputScope.Token;
                }
                caps.FileSessionToken = ByteString.Empty;
                if (_files is not null && (_allowFileRequests?.Invoke(peer) ?? true))
                {
                    fileScope = new FileTransferScope(_files, peer,
                        ((IPEndPoint)tcp.Client.LocalEndPoint!).Address, endpoint.Address, _trust, stop);
                    Volatile.Write(ref _fileScope, fileScope);
                    caps.FileSessionToken = fileScope.Token;
                }
                await FrameCodec.WriteAsync(ssl, new Envelope { Capabilities = caps }, ct).ConfigureAwait(false);
                StateChanged?.Invoke(new("Connected", remote.Name, id));
            }

            while (!stop.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(TimeSpan.FromSeconds(desktop is null ? 30 : 10));
                var request = await FrameCodec.ReadAsync(ssl, idle.Token).ConfigureAwait(false);
                if (request.PayloadCase == Envelope.PayloadOneofCase.Close) break;
                if (!_trust.Contains(id)) throw new AuthenticationException("Device authorization revoked.");
                // A failed media pipeline must still permit an explicit stop
                // so that the original display lease can be restored.
                if (request.PayloadCase != Envelope.PayloadOneofCase.DesktopStop &&
                    (inputScope?.Failed==true||desktop is not null&&!desktop.IsHealthy))
                    throw new IOException("Desktop media session failed.");
                switch (request.PayloadCase)
                {
                    case Envelope.PayloadOneofCase.Ping:
                        await FrameCodec.WriteAsync(ssl, new Envelope { Pong = request.Ping.Clone() }, idle.Token)
                            .ConfigureAwait(false);
                        break;
                    case Envelope.PayloadOneofCase.DesktopStart:
                    {
                        DesktopProtocol.Validate(request.DesktopStart);
                        if (desktop is not null || _desktopFactory is null || peer is null ||
                            request.DesktopStart.RequestClipboard && _clipboard is null)
                        {
                            await FrameCodec.WriteAsync(ssl, new Envelope { DesktopOffer = new DesktopOffer
                                { Accepted = false, Reason = "Desktop unavailable or already active." } }, idle.Token)
                                .ConfigureAwait(false);
                            break;
                        }
                        using var negotiation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        negotiation.CancelAfter(TimeSpan.FromSeconds(100));
                        var token = negotiation.Token;
                        var localAddress = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
                        try
                        {
                            desktop = await _desktopFactory(request.DesktopStart, peer, localAddress,
                                endpoint.Address, token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or IOException or
                            System.Runtime.InteropServices.COMException or DllNotFoundException)
                        {
                            await FrameCodec.WriteAsync(ssl, new Envelope { DesktopOffer = new DesktopOffer
                                { Accepted = false, Reason = "Desktop initialization failed: " + ex.Message } }, token)
                                .ConfigureAwait(false);
                            break;
                        }
                        if (desktop is null)
                        {
                            await FrameCodec.WriteAsync(ssl, new Envelope { DesktopOffer = new DesktopOffer
                                { Accepted = false, Reason = "Desktop permission declined." } }, token)
                                .ConfigureAwait(false);
                            break;
                        }
                        if (!_trust.Contains(id)) throw new AuthenticationException("Device authorization revoked.");
                        DesktopProtocol.Validate(desktop.Offer, request.DesktopStart);
                        if (desktop.Offer.Generation != 1) throw new InvalidDataException("Unexpected first media generation.");
                        await FrameCodec.WriteAsync(ssl, new Envelope { DesktopOffer = desktop.Offer }, token)
                            .ConfigureAwait(false);
                        var answer = await FrameCodec.ReadAsync(ssl, token).ConfigureAwait(false);
                        if (answer.PayloadCase == Envelope.PayloadOneofCase.DesktopStop)
                        {
                            await EndDesktopAsync().ConfigureAwait(false);
                            await SecureHandshake.WriteDecisionAsync(ssl, true, token).ConfigureAwait(false);
                            break;
                        }
                        if (answer.PayloadCase != Envelope.PayloadOneofCase.DesktopAnswer || answer.DesktopAnswer.Generation != desktop.Offer.Generation)
                            throw new InvalidDataException("Expected SDP answer.");
                        DesktopProtocol.ValidateSdp(answer.DesktopAnswer.Sdp);
                        await desktop.ApplyAnswerAsync(answer.DesktopAnswer, token).ConfigureAwait(false);
                        if (!_trust.Contains(id)) throw new AuthenticationException("Device authorization revoked.");
                        inputScope?.Attach(desktop);
                        await SecureHandshake.WriteDecisionAsync(ssl, true, token).ConfigureAwait(false);
                        StateChanged?.Invoke(new(desktop.Offer.InputGranted ? "Controlling" : "Viewing", peer.PeerName, id));
                        break;
                    }
                    case Envelope.PayloadOneofCase.DesktopResize:
                    {
                        if (desktop is null || (request.DesktopResize.SystemScale ? !desktop.Offer.ScaleGranted : !desktop.Offer.DynamicFollow) ||
                            request.DesktopResize.Generation != desktop.Offer.Generation)
                            throw new InvalidDataException("Dynamic resizing is not authorized for this media generation.");
                        using var negotiation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        negotiation.CancelAfter(TimeSpan.FromSeconds(40));
                        var token = negotiation.Token;
                        inputScope?.Detach(true);
                        var result = await desktop.ResizeAsync(request.DesktopResize, token).ConfigureAwait(false);
                        if(!result.Accepted)inputScope?.Attach(desktop);
                        if (!_trust.Contains(id)) throw new AuthenticationException("Device authorization revoked.");
                        await FrameCodec.WriteAsync(ssl, new Envelope { DesktopOffer = result }, token).ConfigureAwait(false);
                        if (!result.Accepted) break;
                        var answer = await FrameCodec.ReadAsync(ssl, token).ConfigureAwait(false);
                        if (answer.PayloadCase != Envelope.PayloadOneofCase.DesktopAnswer ||
                            answer.DesktopAnswer.Generation != result.Generation)
                            throw new InvalidDataException("Expected next-generation SDP answer.");
                        DesktopProtocol.ValidateSdp(answer.DesktopAnswer.Sdp);
                        await desktop.ApplyAnswerAsync(answer.DesktopAnswer, token).ConfigureAwait(false);
                        if (!_trust.Contains(id)) throw new AuthenticationException("Device authorization revoked.");
                        inputScope?.Attach(desktop);
                        await SecureHandshake.WriteDecisionAsync(ssl, true, token).ConfigureAwait(false);
                        break;
                    }
                    case Envelope.PayloadOneofCase.CursorQuery:
                    {
                        var cursor=(inputScope??throw new AuthenticationException("Separate cursor is not authorized."))
                            .ReadCursor(request.CursorQuery);
                        await FrameCodec.WriteAsync(ssl,new Envelope{CursorState=cursor},idle.Token).ConfigureAwait(false);
                        break;
                    }
                    case Envelope.PayloadOneofCase.ClipboardExchange:
                    {
                        var exchange = request.ClipboardExchange;
                        ClipboardProtocol.Validate(exchange);
                        ClipboardResult result;
                        if (desktop is null || !desktop.Offer.ClipboardGranted || _clipboard is null ||
                            exchange.Generation != desktop.Offer.Generation)
                            result = new() { Reason = "Clipboard permission not granted for this desktop." };
                        else
                            result = await ClipboardProtocol.ExchangeAsync(_clipboard, exchange, idle.Token).ConfigureAwait(false);
                        if (!_trust.Contains(id)) throw new AuthenticationException("Device authorization revoked.");
                        await FrameCodec.WriteAsync(ssl, new Envelope { ClipboardResult = result }, idle.Token).ConfigureAwait(false);
                        break;
                    }
                    case Envelope.PayloadOneofCase.DesktopStop:
                        idle.CancelAfter(TimeSpan.FromSeconds(25));
                        if (desktop is not null)
                        {
                            await EndDesktopAsync().ConfigureAwait(false);
                        }
                        await SecureHandshake.WriteDecisionAsync(ssl, true, idle.Token).ConfigureAwait(false);
                        StateChanged?.Invoke(new("Connected", peer?.PeerName, id));
                        break;
                    default:
                        throw new InvalidDataException("Unsupported session command.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or AuthenticationException or OperationCanceledException
            or SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException
            or Google.Protobuf.InvalidProtocolBufferException or System.Text.Json.JsonException or System.Runtime.InteropServices.COMException or DllNotFoundException)
        {
            interrupted = !stop.IsCancellationRequested && !cleanupFailed &&
                ex is (IOException or SocketException or TimeoutException or OperationCanceledException) &&
                ex is not InvalidDataException;
            if (!stop.IsCancellationRequested && !cleanupFailed)
            {
                // Local diagnosis only. Do not log peer-provided messages,
                // credentials, SDP, clipboard content or desktop pixels.
                System.Diagnostics.Trace.TraceWarning("Control session ended: {0}, HRESULT 0x{1:X8}, generation {2}.",
                    ex.GetType().Name, ex.HResult, desktop?.Offer.Generation ?? 0);
                StateChanged?.Invoke(new("ConnectionClosed"));
            }
        }
        finally
        {
            Volatile.Write(ref _fileScope, null);
            Volatile.Write(ref _inputScope,null);
            inputScope?.Detach(false);
            var closingInput=inputScope?.DisposeAsync().AsTask();
            var closingFiles = fileScope?.DisposeAsync().AsTask();
            try
            {
                try { await EndDesktopAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or
                    OperationCanceledException or System.Runtime.InteropServices.COMException) { }
                try{if(closingInput is not null)await closingInput.ConfigureAwait(false);}
                finally{if(closingFiles is not null)await closingFiles.ConfigureAwait(false);}
            }
            finally
            {
                lock (_controlGate)
                {
                    // The old token is invalidated by explicit close, revoke,
                    // stop, failed cleanup, and successful new authentication.
                    if (interrupted && !cleanupFailed && !stop.IsCancellationRequested &&
                        resumeToken.Length == 32 && _trust.Revision(id) == revision &&
                        _trust.Allows(id, DeviceAccess.Connect))
                        _continuation = new(id, resumeToken, revision, DateTimeOffset.UtcNow.AddSeconds(45));
                    else if (resumeToken.Length != 0) _continuation = null;
                }
                if (cleanupFailed) StateChanged?.Invoke(new("DisplayRecoveryRequired"));
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0) _ = DisposeOwnedAsync();
        return new(_ended.Task);
    }

    private async Task DisposeOwnedAsync()
    {
        try
        {
            try
            {
                _trust.AccessReduced -= DisconnectPeer;
                try { await _stop.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    _listener.Stop();
                    try { if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false); }
                    finally { await Task.WhenAll(_connections).ConfigureAwait(false); }
                }
            }
            finally { _stop.Dispose(); }
            StateChanged?.Invoke(new("Stopped"));
            _ended.TrySetResult();
        }
        catch (Exception ex) { _ended.TrySetException(ex); }
    }
}
