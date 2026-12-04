using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Google.Protobuf;
using NRemote.Core;
using NRemote.Protocol;

internal static class ControlLifecycleVerification
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "NRemote.ControlLifecycle." + Guid.NewGuid().ToString("N"));
        try
        {
            using var aStore = new MemoryIdentityStore();
            using var bStore = new MemoryIdentityStore();
            using var a = DeviceIdentity.LoadOrCreate(aStore, "Control lifecycle A");
            using var b = DeviceIdentity.LoadOrCreate(bStore, "Control lifecycle B");
            var trust = new TrustStore(root);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var display = new Display { Id = "probe", Name = "Synthetic display", Primary = true, DpiX = 96, DpiY = 96,
                Current = new DisplayMode { Width = 1920, Height = 1080, RefreshMillihz = 60000 } };
            var caps = new Capabilities { HostOs = "Synthetic control verification", DesktopStreaming = true };
            caps.Displays.Add(display);
            async Task<(ControlSession Session, TcpClient Peer, SslStream Remote)> Pair()
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                TcpClient? peer = null;
                SslStream? local = null, remote = null;
                try
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
                    peer = await listener.AcceptTcpClientAsync(ct);
                    peer.NoDelay = true;
                    var server = SecureHandshake.AuthenticateServerAsync(peer, b, ct);
                    local = await SecureHandshake.AuthenticateClientAsync(tcp, a, b.Id, ct);
                    remote = await server;
                    return (new ControlSession(tcp, local, b.Id, b.Name, caps.Clone(), a, trust), peer, remote);
                }
                catch
                {
                    if (local is not null) await local.DisposeAsync();
                    if (remote is not null) await remote.DisposeAsync();
                    tcp.Dispose(); peer?.Dispose(); throw;
                }
            }

            var promptEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var promptCancelled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using(var host=new HostServer(b,new TrustStore(Path.Combine(root,"host")),
                async (_,token)=>{await promptEntered.Task.WaitAsync(token);return false;},
                ()=>throw new InvalidOperationException("Denied session exposed capabilities."),
                new IPEndPoint(IPAddress.Loopback,0),IPAddress.IsLoopback))
            {
                host.Start();
                await Reject<System.Security.Authentication.AuthenticationException>(()=>
                    SessionClient.ConnectAsync(a,trust,IPAddress.Loopback,host.Endpoint.Port,b.Id,
                        async (_,token)=>
                        {
                            promptEntered.TrySetResult();
                            try{await Task.Delay(Timeout.InfiniteTimeSpan,token);return true;}
                            finally{promptCancelled.TrySetResult();}
                        },ct,IPAddress.IsLoopback));
                await promptCancelled.Task.WaitAsync(ct);
            }

            var first = await Pair();
            using (first.Peer)
            await using (first.Remote)
            await using (var session = first.Session)
            {
                var batch = new InputBatch();
                batch.Events.Add(new InputEvent { Kind = InputKind.InputReleaseAll });
                await Reject<InvalidOperationException>(() => session.SendInputAsync(batch, ct));
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    await Reject<OperationCanceledException>(() => session.PingAsync(cancelled.Token));
                }
                // Neither local validation nor cancellation before transmission
                // may retire an otherwise usable authenticated connection.
                var valid = session.PingAsync(ct);
                var request = await FrameCodec.ReadAsync(first.Remote, ct);
                Check(request.PayloadCase == Envelope.PayloadOneofCase.Ping, "Expected heartbeat.");
                await FrameCodec.WriteAsync(first.Remote, new Envelope { Pong = request.Ping }, ct);
                await valid;
                using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pending = session.PingAsync(interrupt.Token);
                var read = await FrameCodec.ReadAsync(first.Remote, ct);
                Check(read.PayloadCase == Envelope.PayloadOneofCase.Ping, "Expected outstanding heartbeat.");
                interrupt.Cancel();
                await Reject<OperationCanceledException>(() => pending);
                // A late pong must never be consumed by the next request.
                await Reject<IOException>(() => session.PingAsync(ct));
            }

            var second = await Pair();
            using (second.Peer)
            await using (second.Remote)
            await using (var session = second.Session)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var request = new DesktopStart { DisplayId = display.Id, Fps = 60, Bitrate = 8_000_000 };
                var pending = session.StartDesktopAsync(request, async (_, _, _, token) =>
                {
                    entered.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException)
                    {
                        cancelling.TrySetResult();
                        await release.Task.WaitAsync(ct);
                        throw;
                    }
                    throw new InvalidOperationException("Expected cancellation.");
                }, ct);
                Check((await FrameCodec.ReadAsync(second.Remote, ct)).PayloadCase == Envelope.PayloadOneofCase.DesktopStart,
                    "Expected desktop request.");
                await FrameCodec.WriteAsync(second.Remote, new Envelope { DesktopOffer = new DesktopOffer
                {
                    Accepted = true, Display = display.Clone(), Width = 1920, Height = 1080, Fps = 60,
                    Bitrate = request.Bitrate, Sdp = "v=0\r\n", Generation = 1
                } }, ct);
                await entered.Task.WaitAsync(ct);
                try
                {
                    var abort = session.AbortAsync().AsTask();
                    var dispose = session.DisposeAsync().AsTask();
                    await cancelling.Task.WaitAsync(ct);
                    Check(ReferenceEquals(abort, dispose) && !abort.IsCompleted,
                        "Shutdown completed before the in-flight answer callback released its resources.");
                    release.TrySetResult();
                    await Reject<OperationCanceledException>(() => pending);
                    await Task.WhenAll(abort, dispose).WaitAsync(ct);
                }
                finally { release.TrySetResult(); }
            }

            var lifetime = new FileTransferLifetime(ct);
            var operation = lifetime.TryBegin(ct) ?? throw new InvalidOperationException("File lifetime unavailable.");
            var close1 = lifetime.CloseAsync();
            var close2 = lifetime.CloseAsync();
            Check(ReferenceEquals(close1, close2) && !close1.IsCompleted && lifetime.TryBegin(ct) is null,
                "Concurrent file scope closure must join and prevent new operations.");
            lifetime.End(operation.Token, operation.Done);
            await close1.WaitAsync(ct);

            // Protobuf messages must retain their own bytes after the
            // underlying large plaintext read buffer has been returned.
            var payload = ByteString.CopyFrom(new byte[128 * 1024].Select((_, i) => (byte)(i % 251)).ToArray());
            using var stream = new MemoryStream();
            var envelope = new Envelope { ClipboardExchange = new ClipboardExchange { Utf8Text = payload } };
            await FrameCodec.WriteAsync(stream, envelope, ct);
            stream.Position = 0;
            var retained = await FrameCodec.ReadAsync(stream, ct);
            stream.Position = 0;
            stream.SetLength(0);
            await FrameCodec.WriteAsync(stream, new Envelope { ClipboardExchange = new ClipboardExchange
                { Utf8Text = ByteString.CopyFrom(new byte[payload.Length]) } }, ct);
            stream.Position = 0;
            await FrameCodec.ReadAsync(stream, ct);
            Check(retained.ClipboardExchange.Utf8Text.Equals(payload), "Pooled frame changed retained plaintext.");
            Console.WriteLine("PASS mutual refusal cancels the peer prompt; control transaction cancellation, local preflight, shared shutdown, file lifetime and pooled framing.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
