using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

public sealed record ConnectionApproval(string PeerId, string PeerName, string Address, string VerificationCode, bool KnownDevice, bool Resuming = false);
public delegate Task<bool> ApprovalHandler(ConnectionApproval request, CancellationToken ct);

internal static class SecureHandshake
{
    private const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    public static async Task<SslStream> AuthenticateClientAsync(TcpClient client, DeviceIdentity identity,
        string? expectedId, CancellationToken ct)
    {
        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
            (_, cert, _, _) => DeviceIdentity.ValidPeerCertificate(cert, expectedId),
            (_, _, _, _, _) => identity.Certificate);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "NRemote",
                ClientCertificates = new X509CertificateCollection { identity.Certificate },
                EnabledSslProtocols = Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, ct).ConfigureAwait(false);
            Check(ssl);
            return ssl;
        }
        catch { await ssl.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public static async Task<SslStream> AuthenticateServerAsync(TcpClient client, DeviceIdentity identity,
        CancellationToken ct)
    {
        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
            (_, cert, _, _) => DeviceIdentity.ValidPeerCertificate(cert, null));
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = identity.Certificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, ct).ConfigureAwait(false);
            Check(ssl);
            return ssl;
        }
        catch { await ssl.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static void Check(SslStream ssl)
    {
        if (!ssl.IsEncrypted || !ssl.IsAuthenticated || !ssl.IsMutuallyAuthenticated ||
            ssl.RemoteCertificate is null || !DeviceIdentity.ValidPeerCertificate(ssl.RemoteCertificate, null))
            throw new AuthenticationException("Mutual device authentication failed.");
    }

    public static Hello NewHello(DeviceIdentity identity) => new()
    {
        Version = LanNetwork.ProtocolVersion,
        Name = identity.Name,
        PairingAllowed = true,
        Challenge = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32))
    };

    public static async Task<Hello> ReadHelloAsync(SslStream ssl, CancellationToken ct)
    {
        var msg = await FrameCodec.ReadAsync(ssl, ct).ConfigureAwait(false);
        return ValidateHello(msg);
    }

    public static Hello ValidateHello(Envelope msg)
    {
        if (msg.PayloadCase != Envelope.PayloadOneofCase.Hello || msg.Hello.Version != LanNetwork.ProtocolVersion ||
            msg.Hello.Name.Length is 0 or > 128 || msg.Hello.Name.Any(char.IsControl) || msg.Hello.Challenge.Length != 32 || msg.Hello.ResumeToken.Length is not (0 or 32))
            throw new InvalidDataException("Invalid peer hello or incompatible protocol.");
        return msg.Hello;
    }

    public static string Code(string controllerId, string hostId, Hello controllerHello, Hello hostHello)
    {
        var material = new byte[128];
        Convert.FromHexString(controllerId).CopyTo(material, 0);
        Convert.FromHexString(hostId).CopyTo(material, 32);
        controllerHello.Challenge.Span.CopyTo(material.AsSpan(64, 32));
        hostHello.Challenge.Span.CopyTo(material.AsSpan(96, 32));
        var hex = Convert.ToHexString(SHA256.HashData(material).AsSpan(0, 6));
        return string.Join("-", hex[..4], hex[4..8], hex[8..12]);
    }

    public static async Task WriteDecisionAsync(SslStream ssl, bool accepted, CancellationToken ct) =>
        await FrameCodec.WriteAsync(ssl, new Envelope
        {
            Decision = new Decision { Accepted = accepted, Reason = accepted ? "" : "Connection declined." }
        }, ct).ConfigureAwait(false);

    public static async Task<bool> ReadDecisionAsync(SslStream ssl, CancellationToken ct)
    {
        var message = await FrameCodec.ReadAsync(ssl, ct).ConfigureAwait(false);
        if (message.PayloadCase != Envelope.PayloadOneofCase.Decision)
            throw new InvalidDataException("Expected connection decision.");
        return message.Decision.Accepted;
    }
}

public static class SessionClient
{
    public static Task<ControlSession> ConnectAsync(DeviceIdentity identity, TrustStore trust, IPAddress address,
        int port, string? expectedId, ApprovalHandler approve, CancellationToken ct = default,
        Func<IPAddress, bool>? addressPolicy = null) =>
        ConnectCoreAsync(identity, trust, address, port, expectedId, approve, ct, addressPolicy, ByteString.Empty);

    public static Task<ControlSession> ResumeAsync(DeviceIdentity identity, TrustStore trust, ControlSession previous,
        IPAddress address, int port, CancellationToken ct = default, Func<IPAddress, bool>? addressPolicy = null)
    {
        if (!previous.CanResume || !trust.Contains(previous.PeerId))
            throw new AuthenticationException("No authorized continuation is available.");
        return ConnectCoreAsync(identity, trust, address, port, previous.PeerId,
            (peer, _) => Task.FromResult(trust.Contains(peer.PeerId)), ct, addressPolicy, previous.ResumeToken);
    }

    private static async Task<ControlSession> ConnectCoreAsync(DeviceIdentity identity, TrustStore trust, IPAddress address,
        int port, string? expectedId, ApprovalHandler approve, CancellationToken ct,
        Func<IPAddress, bool>? addressPolicy, ByteString resumeToken)
    {
        if (!(addressPolicy ?? LanNetwork.IsOnLink)(address))
            throw new InvalidOperationException("The address is not on an allowed local subnet.");
        if (expectedId is not null && !DeviceIdentity.IsFingerprint(expectedId))
            throw new ArgumentException("Invalid expected identity.", nameof(expectedId));
        var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
        SslStream? ssl = null;
        try
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await tcp.ConnectAsync(address, port, deadline.Token).ConfigureAwait(false);
                ssl = await SecureHandshake.AuthenticateClientAsync(tcp, identity, expectedId, deadline.Token).ConfigureAwait(false);
            }

            using var approval = CancellationTokenSource.CreateLinkedTokenSource(ct);
            approval.CancelAfter(TimeSpan.FromSeconds(90));
            var token = approval.Token;
            var id = DeviceIdentity.Fingerprint(ssl.RemoteCertificate!);
            if (id == identity.Id) throw new AuthenticationException("Cannot connect to this device.");
            var local = SecureHandshake.NewHello(identity);
            local.ResumeToken = resumeToken;
            await FrameCodec.WriteAsync(ssl, new Envelope { Hello = local }, token).ConfigureAwait(false);
            var remote = await SecureHandshake.ReadHelloAsync(ssl, token).ConfigureAwait(false);
            if (remote.ResumeToken.Length != 0) throw new InvalidDataException("Unexpected host hello continuation.");
            var revision = trust.Revision(id);
            var known = trust.Contains(id);
            if (!known && !remote.PairingAllowed) throw new AuthenticationException("Peer does not allow pairing.");
            var code = SecureHandshake.Code(identity.Id, id, local, remote);
            var accepted = await approve(new(id, remote.Name, address.ToString(), code, known, resumeToken.Length != 0), token)
                .WaitAsync(token).ConfigureAwait(false);
            await SecureHandshake.WriteDecisionAsync(ssl, accepted, token).ConfigureAwait(false);
            if (!accepted || !await SecureHandshake.ReadDecisionAsync(ssl, token).ConfigureAwait(false))
                throw new AuthenticationException("Connection declined.");
            var capabilities = await FrameCodec.ReadAsync(ssl, token).ConfigureAwait(false);
            if (capabilities.PayloadCase != Envelope.PayloadOneofCase.Capabilities)
                throw new InvalidDataException("Expected host capabilities.");
            CapabilityValidation.Validate(capabilities.Capabilities);
            token.ThrowIfCancellationRequested();
            if (!trust.RememberIfCurrent(id, remote.Name, revision))
                throw new AuthenticationException("Device authorization revoked.");
            return new ControlSession(tcp, ssl, id, remote.Name, capabilities.Capabilities, identity, trust);
        }
        catch
        {
            if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            throw;
        }
    }
}

public sealed class ControlSession : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FileTransferClient? _files;
    private int _closed;
    private bool _desktopActive, _inputGranted;
    private DesktopStart? _approvedDesktop;
    private DesktopOffer? _activeOffer;

    internal ControlSession(TcpClient tcp, SslStream ssl, string peerId, string peerName, Capabilities capabilities,
        DeviceIdentity identity, TrustStore trust)
    {
        _tcp = tcp; _ssl = ssl; PeerId = peerId; PeerName = peerName; Capabilities = capabilities;
        PeerAddress = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.ToString();
        if (capabilities.FileSessionToken.Length == FileTransferProtocol.TokenBytes)
            _files = new FileTransferClient(identity, trust, peerId, peerName,
                ((IPEndPoint)tcp.Client.LocalEndPoint!).Address, (IPEndPoint)tcp.Client.RemoteEndPoint!, capabilities.FileSessionToken);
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
    public string Encryption => _ssl.SslProtocol + " / " + _ssl.NegotiatedCipherSuite;
    public bool FilesAvailable => _files is not null && Volatile.Read(ref _closed) == 0;

    public Task<FileTransferResult> SendFileAsync(string path, Action<FileTransferProgress>? report = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return (_files ?? throw new InvalidOperationException("File transfer unavailable.")).RunAsync(path, null, report, ct);
    }
    public Task<FileTransferResult> ReceiveFileAsync(Func<FileTransferRequest, CancellationToken, Task<string?>> choose,
        Action<FileTransferProgress>? report = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        ArgumentNullException.ThrowIfNull(choose);
        return (_files ?? throw new InvalidOperationException("File transfer unavailable.")).RunAsync(null, choose, report, ct);
    }

    public async Task<TimeSpan> PingAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            var nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
            var start = Stopwatch.GetTimestamp();
            await FrameCodec.WriteAsync(_ssl, new Envelope { Ping = new Heartbeat { Nonce = nonce } }, timeout.Token).ConfigureAwait(false);
            var result = await FrameCodec.ReadAsync(_ssl, timeout.Token).ConfigureAwait(false);
            if (result.PayloadCase != Envelope.PayloadOneofCase.Pong || result.Pong.Nonce != nonce)
                throw new InvalidDataException("Unexpected heartbeat response.");
            return Stopwatch.GetElapsedTime(start);
        }
        finally { _gate.Release(); }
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(TimeSpan.FromSeconds(110));
        bool sent = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (_desktopActive) throw new InvalidOperationException("A desktop session is already active.");
            sent = true;
            await FrameCodec.WriteAsync(_ssl, new Envelope { DesktopStart = request }, timeout.Token).ConfigureAwait(false);
            var response = await FrameCodec.ReadAsync(_ssl, timeout.Token).ConfigureAwait(false);
            if (response.PayloadCase != Envelope.PayloadOneofCase.DesktopOffer)
                throw new InvalidDataException("Expected desktop offer.");
            var offer = response.DesktopOffer;
            if (!offer.Accepted) return offer;
            try
            {
                DesktopProtocol.Validate(offer, request);
                if (offer.Generation != 1) throw new InvalidDataException("Unexpected first media generation.");
                var local = ((IPEndPoint)_tcp.Client.LocalEndPoint!).Address;
                var remote = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
                var answer = await createAnswer(offer, local, remote, timeout.Token).ConfigureAwait(false);
                DesktopProtocol.ValidateSdp(answer.Sdp);
                answer.Generation = offer.Generation;
                await FrameCodec.WriteAsync(_ssl, new Envelope { DesktopAnswer = answer }, timeout.Token).ConfigureAwait(false);
                if (!await SecureHandshake.ReadDecisionAsync(_ssl, timeout.Token).ConfigureAwait(false))
                    throw new AuthenticationException("Desktop negotiation rejected.");
                _desktopActive = true;
                _inputGranted = offer.InputGranted;
                _approvedDesktop = request.Clone();
                _activeOffer = offer.Clone();
                return offer;
            }
            catch
            {
                // The answer may have been partially transmitted. Abort the control transport rather
                // than reuse a stream whose request/response state is unknown.
                _tcp.Dispose();
                throw;
            }
        }
        catch { if (sent) _tcp.Dispose(); throw; }
        finally { _gate.Release(); }
    }

    public async Task<DesktopOffer> ResizeDesktopAsync(DisplayMode mode, uint dpi,
        Func<DesktopOffer, IPAddress, IPAddress, CancellationToken, Task<DesktopAnswer>> createAnswer,
        CancellationToken ct = default, bool systemScale = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        bool sent = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (!_desktopActive || _approvedDesktop is null || _activeOffer is null)
                throw new InvalidOperationException("No active desktop to resize.");
            var resize = new DesktopResize { Mode = mode.Clone(), DpiPercent = dpi, Generation = _activeOffer.Generation, SystemScale = systemScale };
            var next = DesktopProtocol.ResizeRequest(_approvedDesktop, _activeOffer, resize);
            sent = true;
            await FrameCodec.WriteAsync(_ssl, new Envelope { DesktopResize = resize }, timeout.Token).ConfigureAwait(false);
            var response = await FrameCodec.ReadAsync(_ssl, timeout.Token).ConfigureAwait(false);
            if (response.PayloadCase != Envelope.PayloadOneofCase.DesktopOffer)
                throw new InvalidDataException("Expected resize offer.");
            var offer = response.DesktopOffer;
            if (!offer.Accepted) return offer; // Preflight rejection preserves the previous media.
            DesktopProtocol.ValidateResizeOffer(offer, next, _activeOffer);
            var local = ((IPEndPoint)_tcp.Client.LocalEndPoint!).Address;
            var remote = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
            var answer = await createAnswer(offer, local, remote, timeout.Token).ConfigureAwait(false);
            DesktopProtocol.ValidateSdp(answer.Sdp);
            answer.Generation = offer.Generation;
            await FrameCodec.WriteAsync(_ssl, new Envelope { DesktopAnswer = answer }, timeout.Token).ConfigureAwait(false);
            if (!await SecureHandshake.ReadDecisionAsync(_ssl, timeout.Token).ConfigureAwait(false))
                throw new AuthenticationException("Resize negotiation rejected.");
            _activeOffer = offer.Clone();
            return offer;
        }
        catch { if (sent) _tcp.Dispose(); throw; }
        finally { _gate.Release(); }
    }

    public async Task SendInputAsync(InputBatch batch, CancellationToken ct = default)
    {
        DesktopProtocol.Validate(batch);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (!_desktopActive || !_inputGranted) throw new InvalidOperationException("Remote input is not authorized.");
            var outgoing = batch.Clone();
            outgoing.Generation = _activeOffer?.Generation ?? throw new InvalidOperationException("No media generation.");
            await FrameCodec.WriteAsync(_ssl, new Envelope { InputBatch = outgoing }, timeout.Token).ConfigureAwait(false);
            if (!await SecureHandshake.ReadDecisionAsync(_ssl, timeout.Token).ConfigureAwait(false))
                throw new AuthenticationException("Remote input rejected.");
        }
        catch { _tcp.Dispose(); throw; }
        finally { _gate.Release(); }
    }

    public async Task<CursorState?> ReadCursorAsync(ulong knownShape,CancellationToken ct=default)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Cursor polling is opportunistic, never queue behind keyboard/mouse
        // input, heartbeat, clipboard or a new media generation.
        if(!await _gate.WaitAsync(0,timeout.Token).ConfigureAwait(false))return null;
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        bool sent=false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed)!=0,this);
            if(!_desktopActive||_activeOffer?.SeparateCursor!=true)return null;
            sent=true;
            await FrameCodec.WriteAsync(_ssl,new Envelope{CursorQuery=new CursorQuery{
                Generation=_activeOffer.Generation,KnownShape=knownShape}},timeout.Token).ConfigureAwait(false);
            var result=await FrameCodec.ReadAsync(_ssl,timeout.Token).ConfigureAwait(false);
            if(result.PayloadCase!=Envelope.PayloadOneofCase.CursorState)throw new InvalidDataException("Expected cursor state.");
            DesktopProtocol.ValidateCursor(result.CursorState,_activeOffer,knownShape);
            return result.CursorState;
        }
        catch{if(sent)_tcp.Dispose();throw;}
        finally{_gate.Release();}
    }

    public async Task<ClipboardTransferResult> ExchangeClipboardAsync(string? outgoingText, CancellationToken ct = default)
    {
        var data = outgoingText is null ? ByteString.Empty : ClipboardProtocol.Encode(outgoingText);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        bool sent = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (!_desktopActive || _activeOffer?.ClipboardGranted != true || !Capabilities.ClipboardText)
                return new(false, Reason: "Clipboard permission not granted.");
            var exchange = new ClipboardExchange { Generation = _activeOffer.Generation, Read = outgoingText is null, Utf8Text = data };
            sent = true;
            await FrameCodec.WriteAsync(_ssl, new Envelope { ClipboardExchange = exchange }, timeout.Token).ConfigureAwait(false);
            var response = await FrameCodec.ReadAsync(_ssl, timeout.Token).ConfigureAwait(false);
            if (response.PayloadCase != Envelope.PayloadOneofCase.ClipboardResult)
                throw new InvalidDataException("Expected clipboard response.");
            return ClipboardProtocol.ReadResult(response.ClipboardResult, exchange.Read);
        }
        catch { if (sent) _tcp.Dispose(); throw; }
        finally { _gate.Release(); }
    }

    public async Task StopDesktopAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            if (!_desktopActive || Volatile.Read(ref _closed) != 0) return;
            await FrameCodec.WriteAsync(_ssl, new Envelope { DesktopStop = new DesktopStop() }, timeout.Token).ConfigureAwait(false);
            if (!await SecureHandshake.ReadDecisionAsync(_ssl, timeout.Token).ConfigureAwait(false))
                throw new AuthenticationException("Desktop stop rejected.");
            _desktopActive = false;
            _inputGranted = false;
            _approvedDesktop = null; _activeOffer = null;
        }
        catch { _tcp.Dispose(); throw; }
        finally { _gate.Release(); }
    }

    public ValueTask DisposeAsync() => EndAsync(true);
    // Only a genuinely lost transport may use this path. Normal disconnect
    // sends Close, invalidating the host continuation immediately.
    public ValueTask AbortAsync() => EndAsync(false);

    private async ValueTask EndAsync(bool graceful)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (!graceful) _tcp.Dispose();
        if (_files is not null) await _files.CloseAsync().ConfigureAwait(false);
        if (!graceful) { await _ssl.DisposeAsync().ConfigureAwait(false); return; }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                await FrameCodec.WriteAsync(_ssl, new Envelope { Close = new Close { Reason = "Disconnected" } },
                    deadline.Token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            _tcp.Dispose();
            await _ssl.DisposeAsync().ConfigureAwait(false);
        }
    }
}
