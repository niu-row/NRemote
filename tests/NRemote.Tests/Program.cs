using System.Net;
using System.Security.Authentication;
using System.Buffers.Binary;
using NRemote.Core;
using NRemote.Protocol;
using NRemote.Windows;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task ExpectAsync<T>(Func<Task> test) where T : Exception
{
    try { await test(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static Display MakeDisplay()
{
    var d = new Display
    {
        Id = "test-display", Name = "Test Display", X = -1920, Y = 100, Primary = true, CanChangeMode = true,
        DpiX = 144, DpiY = 144,
        Current = new DisplayMode { Width = 1920, Height = 1080, RefreshMillihz = 60000 }
    };
    d.Modes.Add(d.Current.Clone());
    d.Modes.Add(new DisplayMode { Width = 2560, Height = 1440, RefreshMillihz = 120000 });
    return d;
}

if(args is ["--workspace"]){WorkspaceVerification.Run();return;}
if(args is ["--workspace-live"]){WorkspaceVerification.RunLive();return;}
WorkspaceVerification.Run();
var display = MakeDisplay();
var target = new DisplayRequest(ResolutionPolicy.FollowControllerDisplay, new(3840, 2160), 144000, 150, true);
Check(DisplayPlanner.Plan(display, target, true).Action == DisplayAction.CreateSuperScreen, "Super screen selection failed.");
Check(DisplayPlanner.Plan(display, target, false).Action == DisplayAction.Unsupported, "Unavailable virtual display must fail closed.");
Check(DisplayPlanner.Plan(display, target with { Size = new(2560,1440), RefreshMilliHz = 120000, AllowSuperScreen = false }, false).Action ==
      DisplayAction.ChangePhysicalMode, "Physical display mode selection failed.");
Check(DisplayPlanner.Plan(display, target with { Policy = ResolutionPolicy.FollowRemote }, false).Action ==
      DisplayAction.Preserve, "Remote mode preservation failed.");
var fit = new ViewportTransform(new(1920, 1080), new(3840, 2160), new(1000,1000), -3840, 100, ViewScaleMode.Fit);
Check(!fit.TryMapToDesktop(new(500, 10), out _), "Letterbox must reject input.");
Check(fit.TryMapToDesktop(new(500,500), out var center) && center == (-1920,1180),
      "Frame downscale / desktop origin mapping failed.");
var actual = new ViewportTransform(new(3840,2160), new(3840,2160), new(1920,1080), 0,0,
    ViewScaleMode.ActualPixels, 1, new(10000,-10000));
Check(actual.Content.X == 0 && actual.Content.Y == -1080, "Pan bounds failed.");
Check(actual.TryMapToDesktop(new(0,0), out var corner) && corner == (0,1080), "1:1 coordinate mapping failed.");
Console.WriteLine("PASS display mode planning and physical-pixel viewport mapping");

using (var stream = new MemoryStream())
{
    await FrameCodec.WriteAsync(stream, new Envelope { Ping = new Heartbeat { Nonce = 42 } }, default);
    stream.Position = 0;
    var received = await FrameCodec.ReadAsync(stream, default);
    Check(received.Ping.Nonce == 42, "Protobuf roundtrip failed.");
    var length = new byte[4];
    BinaryPrimitives.WriteInt32BigEndian(length, FrameCodec.MaxLength + 1);
    using var invalid = new MemoryStream(length);
    await ExpectAsync<InvalidDataException>(async () => { await FrameCodec.ReadAsync(invalid, default); });
}
Console.WriteLine("PASS framed protocol and oversize rejection");

var root = Path.Combine(Path.GetTempPath(), "NRemote.Verify." + Guid.NewGuid().ToString("N"));
try
{
    var a = Path.Combine(root, "controller");
    var b = Path.Combine(root, "host");
    string controllerId;
    using (var original = DeviceIdentity.LoadOrCreate(new WindowsIdentityStore(a), "Controller")) controllerId = original.Id;
    using var controller = DeviceIdentity.LoadOrCreate(new WindowsIdentityStore(a), "Controller");
    using var host = DeviceIdentity.LoadOrCreate(new WindowsIdentityStore(b), "Host");
    Check(controller.Id == controllerId && controller.Id != host.Id, "DPAPI identity persistence failed.");
    var trustA = new TrustStore(a);
    var trustB = new TrustStore(b);
    string? controllerCode = null, hostCode = null;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var ct = deadline.Token;
    var caps = new Capabilities { HostOs = "test", DesktopStreaming = false, VirtualDisplay = false };
    caps.Displays.Add(display);
    await using (var listener = new HostServer(host, trustB,
        (req, _) => { hostCode = req.VerificationCode; return Task.FromResult(true); },
        () => caps.Clone(), new IPEndPoint(IPAddress.Loopback, 0), IPAddress.IsLoopback))
    {
        listener.Start();
        await using (var session = await SessionClient.ConnectAsync(controller, trustA, IPAddress.Loopback,
            listener.Endpoint.Port, host.Id,
            (req, _) => { controllerCode = req.VerificationCode; return Task.FromResult(true); },
            ct, IPAddress.IsLoopback))
        {
            Check(controllerCode == hostCode && controllerCode?.Length == 14, "Pairing code mismatch.");
            Check(session.PeerId == host.Id && session.Capabilities.Displays[0].Current.Width == 1920, "Capabilities failed.");
            var rtt = await session.PingAsync(ct);
            Check(rtt >= TimeSpan.Zero, "Invalid heartbeat result.");
            Check(trustA.Contains(host.Id) && trustB.Contains(controller.Id), "Pairing was not saved.");
            Console.WriteLine($"PASS mutual TLS / pairing / display exchange / heartbeat ({session.Encryption}, {rtt.TotalMilliseconds:0.0} ms)");
        }
    }
    Check(new TrustStore(a).Contains(host.Id), "Trusted peer not persisted.");
    trustA.Revoke(host.Id);
    Check(!new TrustStore(a).Contains(host.Id), "Trust revocation not persisted.");
    await using (var listener = new HostServer(host, trustB, (_, _) => Task.FromResult(false),
        () => throw new InvalidOperationException("Unapproved session exposed capabilities."),
        new IPEndPoint(IPAddress.Loopback, 0), IPAddress.IsLoopback))
    {
        listener.Start();
        await ExpectAsync<AuthenticationException>(() => SessionClient.ConnectAsync(controller, trustA, IPAddress.Loopback,
            listener.Endpoint.Port, host.Id, (_, _) => Task.FromResult(true), ct, IPAddress.IsLoopback));
    }
    await using (var listener = new HostServer(host, trustB, (_, _) => Task.FromResult(true),
        () => throw new InvalidOperationException("Certificate pin rejection failed."),
        new IPEndPoint(IPAddress.Loopback, 0), IPAddress.IsLoopback))
    {
        listener.Start();
        await ExpectAsync<AuthenticationException>(() => SessionClient.ConnectAsync(controller, trustA, IPAddress.Loopback,
            listener.Endpoint.Port, new string('A',64), (_, _) => Task.FromResult(true), ct, IPAddress.IsLoopback));
    }
    Console.WriteLine("PASS trust persistence, revocation, rejection and certificate pin");
}
finally
{
    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
}

var displays = WindowsDisplayCatalog.Read();
Check(displays.Length > 0, "No active display enumerated.");
foreach (var d in displays)
{
    Check(d.Current.Width > 0 && d.Current.Height > 0 && d.DpiX > 0, "Invalid native display data.");
    Console.WriteLine($"PASS native display: {d.Current.Width}x{d.Current.Height}, {d.Current.RefreshMillihz/1000.0:0.##} Hz, {d.DpiX/96.0:P0}, {d.Modes.Count} modes");
}
var codecs = WindowsCodecInventory.Read();
Console.WriteLine($"PASS native MFT inventory: H264 HW encode {codecs.H264HardwareEncoders}, HW decode {codecs.H264HardwareDecoders}; HEVC HW encode {codecs.HevcHardwareEncoders}, HW decode {codecs.HevcHardwareDecoders}");
if (args.Contains("--capture-probe"))
{
    var primary = displays.FirstOrDefault(d => d.Primary) ?? displays[0];
    try
    {
        using var capture = new DesktopCapture(primary.Id);
        var acquired = capture.TryAcquire(500, out var frame);
        if (acquired)
            Console.WriteLine($"PASS GPU acquisition: {frame.Width}x{frame.Height}, rotation {frame.Rotation}; no pixels copied to CPU or saved");
        else
            Console.WriteLine("Capture probe: no new frame in 500 ms.");
    }
    catch (System.Runtime.InteropServices.COMException ex)
    {
        Console.WriteLine($"Capture probe unavailable on the current output: 0x{ex.HResult:X8} (WGC fallback still required).");
    }
}

if (args.Contains("--encode-probe"))
{
    var modes = new (uint Width, uint Height, uint Fps, uint Bitrate)[] { (1920,1080,60,20000000), (3840,2160,60,50000000) };
    foreach (var mode in modes)
    {
        // Use an MTA worker; the native probe never saves desktop pixels or test frames.
        var result = await Task.Run(() => HardwareEncoder.Probe(mode.Width, mode.Height, mode.Fps, mode.Bitrate));
        Console.WriteLine($"H264 {mode.Width}x{mode.Height}@{mode.Fps}: stage={result.Stage}, hr=0x{result.Error:X8}, adapter={result.Adapter}, encoder={result.Encoder}, frames={result.FramesIn}/{result.FramesOut}, IDR={result.Keyframes}, bytes={result.Bytes}");
        if (mode.Width == 1920) Check(result.Error >= 0 && result.FramesOut >= 3 && result.Keyframes > 0,
            "1080p hardware encode validation failed.");
    }
}
if (args.Contains("--color-probe"))
{
    foreach(var codec in new[]{VideoCodec.Hevc444,VideoCodec.HevcHdr10})
    foreach(var size in new[]{(W:1920u,H:1080u),(W:3840u,H:2160u)})
    {
        var result=await Task.Run(()=>HardwareEncoder.LoopbackProbe(size.W,size.H,60,100_000_000,codec));
        Console.WriteLine($"{VideoQuality.Label(codec)} GPU loopback {size.W}x{size.H}: stage={result.Stage}, hr=0x{result.Error:X8}, GPU={result.Adapter}, encoded={result.FramesOut}, rendered={result.RenderedFrames}");
        Check(result.Error>=0&&result.RenderedFrames>=3&&result.Keyframes>0,"Advanced video GPU loopback failed.");
    }
}
if (args.Contains("--hevc-probe"))
{
    foreach(var size in new[]{(W:1920u,H:1080u),(W:3840u,H:2160u)})
    {
        var result=await Task.Run(()=>HardwareEncoder.LoopbackProbe(size.W,size.H,60,30_000_000,VideoCodec.HevcMain));
        Console.WriteLine($"HEVC GPU loopback {size.W}x{size.H}: stage={result.Stage}, hr=0x{result.Error:X8}, GPU={result.Adapter}, encoder={result.Encoder}, decoder={result.Decoder}, encoded={result.FramesOut}, rendered={result.RenderedFrames}");
        Check(result.Error>=0&&result.RenderedFrames>=3&&result.Keyframes>0,"HEVC GPU loopback failed.");
    }
}
if (args.Contains("--video-loopback"))
{
    foreach (var mode in new (uint W,uint H,uint Fps,uint Bitrate)[] { (1920,1080,60,20000000), (3840,2160,60,50000000) })
    {
        var result = await Task.Run(() => HardwareEncoder.LoopbackProbe(mode.W,mode.H,mode.Fps,mode.Bitrate));
        Console.WriteLine($"GPU H264 loopback {mode.W}x{mode.H}@{mode.Fps}: stage={result.Stage}, hr=0x{result.Error:X8}, GPU={result.Adapter}, encoder={result.Encoder}, decoder={result.Decoder}, encoded={result.FramesOut}, decoded={result.DecodedFrames}, rendered={result.RenderedFrames}");
        if (mode.W == 1920) Check(result.Error >= 0 && result.RenderedFrames >= 3, "GPU video loopback validation failed.");
    }
}

if (args.Contains("--desktop-encode"))
{
    var primary = displays.FirstOrDefault(d => d.Primary) ?? displays[0];
    foreach(var cursorless in new[]{false,true})
    {
        var result=await Task.Run(()=>DesktopVideoProbe.Run(primary.Id,60,30000000,cursorless));
        Console.WriteLine($"Desktop GPU source: {result.Width}x{result.Height}, stage={result.Stage}, hr=0x{result.Error:X8}, GPU={result.Adapter}, encoder={result.Encoder}, encoded={result.FramesOut}, IDR={result.Keyframes}, requested cursorless={cursorless}, actual={result.Cursorless}, direct={result.DirectCapture}. No screen content saved or sent.");
        Check(result.Error>=0&&result.FramesOut>=3&&result.Keyframes>0,"Desktop GPU source failed.");
    }
}

if (args.Contains("--rtc-video"))
{
    var address = LanNetwork.Interfaces().Select(x => x.Address).FirstOrDefault(a =>
    {
        var b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] >= 16 && b[1] <= 31;
    }) ?? throw new InvalidOperationException("A private IPv4 interface is required for the local ICE probe.");
    foreach (var size in new (uint Width, uint Height)[] { (1920,1080), (3840,2160) })
    {
        var result = await Task.Run(() => RtcVideoProbe.Run(address, size.Width, size.Height));
        Console.WriteLine($"WebRTC GPU loopback {size.Width}x{size.Height}: stage={result.Stage}, hr=0x{result.Error:X8}, GPU={result.Adapter}, encoded={result.Encoded}, received={result.Received}, decoded={result.Decoded}, rendered={result.Rendered}, foreign candidate rejected={result.ForeignCandidateRejected}, bytes={result.Bytes}; {result.Detail}");
        Check(result.Error >= 0 && result.Rendered >= 8 && result.ForeignCandidateRejected == 1,
            "Encrypted WebRTC GPU video probe failed.");
    }
}

if (args.Contains("--desktop-session"))
{
    var address = LanNetwork.Interfaces().Select(x => x.Address).FirstOrDefault(a =>
    {
        var b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] >= 16 && b[1] <= 31;
    }) ?? throw new InvalidOperationException("A private IPv4 interface is required.");
    await DesktopSessionVerification.RunAsync(address);
}
DisplayGuardVerification.Run();
if (args.Contains("--display-config"))
{
    var topology = DisplayTopology.Read();
    Console.WriteLine($"Display guard available={DisplayGuardProtocol.Available}, active console={DisplayGuardProtocol.IsConsole}, recovery pending={DisplayGuardProtocol.RecoveryPending}");
    foreach (var state in topology)
        Console.WriteLine($"CCD {state.Source} / {state.Name} / adapter {state.Adapter}: active={state.Active}, managed virtual={state.ManagedVirtual}, mutable={state.MutableMode}, {state.Mode.Width}x{state.Mode.Height}@{state.Mode.RefreshMilliHz/1000.0:0.##}, DPI={state.DpiPercent}%, DPI API={state.DpiSupported}, range={state.DpiMin}-{state.DpiMax}%");
    Check(topology.Any(s => s.Active != 0), "No CCD active display state.");
    var before = topology.FirstOrDefault(s => s.Active != 0 && s.MutableMode != 0);
    if (before.Active == 0)
    {
        Check(topology.All(x => x.Active == 0 || x.MutableMode == 0), "Unsafe display mutation was advertised.");
        Console.WriteLine("SKIP CCD write preflight: all current outputs belong to unqualified or third-party adapters.");
    }
    else
    {
    var d = displays.Single(x => x.Id == before.Source);
    var alternate = d.Modes.Where(m => m.Width >= 320 && m.Height >= 200 && m.Width <= before.Mode.Width &&
        m.Height <= before.Mode.Height && m.Width != before.Mode.Width && m.RefreshMillihz <= 144000 &&
        (m.Width & 1) == 0 && (m.Height & 1) == 0)
        .OrderByDescending(m => (long)m.Width*m.Height).ThenByDescending(m => m.RefreshMillihz).First();
    var mode = new PhysicalMode(alternate);
    DisplayTopology.Validate(before, mode, before.X, before.Y);
    Console.WriteLine($"PASS read-only CCD exact-mode validation: {mode.Width}x{mode.Height}@{mode.RefreshMilliHz/1000.0:0.##}");
    Check(!DisplayGuardProtocol.RecoveryPending, "Do not run this probe with an outstanding real display lease.");
    if (DisplayGuardProtocol.Available)
    {
        using (var lease = DisplayGuardClient.Open(new(before, mode, before.X, before.Y, 0, DryRun: true)))
        {
            Check(lease.Healthy && lease.State.Mode.Matches(mode), "Independent guard dry-run failed.");
            var unchanged = DisplayTopology.Find(before);
            Check(unchanged is { } state && state.SameLayout(before) && state.DpiPercent == before.DpiPercent,
                "Dry-run unexpectedly changed the active display.");
            Console.WriteLine("PASS independent guard dry-run and unchanged real desktop");
        }
        Check(!DisplayGuardProtocol.RecoveryPending, "Dry-run left a journal.");
    }
    else Console.WriteLine("SKIP independent guard process: not in the active console session.");
    }
}
Console.WriteLine("NRemote verification complete.");
