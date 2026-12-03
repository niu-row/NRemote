using System.Net;
using NRemote.Core;
using NRemote.Protocol;

internal static class LanPeerVerification
{
    public static async Task RunAsync(IPAddress local, IPAddress remote)
    {
        if (!LanNetwork.IsOnLink(remote) || !LanNetwork.Interfaces().Any(x=>x.Address.Equals(local)))
            throw new InvalidOperationException("Use two real on-link IPv4 devices.");
        var root=Path.Combine(Path.GetTempPath(),"NRemote.Portable."+Guid.NewGuid().ToString("N"));
        try
        {
            using var store=new MemoryIdentityStore();
            using var identity=DeviceIdentity.LoadOrCreate(store,"LAN verification "+Environment.MachineName);
            var trust=new TrustStore(root);
            var pin=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct=timeout.Token;
            await using var host=new HostServer(identity,trust,async(approval,token)=>
                approval.PeerId==await pin.Task.WaitAsync(token),()=>new Capabilities{HostOs="LAN verification; no desktop"},
                new IPEndPoint(local,0),a=>a.Equals(remote));
            host.Start();
            Console.WriteLine($"NR_LAN_READY {identity.Id} {host.Endpoint.Port}");
            Console.Out.Flush();
            var line=await Console.In.ReadLineAsync().WaitAsync(ct);
            var parts=line?.Split(' ',StringSplitOptions.RemoveEmptyEntries)??[];
            if(parts.Length!=2||!DeviceIdentity.IsFingerprint(parts[0])||!int.TryParse(parts[1],out var port)||port is <1024 or >65535)
                throw new InvalidOperationException("Expected peer fingerprint and ephemeral port.");
            pin.TrySetResult(parts[0].ToUpperInvariant());
            await using(var session=await SessionClient.ConnectAsync(identity,trust,remote,port,parts[0],
                (approval,_)=>Task.FromResult(approval.PeerId.Equals(parts[0],StringComparison.OrdinalIgnoreCase)),ct,a=>a.Equals(remote)))
            {
                var rtt=await session.PingAsync(ct);
                Console.WriteLine($"PASS actual LAN controller -> {remote}: {session.Encryption}, RTT {rtt.TotalMilliseconds:0.0} ms");
                Console.Out.Flush();
                // Both peers retain their listener until the explicit completion signal.
                var finish=await Console.In.ReadLineAsync().WaitAsync(ct);
                if(finish!="done")throw new InvalidOperationException("Expected test completion signal.");
            }
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
}
