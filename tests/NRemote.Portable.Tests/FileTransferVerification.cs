using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using Google.Protobuf;
using NRemote.Core;
using NRemote.Protocol;

internal static class FileTransferVerification
{
    internal static void Check(bool ok,string reason) { if(!ok)throw new InvalidOperationException(reason); }
    private static void Reject(Action action)
    {
        try{action();}catch(InvalidDataException){return;}
        throw new InvalidOperationException("Invalid file metadata accepted.");
    }
    private static async Task ExpectFailure(Func<Task> action)
    {
        try{await action();}
        catch(Exception ex) when(ex is IOException or InvalidDataException or OperationCanceledException or InvalidOperationException
            or System.Security.Authentication.AuthenticationException or SocketException){return;}
        throw new Exception("Expected failure was accepted.");
    }
    internal static byte[] Payload()=>Enumerable.Range(0,3*1024*1024+17).Select(i=>(byte)((i*37+13)%251)).ToArray();
    internal static async Task CheckFileAsync(string path,byte[] expected,CancellationToken ct)=>
        Check((await File.ReadAllBytesAsync(path,ct)).AsSpan().SequenceEqual(expected),"File content mismatch.");
    private static void NoPart(string directory)=>Check(!Directory.EnumerateFiles(directory,".nremote-*.part").Any(),"Staging file leaked.");

    internal sealed class Interaction : IFileTransferInteraction
    {
        public Func<FileTransferRequest,CancellationToken,Task<string?>> Choose = (_,_)=>Task.FromResult<string?>(null);
        public Action<FileTransferProgress>? Progress;
        public int Selections;
        public Task<string?> ChoosePathAsync(FileTransferRequest request,CancellationToken ct)
        {Interlocked.Increment(ref Selections);return Choose(request,ct);}
        public void Report(FileTransferProgress progress)=>Progress?.Invoke(progress);
    }

    internal static async Task RunAsync()
    {
        foreach(var name in new[]{"","..","../file","a/b","a\\b","C:drive","CON.txt","LPT1.bin","name.","trail ","a\0b","a\u202eb"})
            Reject(()=>FileTransferProtocol.Validate(new FileManifest{Name=name,Size=1}));
        Reject(()=>FileTransferProtocol.Validate(new FileManifest{Name="big",Size=(ulong)FileTransferProtocol.MaxBytes+1}));
        FileTransferProtocol.Validate(new FileManifest{Name="测试😀.bin",Size=0});
        var root=Path.Combine(Path.GetTempPath(),"NRemote.FileVerify."+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var payload=Payload();
            var source=Path.Combine(root,"测试😀.bin");var empty=Path.Combine(root,"empty.bin");
            await File.WriteAllBytesAsync(source,payload);await File.WriteAllBytesAsync(empty,[]);
            using var aStore=new MemoryIdentityStore();using var bStore=new MemoryIdentityStore();using var cStore=new MemoryIdentityStore();
            using var a=DeviceIdentity.LoadOrCreate(aStore,"File controller");
            using var b=DeviceIdentity.LoadOrCreate(bStore,"File host");
            using var c=DeviceIdentity.LoadOrCreate(cStore,"Unapproved peer");
            var at=new TrustStore(Path.Combine(root,"a"));var bt=new TrustStore(Path.Combine(root,"b"));
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));var ct=timeout.Token;
            var hostUi=new Interaction();
            await using var host=new HostServer(b,bt,(peer,_)=>Task.FromResult(peer.PeerId==a.Id),
                ()=>new Capabilities{HostOs="File verification"},new IPEndPoint(IPAddress.Loopback,0),IPAddress.IsLoopback,files:hostUi);
            host.Start();

            // An independently authenticated file connection without a live
            // approved control session is denied before any local file picker.
            await using(var rogue=await OpenRawAsync(a,b,host.Endpoint,ByteString.CopyFrom(new byte[32]),ct))
                Check(!await SecureHandshake.ReadDecisionAsync(rogue.Stream,ct),"File channel opened before approval.");
            Check(hostUi.Selections==0,"Unapproved channel reached picker.");

            await using(var session=await SessionClient.ConnectAsync(a,at,IPAddress.Loopback,host.Endpoint.Port,b.Id,
                (peer,_)=>Task.FromResult(peer.PeerId==b.Id),ct,IPAddress.IsLoopback))
            {
                Check(session.FilesAvailable&&!session.Capabilities.DesktopStreaming,"Files incorrectly depend on desktop.");
                Check(session.Capabilities.FileSessionToken.IsEmpty,"Session token exposed in public capabilities.");
                var upload=Path.Combine(root,"upload.bin");
                hostUi.Choose=(request,_)=>{Check(request.Receiving&&request.File!.Name=="测试😀.bin","Wrong upload offer.");return Task.FromResult<string?>(upload);};
                var result=await session.SendFileAsync(source,ct:ct);
                Check(result.Accepted&&result.Bytes==payload.Length,"Upload failed.");
                await CheckFileAsync(upload,payload,ct);NoPart(root);

                hostUi.Choose=(request,_)=>{Check(!request.Receiving&&request.File is null,"Remote path was supplied.");return Task.FromResult<string?>(source);};
                var download=Path.Combine(root,"download.bin");
                result=await session.ReceiveFileAsync((request,_)=>Task.FromResult<string?>(download),ct:ct);
                Check(result.Accepted&&result.Bytes==payload.Length,"Download failed.");
                await CheckFileAsync(download,payload,ct);

                var zero=Path.Combine(root,"zero.bin");
                hostUi.Choose=(_,_)=>Task.FromResult<string?>(zero);
                Check((await session.SendFileAsync(empty,ct:ct)).Accepted&&new FileInfo(zero).Length==0,"Empty file failed.");

                hostUi.Choose=(_,_)=>Task.FromResult<string?>(upload);
                await ExpectFailure(async()=>{if(!(await session.SendFileAsync(empty,ct:ct)).Accepted)throw new IOException();});
                await CheckFileAsync(upload,payload,ct);NoPart(root);

                hostUi.Choose=(_,_)=>Task.FromResult<string?>(null);
                Check(!(await session.SendFileAsync(source,ct:ct)).Accepted,"Refusal ignored.");

                // The transfer must not block control heartbeats while the
                // remote picker is waiting; local cancellation closes it.
                var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ended=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                hostUi.Choose=async(_,token)=>{entered.TrySetResult();await Task.Delay(Timeout.Infinite,token);return null;};
                hostUi.Progress=p=>{if(!p.Active)ended.TrySetResult();};
                using(var cancel=CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var sending=session.SendFileAsync(source,ct:cancel.Token);
                    await entered.Task.WaitAsync(ct);
                    await session.PingAsync(ct);
                    cancel.Cancel();
                    await ExpectFailure(()=>sending);
                    await ended.Task.WaitAsync(TimeSpan.FromSeconds(6),ct);
                }
                hostUi.Progress=null;

                // Cancel after receiver created its staging file.
                var cancelled=Path.Combine(root,"cancelled.bin");
                var cancelledDone=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                hostUi.Choose=(_,_)=>Task.FromResult<string?>(cancelled);
                hostUi.Progress=p=>
                {
                    if(p.Phase==FileTransferPhase.Transferring)host.CancelFileTransfer();
                    if(!p.Active)cancelledDone.TrySetResult();
                };
                await ExpectFailure(async()=>{if(!(await session.SendFileAsync(source,ct:ct)).Accepted)throw new IOException();});
                await cancelledDone.Task.WaitAsync(ct);
                hostUi.Progress=null;
                Check(!File.Exists(cancelled),"Cancelled transfer committed.");NoPart(root);
                await session.PingAsync(ct);
            }

            // A raw approved control channel lets us exercise token/cert
            // binding and a forged digest without exposing a production token.
            using var rawTcp=new TcpClient(AddressFamily.InterNetwork);
            await rawTcp.ConnectAsync(host.Endpoint.Address,host.Endpoint.Port,ct);
            await using var control=await SecureHandshake.AuthenticateClientAsync(rawTcp,a,b.Id,ct);
            await FrameCodec.WriteAsync(control,new Envelope{Hello=SecureHandshake.NewHello(a)},ct);
            _=await SecureHandshake.ReadHelloAsync(control,ct);
            Check(await SecureHandshake.ReadDecisionAsync(control,ct),"Raw control pairing rejected.");
            await SecureHandshake.WriteDecisionAsync(control,true,ct);
            var caps=(await FrameCodec.ReadAsync(control,ct)).Capabilities;
            var token=caps.FileSessionToken;
            Check(token.Length==32,"Missing session token.");
            int selections=hostUi.Selections;
            await using(var wrong=await OpenRawAsync(c,b,host.Endpoint,token,ct))
                Check(!await SecureHandshake.ReadDecisionAsync(wrong.Stream,ct),"Different certificate reused token.");
            await using(var wrong=await OpenRawAsync(a,b,host.Endpoint,ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32)),ct))
                Check(!await SecureHandshake.ReadDecisionAsync(wrong.Stream,ct),"Invalid token accepted.");
            Check(selections==hostUi.Selections,"Invalid token reached picker.");

            var corrupt=Path.Combine(root,"corrupt.bin");
            var final=new TaskCompletionSource<FileTransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostUi.Choose=(_,_)=>Task.FromResult<string?>(corrupt);
            hostUi.Progress=p=>{if(!p.Active)final.TrySetResult(p);};
            await using(var channel=await OpenRawAsync(a,b,host.Endpoint,token,ct))
            {
                Check(await SecureHandshake.ReadDecisionAsync(channel.Stream,ct),"Valid channel refused.");
                await FrameCodec.WriteAsync(channel.Stream,new Envelope{FileOffer=new FileOffer{Accepted=true,
                    Manifest=new FileManifest{Name="corrupt.bin",Size=3}}},ct);
                Check(await SecureHandshake.ReadDecisionAsync(channel.Stream,ct),"Destination not ready.");
                await channel.Stream.WriteAsync(new byte[]{1,2,3},ct);
                await FrameCodec.WriteAsync(channel.Stream,new Envelope{FileDigest=new FileDigest{Sha256=ByteString.CopyFrom(new byte[32])}},ct);
                await ExpectFailure(async()=>{_ = await FrameCodec.ReadAsync(channel.Stream,ct);});
            }
            Check((await final.Task.WaitAsync(ct)).Phase==FileTransferPhase.Failed,"Bad digest not rejected.");
            Check(!File.Exists(corrupt),"Corrupted file committed.");NoPart(root);
            await FrameCodec.WriteAsync(control,new Envelope{Close=new Close()},ct);
            // Control close races with the data channel accept, so wait for
            // the actual Listening state rather than a fixed sleep.
            Console.WriteLine("PASS file metadata, per-file consent, bidirectional transfer, empty file, no overwrite, cancellation, independent heartbeat, token/certificate binding and SHA-256 rejection.");
        }
        finally{Directory.Delete(root,true);}
    }

    private sealed class RawChannel(TcpClient tcp,SslStream stream):IAsyncDisposable
    {
        public SslStream Stream=>stream;
        public async ValueTask DisposeAsync(){try{await stream.DisposeAsync();}finally{tcp.Dispose();}}
    }
    private static async Task<RawChannel> OpenRawAsync(DeviceIdentity client,DeviceIdentity host,IPEndPoint endpoint,ByteString token,CancellationToken ct)
    {
        var tcp=new TcpClient(AddressFamily.InterNetwork);
        SslStream? ssl=null;
        try
        {
            await tcp.ConnectAsync(endpoint.Address,endpoint.Port,ct);
            ssl=await SecureHandshake.AuthenticateClientAsync(tcp,client,host.Id,ct);
            await FrameCodec.WriteAsync(ssl,new Envelope{FileOpen=new FileOpen{Token=token,Direction=FileDirection.FileUpload}},ct);
            return new(tcp,ssl);
        }
        catch{if(ssl is not null)await ssl.DisposeAsync();tcp.Dispose();throw;}
    }
}
