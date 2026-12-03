using System.Net;
using Google.Protobuf;
using NRemote.Core;
using NRemote.Protocol;

internal static class ClipboardVerification
{
    private const string Sample = "NRemote 剪贴板验收 — café 😀\r\nsecond line";
    private static void Check(bool ok,string message) { if(!ok) throw new InvalidOperationException(message); }
    private static void Invalid(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid clipboard payload was accepted.");
    }
    internal static async Task RunAsync()
    {
        Check(ClipboardProtocol.Decode(ClipboardProtocol.Encode(Sample)) == Sample, "Unicode changed.");
        var max = new string('x', ClipboardProtocol.MaxUtf8Bytes);
        Check(ClipboardProtocol.Decode(ClipboardProtocol.Encode(max)) == max, "Limit boundary changed.");
        Invalid(()=>ClipboardProtocol.Encode(max+"x"));
        Invalid(()=>ClipboardProtocol.Encode("\0"));
        Invalid(()=>ClipboardProtocol.Encode("\ud800"));
        Invalid(()=>ClipboardProtocol.Decode(ByteString.CopyFrom(new byte[]{0xc0,0x80})));
        Invalid(()=>ClipboardProtocol.Validate(new ClipboardExchange{Generation=1,Read=true,Utf8Text=ByteString.CopyFromUtf8("x")}));
        Invalid(()=>ClipboardProtocol.Validate(new ClipboardExchange{Generation=0,Read=true}));
        Invalid(()=>ClipboardProtocol.ReadResult(new ClipboardResult{Accepted=true,Utf8Text=ByteString.CopyFromUtf8("x")},false));
        Invalid(()=>ClipboardProtocol.ReadResult(new ClipboardResult{Accepted=false,Utf8Text=ByteString.CopyFromUtf8("x")},true));

        var root=Path.Combine(Path.GetTempPath(),"NRemote.ClipboardVerify."+Guid.NewGuid().ToString("N"));
        try
        {
            using var aStore=new MemoryIdentityStore();using var bStore=new MemoryIdentityStore();
            using var a=DeviceIdentity.LoadOrCreate(aStore,"Clipboard controller");
            using var b=DeviceIdentity.LoadOrCreate(bStore,"Clipboard host");
            var at=new TrustStore(Path.Combine(root,"a"));var bt=new TrustStore(Path.Combine(root,"b"));
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=timeout.Token;
            var clipboard=new FakeClipboard {Text="original synthetic text"};
            var display=new Display {Id="clipboard-test",Name="Synthetic display",Primary=true,DpiX=96,DpiY=96,
                Current=new DisplayMode{Width=1920,Height=1080,RefreshMillihz=60000}};
            bool allow=false;
            await using var server=new HostServer(b,bt,(peer,_)=>Task.FromResult(peer.PeerId==a.Id),()=>
            {
                var caps=new Capabilities{HostOs="Synthetic clipboard verification",DesktopStreaming=true};
                caps.Displays.Add(display.Clone());return caps;
            },new IPEndPoint(IPAddress.Loopback,0),IPAddress.IsLoopback,
            (request,_,_,_,_)=>Task.FromResult<IHostDesktopSession?>(request.RequestClipboard&&!allow?null:new ProbeDesktop(display,request)),
            clipboard);
            server.Start();
            await using var session=await SessionClient.ConnectAsync(a,at,IPAddress.Loopback,server.Endpoint.Port,b.Id,
                (peer,_)=>Task.FromResult(peer.PeerId==b.Id),ct,IPAddress.IsLoopback);
            Check(session.Capabilities.ClipboardText,"Clipboard capability missing.");
            Check(!(await session.ExchangeClipboardAsync(null,ct)).Accepted,"Read before desktop accepted.");
            Check(!(await session.ExchangeClipboardAsync(Sample,ct)).Accepted,"Write before desktop accepted.");
            Check(clipboard.Reads==0&&clipboard.Writes==0,"Clipboard accessed before authorization.");
            var request=new DesktopStart{DisplayId=display.Id,Fps=30,Bitrate=8_000_000};
            static Task<DesktopAnswer> Answer(DesktopOffer _,IPAddress __,IPAddress ___,CancellationToken ____) =>
                Task.FromResult(new DesktopAnswer{Sdp="v=0\r\n"});
            var offer=await session.StartDesktopAsync(request,Answer,ct);
            Check(offer.Accepted&&!offer.ClipboardGranted,"Default desktop unexpectedly grants clipboard.");
            Check(!(await session.ExchangeClipboardAsync(null,ct)).Accepted,"Unauthorized read accepted.");
            await session.StopDesktopAsync(ct);
            request.RequestClipboard=true;
            offer=await session.StartDesktopAsync(request,Answer,ct);
            Check(!offer.Accepted,"Declined authorization accepted.");
            Check(clipboard.Reads==0&&clipboard.Writes==0,"Declined authorization touched clipboard.");
            allow=true;
            offer=await session.StartDesktopAsync(request,Answer,ct);
            Check(offer.Accepted&&offer.ClipboardGranted&&!offer.InputGranted,"Independent clipboard permission failed.");
            Check((await session.ExchangeClipboardAsync(Sample,ct)).Accepted&&clipboard.Text==Sample,"Send failed.");
            var read=await session.ExchangeClipboardAsync(null,ct);
            Check(read.Accepted&&read.Text==Sample,"Receive failed.");
            Check(clipboard.Reads==1&&clipboard.Writes==1,"Unexpected clipboard operations.");
            Check((await session.ExchangeClipboardAsync(max,ct)).Accepted,"Maximum allowed payload failed.");
            Check((await session.ExchangeClipboardAsync(null,ct)).Text==max,"Maximum allowed payload corrupted.");
            clipboard.Text=null;
            Check(!(await session.ExchangeClipboardAsync(null,ct)).Accepted,"Empty read unexpectedly succeeded.");
            clipboard.Text=max+"x";
            Check(!(await session.ExchangeClipboardAsync(null,ct)).Accepted,"Oversized remote text unexpectedly succeeded.");
            await session.PingAsync(ct);
            await session.StopDesktopAsync(ct);
            var before=clipboard.Reads;
            Check(!(await session.ExchangeClipboardAsync(null,ct)).Accepted&&clipboard.Reads==before,"Clipboard accessible after stop.");
            await session.PingAsync(ct);
            Console.WriteLine("PASS clipboard capability, explicit authorization, UTF-8 bounds, bidirectional TLS transfer and session cleanup.");
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }

    private sealed class FakeClipboard : ITextClipboard
    {
        public string? Text;
        public int Reads,Writes;
        public Task<string?> ReadTextAsync(CancellationToken ct){ct.ThrowIfCancellationRequested();++Reads;return Task.FromResult(Text);}
        public Task WriteTextAsync(string text,CancellationToken ct){ct.ThrowIfCancellationRequested();++Writes;Text=text;return Task.CompletedTask;}
    }
    private sealed class ProbeDesktop(Display display,DesktopStart request):IHostDesktopSession
    {
        public DesktopOffer Offer {get;}=new(){Accepted=true,Display=display.Clone(),Width=display.Current.Width,Height=display.Current.Height,
            Fps=request.Fps,Bitrate=request.Bitrate,Sdp="v=0\r\n",Generation=1,ClipboardGranted=request.RequestClipboard};
        public bool IsHealthy=>true;
        public Task ApplyAnswerAsync(DesktopAnswer answer,CancellationToken ct)=>Task.CompletedTask;
        public void HandleInput(InputBatch batch)=>throw new InvalidOperationException("Input not permitted.");
        public Task<DesktopOffer> ResizeAsync(DesktopResize request,CancellationToken ct)=>throw new InvalidOperationException("Resize not permitted.");
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
