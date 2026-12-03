using System.Net;
using NRemote.Core;
using NRemote.Protocol;

internal static class FileLanVerification
{
    public static async Task RunAsync(IPAddress local,IPAddress remote)
    {
        if(!LanNetwork.IsOnLink(remote)||!LanNetwork.Interfaces().Any(x=>x.Address.Equals(local)))
            throw new InvalidOperationException("Use two actual on-link IPv4 devices.");
        var root=Path.Combine(Path.GetTempPath(),"NRemote.FileLan."+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var payload=FileTransferVerification.Payload();
            var source=Path.Combine(root,"NRemote-合成.bin");
            var upload=Path.Combine(root,"received-upload.bin");
            var download=Path.Combine(root,"received-download.bin");
            await File.WriteAllBytesAsync(source,payload);
            using var store=new MemoryIdentityStore();
            using var identity=DeviceIdentity.LoadOrCreate(store,"File LAN "+Environment.MachineName);
            var trust=new TrustStore(root);
            var pin=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));var ct=timeout.Token;
            var ui=new FileTransferVerification.Interaction
            {
                Choose=(request,_)=>Task.FromResult<string?>(request.Receiving?upload:source)
            };
            await using var host=new HostServer(identity,trust,async(approval,token)=>
                approval.PeerId==await pin.Task.WaitAsync(token),()=>new Capabilities{HostOs="Synthetic files only"},
                new IPEndPoint(local,0),a=>a.Equals(remote),files:ui);
            host.Start();
            Console.WriteLine($"NR_FILE_READY {identity.Id} {host.Endpoint.Port}");
            Console.Out.Flush();
            var parts=(await Console.In.ReadLineAsync().WaitAsync(ct))?.Split(' ',StringSplitOptions.RemoveEmptyEntries)??[];
            if(parts.Length!=2||!DeviceIdentity.IsFingerprint(parts[0])||!int.TryParse(parts[1],out var port)||port is <1024 or >65535)
                throw new InvalidOperationException("Expected peer fingerprint and port.");
            pin.TrySetResult(parts[0]);
            await using(var session=await SessionClient.ConnectAsync(identity,trust,remote,port,parts[0],
                (approval,_)=>Task.FromResult(approval.PeerId==parts[0]),ct,a=>a.Equals(remote)))
            {
                FileTransferVerification.Check(session.FilesAvailable,"Files unavailable.");
                var sending=session.SendFileAsync(source,ct:ct);
                await session.PingAsync(ct);
                FileTransferVerification.Check((await sending).Accepted,"LAN upload declined.");
                var receiving=session.ReceiveFileAsync((request,_)=>Task.FromResult<string?>(download),ct:ct);
                await session.PingAsync(ct);
                FileTransferVerification.Check((await receiving).Accepted,"LAN download declined.");
                await FileTransferVerification.CheckFileAsync(download,payload,ct);
                await session.PingAsync(ct);
                Console.WriteLine($"PASS actual LAN upload and download {payload.Length} bytes each; verified SHA-256 and independent control heartbeat.");
                Console.Out.Flush();
                if(await Console.In.ReadLineAsync().WaitAsync(ct)!="done")throw new InvalidOperationException("Expected completion signal.");
                await FileTransferVerification.CheckFileAsync(upload,payload,ct);
                FileTransferVerification.Check(!Directory.EnumerateFiles(root,".nremote-*.part").Any(),"Temporary stage leaked.");
                Console.WriteLine("PASS peer upload content and stage cleanup.");
            }
        }
        finally{Directory.Delete(root,true);}
    }
}
