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

    // Both peers show their verification code concurrently. Receive the
    // peer's decision while waiting for local consent, so a denial cancels
    // the other prompt and is acknowledged before closing the TLS stream.
    // Otherwise closing with an unread decision can reset TCP on Windows
    // and erase the explicit rejection that was just sent.
    public static async Task<bool> ExchangeDecisionsAsync(SslStream ssl,
        Func<CancellationToken,Task<bool>> approve,CancellationToken ct)
    {
        using var prompt=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var receive=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remote=ReadDecisionAsync(ssl,receive.Token);
        Task<bool>? local=null;
        try
        {
            local=approve(prompt.Token).WaitAsync(prompt.Token);
            if(await Task.WhenAny(local,remote).ConfigureAwait(false)==remote &&
                !await remote.ConfigureAwait(false))
            {
                // Peer already refused. No local approval can override it.
                await WriteRefusalAsync(ssl,ct).ConfigureAwait(false);
                return false;
            }
            if(await local.ConfigureAwait(false))
            {
                await WriteDecisionAsync(ssl,true,ct).ConfigureAwait(false);
                return await remote.ConfigureAwait(false);
            }
            await WriteRefusalAsync(ssl,ct).ConfigureAwait(false);
            // The rejecting side never keeps the listener occupied by an
            // unresponsive peer. New peers acknowledge refusal immediately.
            try{await remote.WaitAsync(TimeSpan.FromSeconds(2),ct).ConfigureAwait(false);}
            catch(Exception ex) when(ex is IOException or SocketException or AuthenticationException or
                TimeoutException or ObjectDisposedException){}
            return false;
        }
        finally
        {
            try{await prompt.CancelAsync().ConfigureAwait(false);}
            finally
            {
                await receive.CancelAsync().ConfigureAwait(false);
                if(local is not null)try{await local.ConfigureAwait(false);}catch{}
                try{await remote.ConfigureAwait(false);}catch{}
            }
        }
    }

    private static async Task WriteRefusalAsync(SslStream ssl,CancellationToken ct)
    {
        try{await WriteDecisionAsync(ssl,false,ct).ConfigureAwait(false);}
        catch(Exception ex) when(ex is IOException or SocketException or AuthenticationException or ObjectDisposedException){}
    }

    public static async Task<bool> ReadDecisionAsync(SslStream ssl, CancellationToken ct)
    {
        var message = await FrameCodec.ReadAsync(ssl, ct).ConfigureAwait(false);
        if (message.PayloadCase != Envelope.PayloadOneofCase.Decision)
            throw new InvalidDataException("Expected connection decision.");
        return message.Decision.Accepted;
    }
}
