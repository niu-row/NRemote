using System.Net;
using System.Security.Cryptography;
using NRemote.Core;
using NRemote.Protocol;

if(args is ["--lan-peer",var localAddress,var remoteAddress])
{
    await LanPeerVerification.RunAsync(IPAddress.Parse(localAddress),IPAddress.Parse(remoteAddress));return;
}

if(args is ["--file-peer",var fileLocal,var fileRemote])
{
    await FileLanVerification.RunAsync(IPAddress.Parse(fileLocal),IPAddress.Parse(fileRemote));return;
}
if(args is ["--desktop-lifecycle"])
{
    await DesktopLifecycleVerification.RunAsync();return;
}
if(args is ["--resident-authorization"])
{
    await ResidentAuthorizationVerification.RunAsync();return;
}
await ControlLifecycleVerification.RunAsync();
await InputChannelVerification.RunAsync();
await ResidentAuthorizationVerification.RunAsync();
await DesktopLifecycleVerification.RunAsync();
await ClipboardVerification.RunAsync();
await FileTransferVerification.RunAsync();
ScaleVerification.Run();
VerifyCursorProtocol();

// The integer rectangles consumed by both native renderers also define the
// input coordinate transform, including negative origins and downscaled media.
var frame=new PixelSize(1920,1080);
var viewport=new PixelSize(1000,1000);
var desktop=new Display { X=-3840,Y=100,Current=new DisplayMode{Width=3840,Height=2160} };
var fit=new ViewportTransform(frame,new(3840,2160),viewport,desktop.X,desktop.Y,ViewScaleMode.Fit);
var raster=MediaViewport.Create(fit,frame,viewport);
Check(!raster.TryMap(500,10,viewport,desktop,out _),"Raster letterbox must reject input.");
Check(raster.TryMap(500,500,viewport,desktop,out var center)&&center==(-1920,1180),"Raster center mapping failed.");
Check(!raster.TryMap(500,500,new(1001,1000),desktop,out _),"Stale viewport must reject input.");
Console.WriteLine("PASS shared raster clipping and physical coordinate mapping.");

var root=Path.Combine(Path.GetTempPath(),"NRemote.Portable."+Guid.NewGuid().ToString("N"));
try
{
    using var aStore=new MemoryIdentityStore();
    using var bStore=new MemoryIdentityStore();
    using var a=DeviceIdentity.LoadOrCreate(aStore,"Portable A");
    using var b=DeviceIdentity.LoadOrCreate(bStore,"Portable B");
    using(var reloaded=DeviceIdentity.LoadOrCreate(aStore,"Portable A"))
        Check(a.Id==reloaded.Id,"Identity changed during reload.");
    var at=new TrustStore(Path.Combine(root,"a"));
    var bt=new TrustStore(Path.Combine(root,"b"));
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var ct=timeout.Token;
    // Both peers use the exact same application layer to act as either role.
    await Exercise(a,at,b,bt,ct);
    await Exercise(b,bt,a,at,ct);
    Console.WriteLine("PASS platform-independent identity, bidirectional mutual TLS, pairing, capabilities, heartbeat and trust.");
}
finally { if(Directory.Exists(root))Directory.Delete(root,true); }

static void VerifyCursorProtocol()
{
    var offer=new DesktopOffer{Generation=7,Width=2880,Height=1800,InputGranted=true,SeparateCursor=true};
    var cursor=new CursorState{Generation=7,Visible=true,OnDisplay=true,X=200,Y=150,Shape=1,
        Width=32,Height=32,HotspotX=15,HotspotY=15,Rgba=Google.Protobuf.ByteString.CopyFrom(new byte[32*32*4])};
    DesktopProtocol.ValidateCursor(cursor,offer,0);
    var cached=cursor.Clone();cached.Rgba=Google.Protobuf.ByteString.Empty;
    DesktopProtocol.ValidateCursor(cached,offer,1);
    DesktopProtocol.ValidateCursor(new CursorState{Generation=7,Visible=true},offer,0);
    void Reject(Action<CursorState> change,ulong known=0)
    {
        var state=cursor.Clone();change(state);
        try{DesktopProtocol.ValidateCursor(state,offer,known);}
        catch(InvalidDataException){return;}
        throw new InvalidOperationException("Invalid cursor state was accepted.");
    }
    Reject(s=>s.Generation=6);
    Reject(s=>s.X=-1);
    Reject(s=>s.Y=1800);
    Reject(s=>{s.OnDisplay=false;s.X=s.Y=0;});
    Reject(s=>s.Visible=false);
    Reject(s=>s.Width=129);
    Reject(s=>s.HotspotX=32);
    Reject(s=>s.Rgba=Google.Protobuf.ByteString.Empty);
    Reject(s=>s.Shape=0);
    Reject(_=>{},1);
    var unnegotiated=offer.Clone();unnegotiated.SeparateCursor=false;
    try{DesktopProtocol.ValidateCursor(cursor,unnegotiated,0);}
    catch(InvalidDataException){Console.WriteLine("PASS negotiated cursor shape, cache, visibility, generation and bounds.");return;}
    throw new InvalidOperationException("Unnegotiated cursor state accepted.");
}

static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
static async Task Exercise(DeviceIdentity controller,TrustStore controllerTrust,DeviceIdentity host,TrustStore hostTrust,CancellationToken ct)
{
    string? hostCode=null,controllerCode=null;
    await using var listener=new HostServer(host,hostTrust,(approval,_)=>{
        hostCode=approval.VerificationCode;return Task.FromResult(approval.PeerId==controller.Id);
    },()=>new Capabilities{HostOs="Portable verification"},new IPEndPoint(IPAddress.Loopback,0),IPAddress.IsLoopback);
    listener.Start();
    await using var session=await SessionClient.ConnectAsync(controller,controllerTrust,IPAddress.Loopback,
        listener.Endpoint.Port,host.Id,(approval,_)=>{
            controllerCode=approval.VerificationCode;return Task.FromResult(approval.PeerId==host.Id);
        },ct,IPAddress.IsLoopback);
    Check(hostCode is not null&&hostCode==controllerCode,"Pairing codes differ.");
    var rtt=await session.PingAsync(ct);
    Check(controllerTrust.Contains(host.Id)&&hostTrust.Contains(controller.Id),"Mutual trust not persisted.");
    Console.WriteLine($"PASS {controller.Name} -> {host.Name}: {session.Encryption}, RTT {rtt.TotalMilliseconds:0.0} ms");
}
