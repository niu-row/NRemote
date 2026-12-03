using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

public sealed record DiscoveredDevice(string Id, string Name, IPAddress Address, int Port, DateTimeOffset LastSeen);

public sealed class DiscoveryService : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly Func<bool> _advertise;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<(string, IPAddress), DiscoveredDevice> _devices = new();
    private readonly Dictionary<IPAddress, DateTimeOffset> _responses = new();
    private readonly Task _receiver;
    private readonly Task _scanner;
    private readonly SemaphoreSlim _send = new(1, 1);

    public DiscoveryService(DeviceIdentity identity, Func<bool> advertise)
    {
        _identity = identity;
        _advertise = advertise;
        _udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        try
        {
            _udp.Client.ExclusiveAddressUse = true;
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, LanNetwork.DiscoveryPort));
        }
        catch { _udp.Dispose(); throw; }
        _receiver = ReceiveAsync(_stop.Token);
        _scanner = ScanLoopAsync(_stop.Token);
    }

    public DiscoveredDevice[] Snapshot()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-16);
        foreach (var entry in _devices)
            if (entry.Value.LastSeen < cutoff) _devices.TryRemove(entry);
        return _devices.Values.OrderBy(x => x.Name).ThenBy(x => x.Address.ToString()).ToArray();
    }

    private async Task SendAsync(Discovery message, IPEndPoint target, CancellationToken ct)
    {
        var bytes = message.ToByteArray();
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try { await _udp.SendAsync(bytes.AsMemory(), target, ct).ConfigureAwait(false); }
        finally { _send.Release(); }
    }

    public async Task ScanAsync(CancellationToken ct = default)
    {
        foreach (var address in LanNetwork.BroadcastAddresses())
        {
            try
            {
                await SendAsync(new Discovery { Version = LanNetwork.ProtocolVersion, Query = true },
                    new IPEndPoint(address, LanNetwork.DiscoveryPort), ct).ConfigureAwait(false);
            }
            catch (SocketException) { /* An interface may have disappeared. */ }
        }
    }

    private async Task ScanLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do { await ScanAsync(ct).ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var packet = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                if (packet.Buffer.Length is 0 or > 1024 || !LanNetwork.IsOnLink(packet.RemoteEndPoint.Address))
                    continue;
                var message = Discovery.Parser.ParseFrom(packet.Buffer);
                if (message.Version != LanNetwork.ProtocolVersion) continue;
                if (message.Query)
                {
                    if (!_advertise()) continue;
                    var now = DateTimeOffset.UtcNow;
                    foreach (var old in _responses.Where(x => now - x.Value > TimeSpan.FromSeconds(20)).ToArray())
                        _responses.Remove(old.Key);
                    var source = packet.RemoteEndPoint.Address;
                    if (_responses.TryGetValue(source, out var last) && now - last < TimeSpan.FromSeconds(1))
                        continue;
                    if (_responses.Count >= 256 && !_responses.ContainsKey(source)) continue;
                    _responses[source] = now;
                    await SendAsync(new Discovery
                    {
                        Version = LanNetwork.ProtocolVersion,
                        DeviceId = ByteString.CopyFrom(Convert.FromHexString(_identity.Id)),
                        Name = _identity.Name,
                        ControlPort = LanNetwork.ControlPort
                    }, packet.RemoteEndPoint, ct).ConfigureAwait(false);
                }
                else if (message.DeviceId.Length == 32 && message.Name.Length is > 0 and <= 128 &&
                    !message.Name.Any(char.IsControl) && message.ControlPort == LanNetwork.ControlPort)
                {
                    var id = Convert.ToHexString(message.DeviceId.Span);
                    if (id == _identity.Id) continue;
                    var key = (id, packet.RemoteEndPoint.Address);
                    if (_devices.Count >= 512 && !_devices.ContainsKey(key)) continue;
                    _devices[key] = new(id, message.Name, packet.RemoteEndPoint.Address,
                        (int)message.ControlPort, DateTimeOffset.UtcNow);
                }
            }
            catch (InvalidProtocolBufferException) { }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _udp.Dispose();
        try { await Task.WhenAll(_receiver, _scanner).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        _send.Dispose();
        _stop.Dispose();
    }
}
