using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NRemote.Core;

public static class LanNetwork
{
    public const int DiscoveryPort = 51190;
    public const int ControlPort = 51191;
    public const uint ProtocolVersion = 10;

    public static IEnumerable<(IPAddress Address, IPAddress Mask)> Interfaces()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            foreach (var ip in adapter.GetIPProperties().UnicastAddresses)
            {
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(ip.Address) && ip.IPv4Mask is not null &&
                    !ip.IPv4Mask.Equals(IPAddress.Any))
                    yield return (ip.Address, ip.IPv4Mask);
            }
        }
    }

    public static bool IsOnLink(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return false;
        var peer = address.GetAddressBytes();
        if (peer[0] == 0 || peer[0] >= 224) return false;
        foreach (var (local, mask) in Interfaces())
        {
            var a = local.GetAddressBytes();
            var m = mask.GetAddressBytes();
            bool same = true, broadcast = true, network = true;
            for (var i = 0; i < 4; i++)
            {
                same &= (peer[i] & m[i]) == (a[i] & m[i]);
                broadcast &= (peer[i] | m[i]) == 255;
                network &= (peer[i] & ~m[i]) == 0;
            }
            if (same && !broadcast && !network && !address.Equals(local)) return true;
        }
        return false;
    }

    public static IEnumerable<IPAddress> BroadcastAddresses() =>
        Interfaces().Select(pair => new IPAddress(pair.Address.GetAddressBytes()
            .Zip(pair.Mask.GetAddressBytes(), (a, m) => (byte)(a | ~m)).ToArray()))
            .Where(a => !a.Equals(IPAddress.Broadcast)).Distinct();
}
