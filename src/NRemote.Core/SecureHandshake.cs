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
                // Every transport proves both certificate identities; continuation is application-scoped.
                AllowTlsResume = false,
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
                // Every transport proves both certificate identities; continuation is application-scoped.
                AllowTlsResume = false,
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
