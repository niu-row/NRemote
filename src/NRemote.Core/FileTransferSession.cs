using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

// Each control session permits only one file operation. Closing it cancels
// the operation and joins its cleanup before releasing the device identity.
internal sealed class FileTransferLifetime(CancellationToken parent)
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(parent);
    private CancellationTokenSource? _current;
    private TaskCompletionSource? _done;
    private bool _closed;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public (CancellationTokenSource Token, TaskCompletionSource Done)? TryBegin(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closed || _stop.IsCancellationRequested || _current is not null) return null;
            _current = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
            _current.CancelAfter(TimeSpan.FromHours(4));
            _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return (_current, _done);
        }
    }

    public void End(CancellationTokenSource token, TaskCompletionSource done)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, token)) { _current = null; _done = null; }
            token.Dispose();
            done.TrySetResult();
        }
    }

    public void CancelCurrent()
    {
        lock (_gate) _current?.Cancel();
    }

    public Task CloseAsync()
    {
        Task? pending;
        lock (_gate)
        {
            if (_closed) return _ended.Task;
            _closed = true;
            pending = _done?.Task;
        }
        _ = CloseOwnedAsync(pending);
        return _ended.Task;
    }

    private async Task CloseOwnedAsync(Task? pending)
    {
        try
        {
            try { await _stop.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { if (pending is not null) await pending.ConfigureAwait(false); }
                finally { _stop.Dispose(); }
            }
            _ended.TrySetResult();
        }
        catch (Exception ex) { _ended.TrySetException(ex); }
    }
}

internal sealed class FileTransferScope : IAsyncDisposable
{
    private readonly FileTransferLifetime _lifetime;
    private readonly IFileTransferInteraction _interaction;
    private readonly ConnectionApproval _peer;
    private readonly IPAddress _local, _remote;
    private readonly TrustStore _trust;
    private readonly ByteString _token = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(FileTransferProtocol.TokenBytes));

    public FileTransferScope(IFileTransferInteraction interaction, ConnectionApproval peer, IPAddress local, IPAddress remote,
        TrustStore trust, CancellationToken ct)
    {
        _interaction = interaction; _peer = peer; _local = local; _remote = remote; _trust = trust;
        _lifetime = new(ct);
    }
    public ByteString Token => _token;
    public void CancelCurrent() => _lifetime.CancelCurrent();
    public ValueTask DisposeAsync() => new(_lifetime.CloseAsync());

    public async Task HandleAsync(TcpClient tcp, SslStream ssl, string identity, FileOpen open, CancellationToken stop)
    {
        FileTransferProtocol.Validate(open);
        bool Authorized() => _trust.Contains(_peer.PeerId);
        bool matches = identity.Equals(_peer.PeerId, StringComparison.OrdinalIgnoreCase) &&
            ((IPEndPoint)tcp.Client.LocalEndPoint!).Address.Equals(_local) &&
            ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.Equals(_remote) &&
            CryptographicOperations.FixedTimeEquals(open.Token.Span, _token.Span) && Authorized();
        var lease = matches ? _lifetime.TryBegin(stop) : null;
        if (lease is not { } operation)
        {
            await FileTransferWire.WriteDecisionAsync(ssl, false, stop).ConfigureAwait(false);
            return;
        }
        var ct = operation.Token.Token;
        bool receiving = open.Direction == FileDirection.FileUpload;
        string name = "";
        long size = 0;
        var final = FileTransferPhase.Failed;
        try
        {
            FileTransferWire.CheckAuthorization(Authorized, ct);
            await FileTransferWire.WriteDecisionAsync(ssl, true, ct).ConfigureAwait(false);
            FileTransferWire.Report(_interaction.Report, new("", receiving, 0, 0, FileTransferPhase.Waiting));
            if (receiving)
            {
                var offer = await FileTransferWire.ReadOfferAsync(ssl, ct).ConfigureAwait(false);
                if (!offer.Accepted) { final = FileTransferPhase.Declined; return; }
                var manifest = offer.Manifest;
                name = manifest.Name; size = checked((long)manifest.Size);
                var path = await FileTransferWire.ChooseAsync(tcp,
                    token => _interaction.ChoosePathAsync(new(_peer.PeerName, _peer.Address, true, manifest.Clone()), token), ct).ConfigureAwait(false);
                FileTransferWire.CheckAuthorization(Authorized, ct);
                if (string.IsNullOrEmpty(path))
                {
                    await FileTransferWire.WriteDecisionAsync(ssl, false, ct).ConfigureAwait(false);
                    final = FileTransferPhase.Declined; return;
                }
                await FileTransferWire.ReceiveAsync(ssl, path, manifest, Authorized, _interaction.Report, ct).ConfigureAwait(false);
            }
            else
            {
                var path = await FileTransferWire.ChooseAsync(tcp,
                    token => _interaction.ChoosePathAsync(new(_peer.PeerName, _peer.Address, false, null), token), ct).ConfigureAwait(false);
                FileTransferWire.CheckAuthorization(Authorized, ct);
                if (string.IsNullOrEmpty(path))
                {
                    await FileTransferWire.WriteAsync(ssl, new Envelope { FileOffer = new FileOffer { Reason = "Declined." } }, ct).ConfigureAwait(false);
                    final = FileTransferPhase.Declined; return;
                }
                await using var source = FileTransferWire.OpenSource(path, out var manifest);
                name = manifest.Name; size = checked((long)manifest.Size);
                await FileTransferWire.WriteAsync(ssl, new Envelope { FileOffer = new FileOffer { Accepted = true, Manifest = manifest } }, ct).ConfigureAwait(false);
                if (!await FileTransferWire.ReadDecisionAsync(ssl, ct).ConfigureAwait(false))
                { final = FileTransferPhase.Declined; return; }
                await FileTransferWire.SendAsync(ssl, source, manifest, Authorized, _interaction.Report, ct).ConfigureAwait(false);
            }
            final = FileTransferPhase.Completed;
        }
        catch (OperationCanceledException) { final = FileTransferPhase.Cancelled; }
        catch (Exception ex) when (FileTransferWire.ExpectedFailure(ex)) { final = FileTransferPhase.Failed; }
        finally
        {
            try { FileTransferWire.Report(_interaction.Report, new(name, receiving, final == FileTransferPhase.Completed ? size : 0, size, final)); }
            finally { _lifetime.End(operation.Token, operation.Done); }
        }
    }
}

internal sealed class FileTransferClient(DeviceIdentity identity, TrustStore trust, string peerId, string peerName,
    IPAddress localAddress, IPEndPoint remote, ByteString token)
{
    private readonly FileTransferLifetime _lifetime = new(CancellationToken.None);
    public Task CloseAsync() => _lifetime.CloseAsync();
    public async Task<FileTransferResult> RunAsync(string? sourcePath, Func<FileTransferRequest, CancellationToken, Task<string?>>? choose,
        Action<FileTransferProgress>? report, CancellationToken caller)
    {
        if (_lifetime.TryBegin(caller) is not { } operation) throw new InvalidOperationException("A file transfer is already active or the connection has ended.");
        var ct = operation.Token.Token;
        bool receiving = sourcePath is null;
        string name = "";
        long size = 0;
        var final = FileTransferPhase.Failed;
        FileStream? source = null;
        try
        {
            bool Authorized() => trust.Contains(peerId);
            FileTransferWire.CheckAuthorization(Authorized, ct);
            FileManifest? manifest = null;
            if (!receiving)
            {
                source = FileTransferWire.OpenSource(sourcePath!, out manifest);
                name = manifest.Name; size = checked((long)manifest.Size);
            }
            FileTransferWire.Report(report, new(name, receiving, 0, size, FileTransferPhase.Waiting));
            using var tcp = new TcpClient(remote.AddressFamily) { NoDelay = true };
            tcp.Client.Bind(new IPEndPoint(localAddress, 0));
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshake.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(remote.Address, remote.Port, handshake.Token).ConfigureAwait(false);
            await using var ssl = await SecureHandshake.AuthenticateClientAsync(tcp, identity, peerId, handshake.Token).ConfigureAwait(false);
            await FileTransferWire.WriteAsync(ssl, new Envelope { FileOpen = new FileOpen
            { Token = token, Direction = receiving ? FileDirection.FileDownload : FileDirection.FileUpload } }, handshake.Token).ConfigureAwait(false);
            if (!await FileTransferWire.ReadDecisionAsync(ssl, handshake.Token, 10).ConfigureAwait(false))
            { final = FileTransferPhase.Declined; return new(false, name, size, "File channel unavailable or unauthorized."); }
            handshake.CancelAfter(Timeout.InfiniteTimeSpan);
            if (receiving)
            {
                var offer = await FileTransferWire.ReadOfferAsync(ssl, ct).ConfigureAwait(false);
                if (!offer.Accepted) { final = FileTransferPhase.Declined; return new(false, Reason: "Remote user declined."); }
                manifest = offer.Manifest; name = manifest.Name; size = checked((long)manifest.Size);
                var destination = await FileTransferWire.ChooseAsync(tcp,
                    select => choose!(new(peerName, remote.Address.ToString(), true, manifest.Clone()), select), ct).ConfigureAwait(false);
                FileTransferWire.CheckAuthorization(Authorized, ct);
                if (string.IsNullOrEmpty(destination))
                {
                    await FileTransferWire.WriteDecisionAsync(ssl, false, ct).ConfigureAwait(false);
                    final = FileTransferPhase.Declined; return new(false, name, size, "Destination not selected.");
                }
                await FileTransferWire.ReceiveAsync(ssl, destination, manifest, Authorized, report, ct).ConfigureAwait(false);
            }
            else
            {
                await FileTransferWire.WriteAsync(ssl, new Envelope { FileOffer = new FileOffer { Accepted = true, Manifest = manifest } }, ct).ConfigureAwait(false);
                if (!await FileTransferWire.ReadDecisionAsync(ssl, ct).ConfigureAwait(false))
                { final = FileTransferPhase.Declined; return new(false, name, size, "Remote user declined."); }
                await FileTransferWire.SendAsync(ssl, source!, manifest!, Authorized, report, ct).ConfigureAwait(false);
            }
            final = FileTransferPhase.Completed;
            return new(true, name, size);
        }
        catch (OperationCanceledException) { final = FileTransferPhase.Cancelled; throw; }
        finally
        {
            try
            {
                if (source is not null) await source.DisposeAsync().ConfigureAwait(false);
                FileTransferWire.Report(report, new(name, receiving, final == FileTransferPhase.Completed ? size : 0, size, final));
            }
            finally { _lifetime.End(operation.Token, operation.Done); }
        }
    }
}
