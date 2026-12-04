using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Google.Protobuf;
using NRemote.Core;
using NRemote.Protocol;

internal static class InputChannelVerification
{
    private static void Check(bool ok,string message)
    {if(!ok)throw new InvalidOperationException(message);}
    private static async Task Reject<T>(Func<Task> action) where T:Exception
    {try{await action();}catch(T){return;}throw new InvalidOperationException("Expected "+typeof(T).Name);}
    private static InputBatch Key(bool down,uint generation=0)
    {
        var batch=new InputBatch{Generation=generation};
        batch.Events.Add(new InputEvent{Kind=InputKind.InputKey,Code=30,Down=down});
        return batch;
    }
    private static Task<DesktopAnswer> Answer(DesktopOffer _,IPAddress __,IPAddress ___,CancellationToken ____)
        =>Task.FromResult(new DesktopAnswer{Sdp="v=0\r\n"});

    internal static async Task RunAsync()
    {
        var root=Path.Combine(Path.GetTempPath(),"NRemote.InputLane."+Guid.NewGuid().ToString("N"));
        try
        {
            using var aStore=new MemoryIdentityStore();using var bStore=new MemoryIdentityStore();
            using var a=DeviceIdentity.LoadOrCreate(aStore,"Input lane controller");
            using var b=DeviceIdentity.LoadOrCreate(bStore,"Input lane host");
            var at=new TrustStore(Path.Combine(root,"a"));var bt=new TrustStore(Path.Combine(root,"b"));
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));var ct=deadline.Token;
            var display=new Display{Id="input-probe",Name="Synthetic input display",Primary=true,DpiX=96,DpiY=96,
                Current=new DisplayMode{Width=1920,Height=1080,RefreshMillihz=60000}};
            var clipboard=new BlockingClipboard();
            ProbeDesktop? desktop=null;
            await using var host=new HostServer(b,bt,(_,_)=>Task.FromResult(true),()=>
            {
                var caps=new Capabilities{HostOs="Synthetic input verification",DesktopStreaming=true,DisplayConfiguration=true};
                caps.Displays.Add(display.Clone());return caps;
            },new IPEndPoint(IPAddress.Loopback,0),IPAddress.IsLoopback,
                (request,_,_,_,_)=>Task.FromResult<IHostDesktopSession?>(desktop=new ProbeDesktop(display,request)),clipboard);
            host.Start();
            async Task<ControlSession> Connect()=>await SessionClient.ConnectAsync(a,at,IPAddress.Loopback,host.Endpoint.Port,b.Id,
                (_,_)=>Task.FromResult(true),ct,IPAddress.IsLoopback);
            await using var session=await Connect();
            Check(session.Capabilities.InputSessionToken.IsEmpty,"Private input capability leaked.");
            await Reject<InvalidOperationException>(()=>session.SendInputAsync(Key(true),ct));
            // An authenticated device alone cannot open a secondary lane.
            async Task DeniedOpen(ByteString token)
            {
                using var tcp=new TcpClient(new IPEndPoint(IPAddress.Loopback,0)){NoDelay=true};
                await tcp.ConnectAsync(host.Endpoint.Address,host.Endpoint.Port,ct);
                await using var ssl=await SecureHandshake.AuthenticateClientAsync(tcp,a,b.Id,ct);
                await FrameCodec.WriteAsync(ssl,new Envelope{InputOpen=new InputOpen{Token=token}},ct);
                Check(!await SecureHandshake.ReadDecisionAsync(ssl,ct),"Unauthorized secondary channel admitted.");
            }
            await DeniedOpen(ByteString.CopyFrom(new byte[32]));
            var request=new DesktopStart{DisplayId=display.Id,Fps=60,Bitrate=8_000_000,RequestInput=true,RequestClipboard=true,
                DisplayIntent=new DisplayIntent{Policy=DisplayResolutionPolicy.ResolutionFollowViewport,
                    Mode=display.Current.Clone(),DynamicFollow=true}};
            var offer=await session.StartDesktopAsync(request,Answer,ct);
            var probe=desktop??throw new InvalidOperationException("Probe not created.");
            Check(offer.InputGranted,"Input grant missing.");
            var read=session.ExchangeClipboardAsync(null,ct);
            await clipboard.Entered.Task.WaitAsync(ct);
            try
            {
                // The ordinary control request remains deliberately blocked.
                // The key must still arrive and be acknowledged on its own lane.
                await session.SendInputAsync(Key(true),ct).WaitAsync(TimeSpan.FromSeconds(2),ct);
                Check(probe.Held&&!read.IsCompleted,"Input still waits for the clipboard RPC.");
                await session.SendInputAsync(Key(false),ct);
                Check(!probe.Held,"Key release was lost.");
            }
            finally{clipboard.Release.TrySetResult();}
            Check((await read).Accepted,"Clipboard completion failed.");
            var mode=new DisplayMode{Width=1600,Height=900,RefreshMillihz=60000};
            var blocked=new InputBarrier();
            probe.Barrier=blocked;
            Task<DesktopOffer>? transition=null;
            try
            {
                await session.QueueInputAsync(Key(true),ct).WaitAsync(TimeSpan.FromSeconds(1),ct);
                await blocked.Entered.Task.WaitAsync(ct);
                for(int i=1;i<8;++i)
                    await session.QueueInputAsync(Key((i&1)==0),ct).WaitAsync(TimeSpan.FromSeconds(1),ct);
                using var cancel=new CancellationTokenSource();
                var ninth=session.QueueInputAsync(Key(true),cancel.Token);
                Check(!ninth.IsCompleted,"Input credit window is unbounded.");
                await cancel.CancelAsync();
                await Reject<OperationCanceledException>(()=>ninth);
                transition=session.ResizeDesktopAsync(mode,0,Answer,ct);
                Check(!transition.IsCompleted&&probe.Offer.Generation==1,"Resize skipped its input fence.");
            }
            finally{blocked.Release.TrySetResult();}
            var resized=await transition!;
            Check(probe.AppliedKeys>=10,"Pipelined key batches were lost.");
            Check(resized.Accepted&&resized.Generation==2&&!probe.Held,"Resize did not release previous generation input.");
            await Reject<InvalidDataException>(()=>session.SendInputAsync(Key(true,1),ct));
            await session.SendInputAsync(Key(true,2),ct);
            Check(probe.Held,"New-generation input not delivered.");
            probe.RejectResize=true;
            var rejected=await session.ResizeDesktopAsync(display.Current,0,Answer,ct);
            Check(!rejected.Accepted&&!probe.Held,"Rejected resize did not preserve/release the old generation.");
            await session.SendInputAsync(Key(true,2),ct);
            await session.StopDesktopAsync(ct);
            Check(probe.Disposed&&!probe.Held,"Desktop stop did not release input.");
            await Reject<InvalidOperationException>(()=>session.SendInputAsync(Key(true),ct));
            await session.PingAsync(ct);
            offer=await session.StartDesktopAsync(request,Answer,ct);
            var next=desktop??throw new InvalidOperationException("New probe missing.");
            await session.SendInputAsync(Key(true),ct);
            Check(next.Held,"Input lane did not survive desktop restart.");
            bt.Revoke(a.Id);
            await next.Ended.Task.WaitAsync(ct);
            Check(!next.Held,"Revocation retained injected keys.");
            Console.WriteLine("PASS independent authenticated input lane; eight writes without round trips, bounded credit, ordered acknowledgement fence, desktop restart and revocation.");
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    private sealed class BlockingClipboard:ITextClipboard
    {
        public TaskCompletionSource Entered{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<string?> ReadTextAsync(CancellationToken ct)
        {Entered.TrySetResult();await Release.Task.WaitAsync(ct);return "synthetic";}
        public Task WriteTextAsync(string text,CancellationToken ct)=>Task.CompletedTask;
    }

    private sealed class InputBarrier
    {
        public TaskCompletionSource Entered{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class ProbeDesktop(Display display,DesktopStart request):IHostDesktopSession
    {
        public DesktopOffer Offer{get;private set;}=new(){Accepted=true,Display=display.Clone(),
            Width=display.Current.Width,Height=display.Current.Height,Fps=request.Fps,Bitrate=request.Bitrate,
            Sdp="v=0\r\n",Generation=1,InputGranted=request.RequestInput,ClipboardGranted=request.RequestClipboard,
            DynamicFollow=true,ConfigurationApplied=true};
        public bool IsHealthy=>!Disposed;
        public bool Held,Disposed,RejectResize;
        public InputBarrier? Barrier;
        public int AppliedKeys;
        public TaskCompletionSource Ended{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ApplyAnswerAsync(DesktopAnswer answer,CancellationToken ct)=>Task.CompletedTask;
        public void HandleInput(InputBatch batch)
        {
            Check(!Disposed&&batch.Generation==Offer.Generation,"Input crossed desktop lifetime.");
            if(Interlocked.Exchange(ref Barrier,null) is { } barrier)
            {
                barrier.Entered.TrySetResult();
                barrier.Release.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            }
            foreach(var e in batch.Events)
                if(e.Kind==InputKind.InputReleaseAll)Held=false;
                else if(e.Kind==InputKind.InputKey){Held=e.Down;AppliedKeys++;}
        }
        public Task<DesktopOffer> ResizeAsync(DesktopResize request,CancellationToken ct)
        {
            Check(!Held,"Resize raced held input.");
            if(RejectResize)return Task.FromResult(new DesktopOffer{Accepted=false,Reason="Synthetic preflight rejection"});
            var next=Offer.Clone();next.Generation++;next.Display.Current=request.Mode.Clone();
            next.Width=request.Mode.Width;next.Height=request.Mode.Height;Offer=next;return Task.FromResult(next);
        }
        public ValueTask DisposeAsync(){Held=false;Disposed=true;Ended.TrySetResult();return ValueTask.CompletedTask;}
    }
}
