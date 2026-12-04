using System.Diagnostics;
using System.Net;
using NRemote.Core;
using NRemote.Protocol;
#if WINDOWS
using NRemote.Windows;
#else
using NRemote.Mac;
using NRemote.Mac.App;
#endif

// Explicit, short-lived, certificate-pinned LAN verification. Never added to
// the shipping application's entry points. No clipboard or file access. Input is denied unless an explicitly isolated probe window is selected.
// The opt-in --system-scale test permits one reversible change on the explicitly selected display.
bool withSuper=args.Contains("--super-screen");
bool withScale=args.Contains("--system-scale")||withSuper;
bool withMacInput=args.Contains("--mac-input-probe");
bool withLatency=args.Contains("--latency-probe");
bool withInput=args.Contains("--input-probe")||withMacInput||withLatency;
bool withControlLease=args.Contains("--control-lease");
bool withCursorSample=args.Contains("--cursor-sample");
bool withSeparateCursor=args.Contains("--separate-cursor");
bool withVsyncComparison=args.Contains("--compare-vsync");
if(withLatency&&(!withSuper||!withSeparateCursor||withMacInput||withControlLease||
    withCursorSample||withVsyncComparison||args.Contains("--input-probe")||args.Contains("--hdr10")||args.Contains("--audio")))return 2;
#if WINDOWS
if(withLatency&&args.FirstOrDefault()!="--send")return 2;
#else
if(withLatency&&args.FirstOrDefault()!="--receive")return 2;
#endif
if(withVsyncComparison&&(!withSuper||!withControlLease||withInput))return 2;
if(withSeparateCursor&&(!withSuper||!(withInput||withControlLease)||withCursorSample))return 2;
if(withCursorSample&&(!withSuper||!withInput))return 2;
bool withControl=withInput||withControlLease;
if(withControlLease&&(!withSuper||withInput))return 2;
if(withMacInput&&(withSuper||withScale||args.Contains("--input-probe"))||withInput&&!withMacInput&&!withSuper)return 2;
#if WINDOWS
if(withMacInput&&args.FirstOrDefault()=="--send")return 2;
#else
if(withMacInput&&args.FirstOrDefault()=="--receive")return 2;
#endif
int BoundedOption(string name,int fallback,int min,int max)
{
    var options=args.Where(x=>x.StartsWith(name+"=",StringComparison.Ordinal)).ToArray();
    if(options.Length==0)return fallback;
    if(options.Length!=1||!int.TryParse(options[0][(name.Length+1)..],out var value)||value<min||value>max)
        return -1;
    return value;
}
int resizeRounds=BoundedOption("--resize-rounds",withLatency?0:1,0,8);
int holdSeconds=BoundedOption("--hold-seconds",0,0,120);
if(withLatency&&resizeRounds!=0||resizeRounds<0||holdSeconds<0||resizeRounds>1&&!withSuper||holdSeconds>0&&withInput)return 2;
#if !WINDOWS
if(withSuper&&args.FirstOrDefault()=="--send")return 2;
#endif
var displayArgs=args.Where(x=>x.StartsWith("--display-id=",StringComparison.Ordinal)).ToArray();
if(displayArgs.Length>1)return 2;
var selectedId=displayArgs.SingleOrDefault()?["--display-id=".Length..];
if(selectedId is not null&&(selectedId.Length is <1 or >128||selectedId.Any(char.IsControl)))return 2;
#if WINDOWS
// dotnet-hosted tests have no WPF process manifest. Establish per-monitor
// awareness before creating any windows or reading a secondary monitor's DPI.
if((args is ["--list-displays"]||withScale&&args.FirstOrDefault()=="--send")&&!WindowsProbeDpi.Initialize())
{
    Console.Error.WriteLine("Run NRemote.Media.Tests.exe (manifest-aware apphost), not dotnet with the DLL, for per-monitor DPI verification.");
    return 2;
}
if(args is ["--list-displays"])
{
    foreach(var d in WindowsDisplayCatalog.Capabilities().Displays)
        Console.WriteLine($"{d.Id}: {d.Name}, primary={d.Primary}, managed={d.ManagedVirtual}, {d.Current.Width}x{d.Current.Height}@{d.Current.RefreshMillihz/1000.0:0.##}, scale={SystemScaling.Current(d)}, writable scales=[{string.Join(", ",d.Scales.Select(s=>s.DpiPercent+"%"))}]");
    return 0;
}
if(withScale&&args.FirstOrDefault()=="--send"&&selectedId is null)
{
    Console.Error.WriteLine("Windows scale verification requires --display-id=EXACT_ID; use --list-displays.");
    return 2;
}
#endif
var helpers=args.Where(x=>x.StartsWith("--scale-helper=",StringComparison.Ordinal)).ToArray();
#if !WINDOWS
if(helpers.Length==1 && withScale && args.FirstOrDefault()=="--send")
    MacDisplayGuardProtocol.UsePackagedHelper(helpers[0]["--scale-helper=".Length..]);
else if(helpers.Length!=0)
    return 2;
#else
if(helpers.Length!=0)return 2;
#endif
bool withAudio=args.Contains("--audio");
var codec=args.Contains("--444")?VideoCodec.Hevc444:args.Contains("--hdr10")?VideoCodec.HevcHdr10:args.Contains("--hevc")?VideoCodec.HevcMain:VideoCodec.H264Main;
args=args.Where(x=>x is not ("--audio" or "--hevc" or "--444" or "--hdr10" or "--system-scale" or "--super-screen" or "--input-probe" or "--mac-input-probe" or "--control-lease" or "--cursor-sample" or "--separate-cursor" or "--compare-vsync" or "--latency-probe") && !x.StartsWith("--scale-helper=",StringComparison.Ordinal) && !x.StartsWith("--display-id=",StringComparison.Ordinal) && !x.StartsWith("--resize-rounds=",StringComparison.Ordinal) && !x.StartsWith("--hold-seconds=",StringComparison.Ordinal)).ToArray();
uint requestedFps=30;
if (args.Length is < 3 or > 4 ||
    (args.Length==4 && (!uint.TryParse(args[3],out requestedFps) || requestedFps is < 1 or > 60)))
{
    Console.Error.WriteLine("Usage: NRemote.Media.Tests --send|--receive LOCAL_IPV4 PEER_IPV4 [FPS] [--audio] [--hevc|--444|--hdr10] [--system-scale|--super-screen] [--input-probe|--mac-input-probe|--control-lease] [--cursor-sample|--separate-cursor] [--compare-vsync] [--latency-probe] [--resize-rounds=0..8] [--hold-seconds=0..120] [--display-id=EXACT_ID] [--scale-helper=ABSOLUTE_APP_EXECUTABLE]");return 2;
}
var role=args[0];var localText=args[1];var remoteText=args[2];
if (
    role is not ("--send" or "--receive") ||
    !IPAddress.TryParse(localText, out var local) ||
    !IPAddress.TryParse(remoteText, out var remote) ||
    !LanNetwork.IsOnLink(remote) || !LanNetwork.Interfaces().Any(x => x.Address.Equals(local)))
{
    Console.Error.WriteLine("Usage: NRemote.Media.Tests --send|--receive LOCAL_IPV4 PEER_IPV4");
    return 2;
}
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100+resizeRounds*15+holdSeconds));
var ct = timeout.Token;
#if WINDOWS
return await RunAsync();
#else
int result = 1;
Task? work = null;
MacUi.Callback callback = (kind, _, _, _) =>
{
    if (kind == 1 && work is null)
    {
        MacUi.Status(withInput?"NRemote 输入验收，仅向专用测试窗口发送固定事件。":withScale?"NRemote 双机系统缩放验收：一次受恢复租约保护的实际缩放，断开后还原。不注入键鼠或保存画面。":"NRemote 双机只读媒体验证。不会注入键鼠、写入显示配置或保存画面。");
        work = Task.Run(async () =>
        {
            try { result = await RunAsync(); }
            finally { MacUi.Quit(); }
        });
    }
    else if (kind == 7) timeout.Cancel();
};
var uiResult = MacUi.Run(callback);
GC.KeepAlive(callback);
return uiResult == 0 ? result : 1;
#endif

async Task<int> RunAsync()
{
    Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
    Trace.AutoFlush=true;
    var root = Path.Combine(Path.GetTempPath(), "NRemote.MediaVerify." + Guid.NewGuid().ToString("N"));
    try
    {
        using var store = new MemoryIdentityStore();
        using var identity = DeviceIdentity.LoadOrCreate(store, "Media verification " + Environment.MachineName);
        var trust = new TrustStore(root);
        if (role == "--send") await SendAsync(identity, trust);
        else await ReceiveAsync(identity, trust);
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL " + ex.GetType().Name + ": " + ex.Message);
        return 1;
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

async Task<string[]> ReadPeerAsync(int count)
{
    var line = await Console.In.ReadLineAsync(ct);
    var values = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
    if (values.Length != count || !DeviceIdentity.IsFingerprint(values[0]))
        throw new InvalidDataException("Expected the exact ephemeral peer fingerprint.");
    return values;
}

Display SelectDisplay(Capabilities caps)=>selectedId is null
    ?caps.Displays.Single(d=>d.Primary)
    :caps.Displays.SingleOrDefault(d=>string.Equals(d.Id,selectedId,StringComparison.OrdinalIgnoreCase))
        ??throw new InvalidOperationException("Explicit display is unavailable: "+selectedId);

// Exercise a real oversized mode, not a rescaled physical desktop.
DisplayIntent SuperIntent()=>new()
{
    Policy=DisplayResolutionPolicy.ResolutionFollowController,
    Mode=new(){Width=2880,Height=1800,RefreshMillihz=60000},
    DpiPercent=150,AllowSuperScreen=true,DynamicFollow=true
};

Capabilities CapabilitiesForProbe()
{
#if WINDOWS
    var caps = WindowsDisplayCatalog.Capabilities();
#else
    var caps = MacPlatform.Capabilities();
#endif
    if(!withSuper)caps.VirtualDisplay = false;
    if(!withScale)
    {
        caps.DisplayConfiguration = false;
        caps.DpiChange = false;
        foreach (var d in caps.Displays)
        {
            d.CanChangeMode = false;
            d.CanChangeDpi = false;
            d.Scales.Clear();
        }
    }
    if(!withScale)foreach(var d in caps.Displays)d.ManagedVirtual=false;
    return caps;
}

async Task SendAsync(DeviceIdentity identity, TrustStore trust)
{
    var caps = CapabilitiesForProbe();
    var original=SelectDisplay(caps);
#if WINDOWS
    var originalTopology=withScale?DisplayTopology.Read().Where(s=>s.Active!=0).ToArray():[];
    var before=withScale?originalTopology.Single(s=>DisplayTopology.IsCurrent(s,original.Id)):default;
    var virtualBefore=withSuper?DisplayTopology.Read().Single(s=>s.Active==0&&s.ManagedVirtual!=0&&s.MutableMode!=0):default;
    if(withSuper&&(!caps.VirtualDisplay||DisplayPlanner.Plan(original,
        new DisplayRequest(ResolutionPolicy.Custom,new(2880,1800),60000,150,true),true).Action!=DisplayAction.CreateSuperScreen))
        throw new InvalidOperationException("The test requires a parked dedicated provider and a mode unsupported by the selected physical display.");
    if(withScale&&before.MutableMode==0)throw new InvalidOperationException("The selected output is not qualified for display changes.");
    void VerifyUnselectedDisplays()
    {
        if(!withScale)return;
        var now=DisplayTopology.Read().Where(s=>s.Active!=0).ToArray();
        if(now.Length!=originalTopology.Length||originalTopology.Where(s=>withSuper||!s.SameTarget(before)).Any(old=>
            !now.Any(current=>current.SameLayout(old)&&current.DpiPercent==old.DpiPercent)))
            throw new IOException("An unselected active display changed during verification.");
    }
    if(withScale&&(!DisplayGuardProtocol.Available||DisplayGuardProtocol.RecoveryPending))throw new InvalidOperationException("No independent Windows guard.");
#else
    var before=withScale?MacDisplayGuardProtocol.Prepare(MacPlatform.Displays().Single(),original.Current,false).Before:default;
#endif
    if(withScale&&(original.Scales.Count<2||!original.Scales.Any(s=>SystemScaling.IsCurrent(original,s))))
        throw new InvalidOperationException("Selected display does not advertise restorable system scale changes.");
    if(!VideoQuality.CanEncode(original,codec))throw new InvalidOperationException("Selected display requested encoder unavailable.");
    if(withAudio&&!caps.SystemAudio)throw new InvalidOperationException("System audio source endpoint unavailable.");
    if (!caps.DesktopStreaming || caps.Displays.Count == 0)
        throw new InvalidOperationException("Actual desktop capture backend or operating-system permission unavailable.");
    var pin = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var approved = false;
    var viewed = false;
    var stopped = false;
    async Task<IHostDesktopSession?> Factory(DesktopStart request, ConnectionApproval peer,
        IPAddress localIp, IPAddress remoteIp, CancellationToken token)
    {
        // Only the pinned test peer can request the selected exact display.
        // An opt-in scaling test grants the production guard one native layout lease.
        if (request.RequestSeparateCursor!=withSeparateCursor || request.RequestInput!=withControl || request.RequestClipboard || request.RequestScale!=withScale || request.Codec!=codec || request.RequestAudio!=withAudio || (withSuper?!SuperIntent().Equals(request.DisplayIntent):request.DisplayIntent is not null) ||
            request.Fps > 60 || request.Bitrate > 30_000_000 ||
            request.DisplayId != original.Id ||
            peer.PeerId != await pin.Task.WaitAsync(token))
            return null;
        Task<bool> Approve(DesktopPermissionRequest permission, CancellationToken _) =>
            Task.FromResult(permission.RequestInput==withControl && !permission.RequestClipboard && permission.RequestScale==withScale && permission.RequestAudio==withAudio && permission.Codec==codec && permission.DynamicFollow==withSuper && !permission.FollowDpi &&
                (withSuper?permission.Configuration?.Action==DisplayAction.CreateSuperScreen:permission.Configuration?.Action is null or DisplayAction.Preserve));
#if WINDOWS
        if(withScale)
        {
            VerifyUnselectedDisplays();
            var current=DisplayTopology.Find(before);
            if(current is not { } state||!state.SameLayout(before)||state.DpiPercent!=before.DpiPercent)
                throw new InvalidOperationException("The selected display changed before its lease.");
        }
        var created=await WindowsDesktopSession.StartAsync(request, peer, localIp, remoteIp, Approve, token);
        if(withSuper&&created is not null)
        {
            void Verify(DesktopOffer offer)
            {
                var now=DisplayTopology.Read();
                var v=now.Single(s=>s.SameTarget(virtualBefore));
                if(offer.InputGranted!=withControl||!offer.VirtualDisplayUsed||!offer.DynamicFollow||v.Active==0||v.Source!=offer.Display.Id||
                   v.Mode.Width!=offer.Width||v.Mode.Height!=offer.Height||
                   v.DpiPercent!=Math.Round(offer.Display.DpiX*100.0/96.0)||
                   now.Count(s=>s.Active!=0)!=originalTopology.Length+1||
                   v.X!=0||v.Y!=0||!offer.Display.Primary||
                   !originalTopology.All(old=>now.Any(x=>x.SameTarget(old)&&x.Mode.Matches(old.Mode)&&x.DpiPercent==old.DpiPercent&&
                       x.X==old.X-originalTopology.Max(t=>t.X+(int)t.Mode.Width)&&
                       x.Y==old.Y-originalTopology.First(t=>t.X+(int)t.Mode.Width==originalTopology.Max(z=>z.X+(int)z.Mode.Width)).Y)))
                    throw new IOException("Primary workspace failed to preserve physical modes/scales or make the virtual screen primary.");
                Console.WriteLine($"PASS dedicated virtual output generation {offer.Generation}: {v.Source}, {v.Mode.Width}x{v.Mode.Height}, {v.DpiPercent}%. Virtual primary active; physical modes and DPI unchanged.");
            }
            try{Verify(created.Offer);return new SuperProbeSession(created,Verify,withInput,withLatency);}
            catch{await created.DisposeAsync();throw;}
        }
        return created;
#else
        var created=await MacDesktopSession.StartAsync(request, peer, localIp, remoteIp, Approve, token);
        return withMacInput&&created is not null?new MacProbeSession(created):created;
#endif
    }
    await using var host = new HostServer(identity, trust, async (approval, token) =>
        {
            approved = approval.PeerId == await pin.Task.WaitAsync(token);
            return approved;
        }, CapabilitiesForProbe, new IPEndPoint(local, 0), a => a.Equals(remote), Factory);
    host.StateChanged += state =>
    {
        Console.WriteLine("HOST " + state.Status);
        if (state.Status is "Viewing" or "Controlling") viewed = true;
        if (state.Status == "Connected" && viewed) stopped = true;
        if (state.Status == "DisplayRecoveryRequired")
            finished.TrySetException(new IOException("Desktop cleanup failed; local display recovery required."));
        else if (state.Status == "Listening" && approved) finished.TrySetResult(viewed && stopped);
    };
    host.Start();
    Console.WriteLine($"NR_MEDIA_READY {identity.Id} {host.Endpoint.Port}");
    Console.Out.Flush();
    pin.SetResult((await ReadPeerAsync(1))[0].ToUpperInvariant());
    if (!await finished.Task.WaitAsync(ct))
        throw new IOException("Peer disconnected before a clean desktop stop.");
    if(withScale)
    {
#if WINDOWS
        var restored=DisplayTopology.Find(before);
        if(restored is not { } state||!state.SameLayout(before)||state.DpiPercent!=before.DpiPercent||DisplayGuardProtocol.RecoveryPending)
            throw new IOException("Original physical mode or DPI was not restored.");
        VerifyUnselectedDisplays();
        if(withSuper)
        {
            var v=DisplayTopology.Find(virtualBefore);
            if(v is not { } parked||parked.Active!=0||parked.ManagedVirtual==0||parked.MutableMode==0)
                throw new IOException("Virtual screen did not return to its available disconnected state.");
            Console.WriteLine("PASS virtual screen returned to parked state; physical layout unchanged.");
        }
        Console.WriteLine($"PASS actual Windows DPI restored: {state.Mode.Width}x{state.Mode.Height}, {state.DpiPercent}%. All unselected active outputs unchanged.");
#else
        var restored=MacDisplayGuardProtocol.Prepare(MacPlatform.Displays().Single(),original.Current,false).Before;
        if(!restored.Same(before)||MacDisplayGuardProtocol.RecoveryPending)
            throw new IOException("Original Quartz layout was not restored.");
        Console.WriteLine($"PASS actual macOS layout restored: {restored.Width}x{restored.Height}, logical {restored.LogicalWidth}x{restored.LogicalHeight}, mode {restored.ModeId}.");
#endif
    }
    Console.WriteLine("PASS actual desktop source, scoped authorization and clean session stop.");
    if(withControlLease)Console.WriteLine("PASS control lease recreated across every media generation; all input rejected by test wrapper.");
}

async Task ReceiveAsync(DeviceIdentity identity, TrustStore trust)
{
    Console.WriteLine($"NR_MEDIA_READY {identity.Id}");
    Console.Out.Flush();
    var peer = await ReadPeerAsync(2);
    if (!int.TryParse(peer[1], out var port) || port is < 1024 or > 65535)
        throw new InvalidDataException("Invalid ephemeral control port.");
    await using var session = await SessionClient.ConnectAsync(identity, trust, remote, port, peer[0],
        (approval, _) => Task.FromResult(approval.PeerId.Equals(peer[0], StringComparison.OrdinalIgnoreCase)), ct, a => a.Equals(remote));
    var display = SelectDisplay(session.Capabilities);
    var request = new DesktopStart { DisplayId = display.Id, Fps = withMacInput ? 61u : requestedFps, Bitrate = 20_000_000, RequestInput = true };
    // A rejected request must not allocate the video receiver or start capture.
    var rejected = await session.StartDesktopAsync(request, (_, _, _, _) =>
        throw new InvalidOperationException("Unexpected input approval."), ct);
    if (rejected.Accepted) throw new InvalidOperationException("Unauthorized input accepted.");
    request.Fps = requestedFps;
    request.RequestInput = withControl;
    request.RequestSeparateCursor=withSeparateCursor;
    request.RequestAudio = withAudio;
    request.RequestScale = withScale;
    if(withSuper)request.DisplayIntent=SuperIntent();
    request.Codec = codec;
    if(withAudio&&!session.Capabilities.SystemAudio)throw new InvalidOperationException("Peer does not support system audio.");
#if WINDOWS
    using var window = new HiddenWindow();
    NativeMedia? media = null;
#else
    var nativePointerEvents = new List<(int Kind,int X,int Y,uint Code,int Value,MediaViewport Raster)>();
    MacUi.VideoCallback videoCallback = (kind, x, y, code, value, raster) =>
    {
        if (kind == 6) timeout.Cancel();
        if (kind is 1 or 2) lock (nativePointerEvents) nativePointerEvents.Add((kind,x,y,code,value,raster==0?default:System.Runtime.InteropServices.Marshal.PtrToStructure<MediaViewport>(raster)));
    };
    nint window = MacUi.OpenVideo("NRemote LAN media verification (view only)", videoCallback);
    if (window == 0) throw new InvalidOperationException("Cannot open Metal verification window.");
    MacMedia? media = null;
#endif
    try
    {
        Task<DesktopAnswer> CreateAnswer(DesktopOffer next,IPAddress localIp,IPAddress remoteIp,CancellationToken _)
        {
            media?.Dispose();media=null;
#if WINDOWS
            media = NativeMedia.OpenView(window.Handle, localIp, remoteIp, next);
#else
            media = MacMedia.View(window, localIp, remoteIp, new MacMediaInfo
                { Width=next.Width,Height=next.Height,Fps=next.Fps,Bitrate=next.Bitrate,Audio=next.AudioGranted?1u:0u,Codec=(uint)next.Codec });
            var initialFrame=new PixelSize((int)next.Width,(int)next.Height);
            var initialSize=MacUi.VideoSize(window);
            media.SetViewport(MediaViewport.Create(new ViewportTransform(initialFrame,initialFrame,initialSize,next.Display.X,next.Display.Y,ViewScaleMode.Fit),initialFrame,initialSize));
#endif
            if(next.AudioGranted)media.SetMuted(true); // Never emit sound during automated LAN verification.
            media.SetRemoteDescription(next.Sdp);
            return Task.FromResult(new DesktopAnswer { Sdp = media.LocalDescription() });
        }
        var offer=await session.StartDesktopAsync(request,CreateAnswer,ct);
        if (!offer.Accepted || offer.InputGranted!=withControl || offer.AudioGranted!=withAudio || offer.ScaleGranted!=withScale || offer.Codec!=codec || offer.VirtualDisplayUsed!=withSuper || media is null)
            throw new InvalidOperationException("Desktop negotiation failed: " + offer.Reason);
        if(withSeparateCursor&&!offer.SeparateCursor)throw new IOException("Host fell back to capture with the cursor embedded.");
        if(withSeparateCursor)
            Console.WriteLine("PASS negotiated cursor-excluding capture.");
        if(withSuper)
        {
            if(!offer.Display.ManagedVirtual||!offer.DynamicFollow||offer.Display.Id==display.Id||offer.Width!=2880||offer.Height!=1800||
                Math.Abs((long)offer.Display.Current.RefreshMillihz-60000)>1000||SystemScaling.Current(offer.Display)!="150%")
                throw new IOException("The offer does not describe the actual dedicated super screen.");
            Console.WriteLine($"PASS negotiated dedicated super screen {offer.Display.Id}: {offer.Width}x{offer.Height}, {SystemScaling.Current(offer.Display)}");
        }
        Console.WriteLine($"NEGOTIATED {VideoQuality.Label(offer.Codec)} {offer.Width}x{offer.Height} {offer.Fps} fps {offer.Bitrate/1_000_000} Mbps {session.Encryption}");
        var startup = Stopwatch.StartNew();
        var lastPing = Stopwatch.StartNew();
        while (true)
        {
            var s = media.Stats();
            if (s.Failed) throw new IOException($"Media failed, error={s.Error:X8}, received={s.Frames}, presented={s.Processed}.");
            if (s.Open && s.Processed >= 8) break;
            if (startup.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException($"First frames: state={s.State}, received={s.Frames}, presented={s.Processed}.");
            if (lastPing.ElapsedMilliseconds >= 1000) { await session.PingAsync(ct); lastPing.Restart(); }
            await Task.Delay(100, ct);
        }
        var before = media.Stats();
        Console.WriteLine($"FIRST_PRESENT {startup.ElapsedMilliseconds} ms, received={before.Frames}, presented={before.Processed}");
        if(withScale&&!withLatency)
        {
            var current=offer.Display.Scales.Single(s=>SystemScaling.IsCurrent(offer.Display,s));
            // Select the nearest real alternative. On Quartz prefer retaining
            // Retina density and changing the logical desktop modestly.
            var target=offer.Display.Scales
                .Where(s=>(!withSuper||!withInput||s.DpiPercent==200) && !SystemScaling.IsCurrent(offer.Display,s) &&
                    (s.LogicalWidth!=current.LogicalWidth||s.LogicalHeight!=current.LogicalHeight))
                .OrderBy(s=>offer.Display.ScaleUsesModes&&s.DpiPercent!=current.DpiPercent?1:0)
                .ThenBy(s=>Math.Abs((long)s.LogicalWidth-current.LogicalWidth)+Math.Abs((long)s.LogicalHeight-current.LogicalHeight))
                .First();
            Console.WriteLine($"SCALE {SystemScaling.Label(offer.Display,current)} -> {SystemScaling.Label(offer.Display,target)}");
            var old=offer;
            var change=Stopwatch.StartNew();
            offer=await session.ResizeDesktopAsync(target.Mode,target.DpiPercent,CreateAnswer,ct,systemScale:true);
            if(!offer.Accepted||offer.Generation!=old.Generation+1||!offer.ScaleGranted||offer.InputGranted!=withControl||
                !SystemScaling.IsCurrent(offer.Display,target)||media is null)
                throw new IOException("Actual system scale negotiation failed: "+offer.Reason);
            if(!old.Display.ScaleUsesModes&&(offer.Width!=old.Width||offer.Height!=old.Height))
                throw new IOException("Windows DPI changed the physical pixel mode.");
            lastPing.Restart();
            while(true)
            {
                var stats=media.Stats();
                if(stats.Failed)throw new IOException($"Scaled media failed: {stats.Error:X8}");
                if(stats.Open&&stats.Processed>=8)break;
                if(change.Elapsed>TimeSpan.FromSeconds(25))throw new TimeoutException("Scaled media did not render.");
                if(lastPing.ElapsedMilliseconds>=1000){await session.PingAsync(ct);lastPing.Restart();}
                await Task.Delay(100,ct);
            }
            Console.WriteLine($"PASS system scale generation {old.Generation}->{offer.Generation}, logical {target.LogicalWidth}x{target.LogicalHeight}, backing {offer.Width}x{offer.Height}, new frames {media.Stats().Processed}, first presentation {change.ElapsedMilliseconds} ms.");
            before=media.Stats();
        }
        for(int round=0;withSuper&&round<resizeRounds;round++)
        {
            // Preserve the manually selected DPI while changing the negotiated
            // physical mode of the same virtual lease, not the primary.
            var mode=offer.Display.Modes.FirstOrDefault(m=>m.Width==(round%2==0?2560:2880)&&m.Height==(round%2==0?1600:1800)&&
                Math.Abs((long)m.RefreshMillihz-60000)<=1000)
                ??throw new InvalidOperationException("Prepared alternate virtual mode is unavailable.");
            var previous=offer;
            var dpi=(uint)Math.Round(offer.Display.DpiX*100.0/96.0);
            await Task.Delay(2200,ct); // Production display-change rate limit.
            var change=Stopwatch.StartNew();
            offer=await session.ResizeDesktopAsync(mode,dpi,CreateAnswer,ct);
            if(!offer.Accepted||offer.Generation!=previous.Generation+1||!offer.VirtualDisplayUsed||
                !offer.DynamicFollow||offer.Display.Id!=previous.Display.Id||
                !offer.Display.Current.Equals(mode)||Math.Round(offer.Display.DpiX*100.0/96.0)!=dpi||
                offer.InputGranted!=withControl||media is null)
                throw new IOException("Dynamic super-screen resolution follow failed: "+offer.Reason);
            lastPing.Restart();
            while(true)
            {
                var stats=media.Stats();
                if(stats.Failed)throw new IOException($"Resized media failed: {stats.Error:X8}");
                if(stats.Open&&stats.Processed>=8)break;
                if(change.Elapsed>TimeSpan.FromSeconds(25))throw new TimeoutException("Resized media did not render.");
                if(lastPing.ElapsedMilliseconds>=1000){await session.PingAsync(ct);lastPing.Restart();}
                await Task.Delay(100,ct);
            }
            Console.WriteLine($"PASS actual super-screen resolution follow {previous.Width}x{previous.Height} -> {offer.Width}x{offer.Height}, DPI {dpi}% retained, generation {offer.Generation}, presentation {change.ElapsedMilliseconds} ms.");
            before=media.Stats();
        }
        var measurement = Stopwatch.StartNew();
        var pings = new List<double>();
        var frame = new PixelSize((int)offer.Width, (int)offer.Height);
#if WINDOWS
        var viewport = new PixelSize(800,500);
#else
        var viewport = MacUi.VideoSize(window);
#endif
        if (!viewport.Valid) throw new InvalidOperationException("Invalid physical-pixel viewport.");
        // Exercise the production viewport with actual video, never send input.
        foreach (var mode in withScale ? new[] { ViewScaleMode.Fit } : new[] { ViewScaleMode.Fit, ViewScaleMode.ActualPixels, ViewScaleMode.Fill, ViewScaleMode.Custom })
        {
            var transform = new ViewportTransform(frame, frame, viewport, offer.Display.X, offer.Display.Y,
                mode, mode == ViewScaleMode.Custom ? 1.5 : 1, new PixelPoint(50, -30));
            media.SetViewport(MediaViewport.Create(transform, frame, viewport));
            var start = media.Stats().Processed;
            pings.Add((await session.PingAsync(ct)).TotalMilliseconds);
            await Task.Delay(1500, ct);
            var stats = media.Stats();
            if (stats.Failed || !stats.Open || stats.Processed <= start)
                throw new IOException("No newly rendered video in " + mode);
            Console.WriteLine($"PASS viewport {mode}: {stats.Processed-start} frames");
        }
        if(holdSeconds>0)
        {
            var hold=Stopwatch.StartNew();
            var lastProgress=media.Stats().Processed;
            var progressTime=Stopwatch.StartNew();
            while(hold.Elapsed.TotalSeconds<holdSeconds)
            {
                await Task.Delay(1000,ct);
                pings.Add((await session.PingAsync(ct)).TotalMilliseconds);
                var stats=media.Stats();
                if(stats.Failed||!stats.Open)throw new IOException($"Sustained media failed: {stats.Error:X8}");
                if(stats.Processed!=lastProgress){lastProgress=stats.Processed;progressTime.Restart();}
                if(progressTime.Elapsed>TimeSpan.FromSeconds(3))throw new IOException("Sustained video stopped presenting frames.");
                if((int)hold.Elapsed.TotalSeconds%10==0)
                    Console.WriteLine($"SUSTAINED {hold.Elapsed.TotalSeconds:0}s, presented={stats.Processed}, drops={stats.Dropped}");
            }
            Console.WriteLine($"PASS sustained stream {hold.Elapsed.TotalSeconds:0.0}s after {offer.Generation} media generations.");
        }
        var after = media.Stats();
        if(withAudio)
        {
            var audio=media.AudioStats();
            if(audio.State!=2||audio.Muted!=1||audio.Packets<150||audio.Error!=0)
                throw new IOException($"Audio not ready: state={audio.State}, error={audio.Error}, packets={audio.Packets}, muted={audio.Muted}.");
            Console.WriteLine($"PASS muted LAN Opus stereo: {audio.Packets} packets, {audio.Concealed} PLC frames, {audio.Dropped} drops.");
        }
        else if(media.AudioStats().State!=0)throw new InvalidOperationException("Audio active without permission.");
        var seconds = measurement.Elapsed.TotalSeconds;
        Console.WriteLine($"PASS LAN desktop video {offer.Width}x{offer.Height}: " +
            $"{(after.Processed-before.Processed)/seconds:0.0} presented fps, " +
            $"{(after.Bytes-before.Bytes)*8/seconds/1_000_000:0.00} media Mbps, " +
            $"received={after.Frames-before.Frames}, rendered={after.Processed-before.Processed}, " +
            $"queue drops={after.Dropped-before.Dropped}, control RTT avg={pings.Average():0.0} ms.");
        var timing=media.Timing();
        Console.WriteLine("RECEIVER TIMING "+timing.ReceiverSummary);
        Console.WriteLine("RENDERER TIMING "+timing.RendererSummary);
        if(timing.ReceiveQueue.Count==0||timing.Decode.Count==0||timing.Present.Count==0)
            throw new IOException("Native media timing did not record active receive/decode/presentation.");
#if !WINDOWS
        if(timing.ArrivalToPresent.Count==0||timing.DisplayQueue.Count==0)
            throw new IOException("Mac real presentation timing unavailable.");
#endif
#if !WINDOWS
        if(withVsyncComparison)
        {
            async Task Compare(string label,int sync)
            {
                if(MacViewerProbe.Vsync(window,sync)!=0)throw new IOException("Cannot set test viewer sync.");
                await Task.Delay(500,ct); // Exclude queued presentation callbacks from prior mode.
                var a=media.Timing();
                var stats=media.Stats();
                var timer=Stopwatch.StartNew();
                for(int i=0;i<4;i++)
                {
                    await session.PingAsync(ct);
                    await Task.Delay(1000,ct);
                }
                var b=media.Timing();
                var end=media.Stats();
                static double Mean(TimingSample a,TimingSample b)=>b.Count>a.Count?(b.TotalUs-a.TotalUs)/(double)(b.Count-a.Count)/1000:double.NaN;
                Console.WriteLine($"PRESENTATION {label}: fps={(end.Processed-stats.Processed)/timer.Elapsed.TotalSeconds:0.0}, received={end.Frames-stats.Frames}, drops={end.Dropped-stats.Dropped}, superseded={b.Superseded-a.Superseded}, arrival-to-display={Mean(a.ArrivalToPresent,b.ArrivalToPresent):0.00}ms, drawable-wait={Mean(a.DrawableWait,b.DrawableWait):0.00}ms, render-work={Mean(a.RenderWork,b.RenderWork):0.00}ms, present={Mean(a.Present,b.Present):0.00}ms, callback-delay={Mean(a.CallbackDelay,b.CallbackDelay):0.00}ms");
                if(end.Failed||end.Processed<=stats.Processed||b.ArrivalToPresent.Count<=a.ArrivalToPresent.Count)throw new IOException("Presentation timing comparison did not produce valid frames.");
            }
            try{await Compare("vsync",1);await Compare("immediate",0);}
            finally{MacViewerProbe.Vsync(window,1);}
        }
#endif
        bool cursorMismatch=false;
#if !WINDOWS
        if(withLatency)
        {
            // Use only the dedicated virtual monitor and the exact marker
            // window. The first fixed click establishes its exclusive focus.
            var size=MacUi.VideoSize(window);
            var transform=new ViewportTransform(frame,frame,size,offer.Display.X,offer.Display.Y,ViewScaleMode.Fit);
            var raster=MediaViewport.Create(transform,frame,size);
            media.SetViewport(raster);
            var ready=Stopwatch.StartNew();
            while(MacViewerProbe.Presented(window,raster)!=1)
            {
                if(ready.Elapsed>TimeSpan.FromSeconds(4))throw new IOException("Marker raster not presented.");
                await Task.Delay(20,ct);
            }
            await session.SendInputAsync(InputProbeScript.Batch(0,offer.Display),ct);
            var marker=transform.FrameToViewport(new PixelPoint(320,210));
            var opened=MacViewerProbe.LatencyOpen(window,(int)Math.Round(marker.X),(int)Math.Round(marker.Y),out var observer);
            if(opened!=0)throw new IOException($"Marker observer setup: {opened}.");
            try
            {
                var samples=new List<double>(LatencyInputScript.Samples);
                // Vary the trigger phase with respect to the capture/display
                // clocks. Observe all changes, including slow samples.
                for(int i=0;i<LatencyInputScript.Samples;++i)
                {
                    await Task.Delay(39+(i*17)%47,ct);
                    var arm=MacViewerProbe.LatencyArm(observer,i%2);
                    if(arm!=0)throw new IOException($"Marker observer arm: {arm} at {i}.");
                    await session.QueueInputAsync(LatencyInputScript.Tap(),ct);
                    var status=MacViewerProbe.LatencyWait(observer,out var elapsed);
                    if(status!=0)throw new IOException($"Marker observation timed out: {status} at {i}.");
                    samples.Add(elapsed);
                }
                var sorted=samples.Order().ToArray();
                double P(double p)=>sorted[Math.Clamp((int)Math.Ceiling(p*sorted.Length)-1,0,sorted.Length-1)];
                Console.WriteLine($"INPUT TO OBSERVED DISPLAY n={samples.Count}, min={sorted[0]:0.00}ms, median={P(.5):0.00}ms, mean={samples.Average():0.00}ms, p95={P(.95):0.00}ms, max={sorted[^1]:0.00}ms. Includes local ScreenCaptureKit observation delay; not physical photons.");
                Console.WriteLine("MARKER SAMPLES "+string.Join(", ",samples.Select(x=>x.ToString("0.00",System.Globalization.CultureInfo.InvariantCulture))));
            }
            finally{MacViewerProbe.LatencyClose(observer);}
        }
        else
#endif
        if(withInput)
        {
            // No arbitrary input. The source permits the same fixed script,
            // only while its dedicated probe window is the actual target.
            int first=0;
#if !WINDOWS
            if(withSuper)
            {
                if(MacViewerProbe.Layout(window)!=0)throw new IOException("Immersive layout did not fill the content or restore correctly.");
                Console.WriteLine("PASS Mac fullscreen layout: explicit hide-menu/Dock policy, compact capsule, overlay hit routing and unchanged video dimensions; normal layout restored.");
                async Task<PixelSize> Fullscreen(bool full)
                {
                    if(MacViewerProbe.Fullscreen(window,full?1:0)<0)throw new IOException("Cannot change test viewer fullscreen.");
                    var deadline=Stopwatch.StartNew();
                    while(MacViewerProbe.Fullscreen(window,-1)!=(full?1:0))
                    {
                        if(deadline.Elapsed>TimeSpan.FromSeconds(8))throw new IOException("Fullscreen transition timed out.");
                        await Task.Delay(50,ct);
                    }
                    return MacUi.VideoSize(window);
                }
                async Task NativeClick(int step,PixelSize size,ViewScaleMode mode)
                {
                    var transform=new ViewportTransform(frame,frame,size,offer.Display.X,offer.Display.Y,
                        mode,1,new PixelPoint(frame.Width,frame.Height));
                    var raster=MediaViewport.Create(transform,frame,size);
                    media.SetViewport(raster);
                    var deadline=Stopwatch.StartNew();
                    while(MacViewerProbe.Presented(window,raster)!=1)
                    {
                        if(deadline.Elapsed>TimeSpan.FromSeconds(4))throw new IOException("Requested raster did not reach presentation.");
                        await Task.Delay(20,ct);
                    }
                    var expected=InputProbeScript.Batch(step,offer.Display);
                    var move=expected.Events[0];
                    var target=transform.FrameToViewport(new PixelPoint(move.X-offer.Display.X,move.Y-offer.Display.Y));
                    int px=(int)Math.Round(target.X),py=(int)Math.Round(target.Y);
                    MacUi.VideoInput(window,1);
                    lock(nativePointerEvents)nativePointerEvents.Clear();
                    if(MacViewerProbe.Click(window,px,py)!=0)throw new IOException("Native Mac viewer did not accept fixed pointer probe.");
                    var batch=new InputBatch();
                    lock(nativePointerEvents)
                        foreach(var e in nativePointerEvents)
                            e.Raster.AppendPointer(batch,e.X,e.Y,new((int)e.Raster.Width,(int)e.Raster.Height),offer.Display,
                                e.Kind==2?new InputEvent{Kind=InputKind.InputButton,Code=e.Code,Down=e.Value!=0}:null);
                    if(!batch.Events.SequenceEqual(expected.Events))
                        throw new IOException($"Presented raster did not map to target {step}: expected {move.X},{move.Y}, got {string.Join(" / ",batch.Events.Select(e=>$"{e.Kind}:{e.X},{e.Y}"))}.");
                    Console.WriteLine($"PASS actual native pointer mapping {step}: {size.Width}x{size.Height}, expected physical {move.X},{move.Y}.");
                    var sentAt=Stopwatch.GetTimestamp();
                    await session.SendInputAsync(batch,ct);
                    var acknowledgement=Stopwatch.GetElapsedTime(sentAt);
                    if(withSeparateCursor)
                    {
                        var cursorDeadline=Stopwatch.StartNew();
                        CursorState? shape=null;
                        while(cursorDeadline.Elapsed<TimeSpan.FromSeconds(2))
                        {
                            var sample=await session.ReadCursorAsync(0,ct);
                            if(sample is {Visible:true,OnDisplay:true,Shape:>0}&&sample.X==move.X-offer.Display.X&&sample.Y==move.Y-offer.Display.Y)
                            {shape=sample;break;}
                            await Task.Delay(20,ct);
                        }
                        if(shape is null||shape.Rgba.Length==0||!shape.Rgba.Any(b=>b!=0))
                            throw new IOException("Separate cursor shape or physical hotspot unavailable.");
                        // ScreenCaptureKit samples this test window only, with
                        // its own local cursor excluded. The video must be
                        // white where the remote crosshair would be encoded.
                        await Task.Delay(200,ct);
                        int clean=MacViewerProbe.Cursorless(window,px,py);
                        if(clean!=0)throw new IOException($"Cursor-excluding frame verification failed: {clean}.");
                        MacUi.VideoCursor(window,shape,true);
                        var cached=await session.ReadCursorAsync(shape.Shape,ct);
                        if(cached is null||cached.Shape!=shape.Shape||cached.Rgba.Length!=0)
                            throw new IOException("Unchanged cursor shape was retransmitted.");
                        Console.WriteLine($"PASS cursor-free video; native shape {shape.Width}x{shape.Height}, hotspot {shape.HotspotX},{shape.HotspotY}, position {shape.X},{shape.Y}, unchanged shape omitted.");
                        MacUi.VideoCursor(window,null,false);
                    }
                    Console.WriteLine($"Input acknowledgement (includes isolated host event check): {acknowledgement.TotalMilliseconds:0.0} ms.");
                    // Visual cursor capture is a separate opt-in assertion:
                    // it requires screen recording and a visible remote shape.
                    if(withCursorSample)
                    {
                        await Task.Delay(250,ct);
                        int error=MacViewerProbe.Cursor(window,px,py,out int dx,out int dy);
                        if(error!=0||Math.Abs(dx)>3||Math.Abs(dy)>3)
                        {
                            cursorMismatch=true;
                            Console.WriteLine($"Rendered cursor verification failed: sample={error}, offset={dx},{dy}.");
                        }
                        else Console.WriteLine($"PASS actual presented pointer target {step}: raster {size.Width}x{size.Height}, visual cursor offset ({dx},{dy}) pixels.");
                    }
                    MacUi.VideoInput(window,0);
                }
                viewport=await Fullscreen(true);

                await NativeClick(0,viewport,ViewScaleMode.Fit);
                viewport=await Fullscreen(false);
                await NativeClick(1,viewport,ViewScaleMode.ActualPixels);
                Console.WriteLine("PASS actual fullscreen and windowed input coordinates.");
                first=2;
            }
#endif
            for(int i=first;i<InputProbeScript.Count;i++)
                await session.SendInputAsync(InputProbeScript.Batch(i,offer.Display),ct);
            Console.WriteLine("PASS fixed remote input script acknowledged on the final media generation.");
        }
        if(withSeparateCursor&&!withInput)
        {
            if(!offer.SeparateCursor)throw new IOException("Cursor-excluding capture lost after resize.");
            var cursor=await session.ReadCursorAsync(0,ct)??throw new IOException("Separate cursor unavailable.");
            var cached=await session.ReadCursorAsync(cursor.Shape,ct)??throw new IOException("Cursor state unavailable.");
            Console.WriteLine($"PASS independent cursor query: visible={cursor.Visible}, on shared display={cursor.OnDisplay}, shape={cursor.Width}x{cursor.Height}; no input injected.");
        }
        await session.StopDesktopAsync(ct);
        await session.PingAsync(ct);
        Console.WriteLine("PASS denied input, desktop stop and retained control connection.");
        if(cursorMismatch)throw new IOException("Visual cursor alignment has not passed.");
    }
    finally
    {
        media?.Dispose();
#if !WINDOWS
        MacUi.CloseVideo(window);
        GC.KeepAlive(videoCallback);
#endif
    }
}

internal static class LatencyInputScript
{
    public const int Samples=24;
    public static InputBatch Tap()
    {
        var batch=new InputBatch();
        batch.Events.Add(new InputEvent{Kind=InputKind.InputKey,Code=0x64,Down=true});
        batch.Events.Add(new InputEvent{Kind=InputKind.InputKey,Code=0x64});
        return batch;
    }
}

internal static class InputProbeScript
{
    public const int Count=6;
    public static InputBatch Batch(int step,Display d)
    {
        var batch=new InputBatch();
        switch(step)
        {
            case 0:
                batch.Events.Add(new InputEvent{Kind=InputKind.InputMove,X=d.X+(d.ScaleUsesModes?400:200),Y=d.Y+(d.ScaleUsesModes?400:150)});
                if(!d.ScaleUsesModes)
                {
                    batch.Events.Add(new InputEvent{Kind=InputKind.InputButton,Code=1,Down=true});
                    batch.Events.Add(new InputEvent{Kind=InputKind.InputMove,X=d.X+200,Y=d.Y+150});
                    batch.Events.Add(new InputEvent{Kind=InputKind.InputButton,Code=1});
                }
                break;
            case 1:
                if(!d.ScaleUsesModes)batch.Events.Add(new InputEvent{Kind=InputKind.InputMove,X=d.X+360,Y=d.Y+270});
                batch.Events.Add(new InputEvent{Kind=InputKind.InputButton,Code=1,Down=true});
                if(!d.ScaleUsesModes)batch.Events.Add(new InputEvent{Kind=InputKind.InputMove,X=d.X+360,Y=d.Y+270});
                batch.Events.Add(new InputEvent{Kind=InputKind.InputButton,Code=1});
                break;
            case 2:batch.Events.Add(new InputEvent{Kind=InputKind.InputWheel,Wheel=120});break;
            case 3:case 5:batch.Events.Add(new InputEvent{Kind=InputKind.InputKey,Code=0x64,Down=true});break;
            case 4:batch.Events.Add(new InputEvent{Kind=InputKind.InputReleaseAll});break;
            default:throw new ArgumentOutOfRangeException(nameof(step));
        }
        return batch;
    }
}

#if WINDOWS
internal static class WindowsProbeDpi
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(nint context);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetThreadDpiAwarenessContext();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AreDpiAwarenessContextsEqual(nint first,nint second);
    internal static bool Initialize()
    {
        nint perMonitorV2=-4;
        SetProcessDpiAwarenessContext(perMonitorV2);
        return AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(),perMonitorV2);
    }
}
#endif

#if !WINDOWS
internal static class MacViewerProbe
{
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_latency_open")]
    internal static extern int LatencyOpen(nint view,int x,int y,out nint observer);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_latency_arm")]
    internal static extern int LatencyArm(nint observer,int expected);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_latency_wait")]
    internal static extern int LatencyWait(nint observer,out double elapsed);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_latency_close")]
    internal static extern void LatencyClose(nint observer);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_viewer_layout")]
    internal static extern int Layout(nint view);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_viewer_presented")]
    internal static extern int Presented(nint view,in MediaViewport raster);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_viewer_fullscreen")]
    internal static extern int Fullscreen(nint view,int action);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_viewer_vsync")]
    internal static extern int Vsync(nint view,int sync);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_viewer_cursor")]
    private static extern int Cursor(nint view,int x,int y,out int dx,out int dy,int clean);
    internal static int Cursor(nint view,int x,int y,out int dx,out int dy)=>Cursor(view,x,y,out dx,out dy,0);
    internal static int Cursorless(nint view,int x,int y)=>Cursor(view,x,y,out _,out _,1);
    [System.Runtime.InteropServices.DllImport("libNRemote.Mac.InputProbe.dylib",EntryPoint="nr_probe_viewer_click")]
    internal static extern int Click(nint view,int x,int y);
}
#endif
