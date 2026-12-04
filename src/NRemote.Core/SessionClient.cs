using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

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
            var accepted=await SecureHandshake.ExchangeDecisionsAsync(ssl,
                localToken=>approve(new(id,remote.Name,address.ToString(),code,known,resumeToken.Length!=0),localToken),
                token).ConfigureAwait(false);
            if (!accepted)
                throw new AuthenticationException("Connection declined.");
            var capabilities = await FrameCodec.ReadAsync(ssl, token).ConfigureAwait(false);
            if (capabilities.PayloadCase != Envelope.PayloadOneofCase.Capabilities)
                throw new InvalidDataException("Expected host capabilities.");
            CapabilityValidation.Validate(capabilities.Capabilities);
            if(capabilities.Capabilities.DesktopStreaming&&
                capabilities.Capabilities.InputSessionToken.Length!=InputChannelScope.TokenBytes)
                throw new InvalidDataException("Missing dedicated input capability.");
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
