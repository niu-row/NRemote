using System.Net;
using System.Security.Authentication;
using NRemote.Core;
using NRemote.Protocol;

internal static class ResidentAuthorizationVerification
{
    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }

    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "NRemote.Authorization." + Guid.NewGuid().ToString("N"));
        try
        {
            using var aStore = new MemoryIdentityStore();
            using var bStore = new MemoryIdentityStore();
            using var cStore = new MemoryIdentityStore();
            using var a = DeviceIdentity.LoadOrCreate(aStore, "Controller A");
            using var b = DeviceIdentity.LoadOrCreate(bStore, "Host B");
            using var c = DeviceIdentity.LoadOrCreate(cStore, "Other controller");
            var at = new TrustStore(Path.Combine(root, "a"));
            var btPath = Path.Combine(root, "b");
            var bt = new TrustStore(btPath);
            var other = new TrustStore(Path.Combine(root, "c"));
            at.Remember(b.Id, b.Name);
            other.Remember(b.Id, b.Name);

            bt.Remember(a.Id, a.Name);
            Check(!bt.Allows(a.Id, DeviceAccess.Connect), "Pairing must not grant persistent access.");
            var revision = bt.Revision(a.Id);
            var allowed = DeviceAccess.Connect | DeviceAccess.View | DeviceAccess.Input;
            Check(bt.Grant(a.Id, a.Name, allowed, revision), "Explicit grant failed.");
            var reopened = new TrustStore(btPath);
            Check(reopened.Allows(a.Id, allowed) && !reopened.Allows(a.Id, DeviceAccess.Clipboard),
                "Scope did not persist exactly.");
            var d = new Display { Id = "test", Name = "Synthetic", Primary = true, DpiX = 96, DpiY = 96,
                Current = new DisplayMode { Width = 1920, Height = 1080, RefreshMillihz = 60000 } };
            var approval = new ConnectionApproval(a.Id, a.Name, "loopback", "", true);
            var required = DeviceAuthorization.Required(new(approval, d, true, 60, 20_000_000,
                new DisplayPlan(DisplayAction.Preserve, d.Current, 0, ""), DynamicFollow:true));
            Check(required.HasFlag(DeviceAccess.PhysicalMode) && required.HasFlag(DeviceAccess.DynamicResolution),
                "Dynamic physical display scope omitted.");
            required = DeviceAuthorization.Required(new(approval,d,true,60,20_000_000,
                new DisplayPlan(DisplayAction.CreateSuperScreen,d.Current,150,""),DynamicFollow:true,RequestScale:true));
            Check(required.HasFlag(DeviceAccess.VirtualDisplay)&&required.HasFlag(DeviceAccess.SystemScale)&&
                required.HasFlag(DeviceAccess.PrimaryWorkspace)&&!required.HasFlag(DeviceAccess.PhysicalMode), "Primary workspace must have its own explicit scope.");

            // The explicitly selected "always allow remote control" grant is
            // stable across physical/virtual planning and feature combinations.
            var allDesktop = DeviceAuthorization.AllDesktop;
            Check(DeviceAuthorization.Normalize(allDesktop)==allDesktop &&
                !allDesktop.HasFlag(DeviceAccess.FileRequests), "Complete desktop grant includes unrelated file access.");
            foreach (var action in new[] { DisplayAction.Preserve, DisplayAction.ChangePhysicalMode,
                DisplayAction.CreateSuperScreen, DisplayAction.CreateVirtualExtension })
            {
                var scope=DeviceAuthorization.Required(new(approval,d,true,60,20_000_000,
                    new DisplayPlan(action,d.Current,175,""),DynamicFollow:true,FollowDpi:true,
                    RequestClipboard:true,RequestAudio:true,RequestScale:true));
                Check((scope & allDesktop)==scope,"Changing desktop plan unexpectedly needs a new durable grant.");
            }

            var preferences = new ApplicationPreferences(root);
            var preset = new ControllerPreset(d.Id,60,20_000_000,0,true,false,false,0,false,false,false);
            preferences.SetHostEnabled(true);
            preferences.RememberPreset(b.Id, preset);
            var loaded = new ApplicationPreferences(root);
            Check(loaded.HostEnabled && loaded.Preset(b.Id)==preset, "Resident preferences not durable.");

            int prompts = 0;
            int attempts = 0;
            TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var host = new HostServer(b, bt, (peer, _) =>
            {
                Interlocked.Increment(ref attempts);
                if (bt.Allows(peer.PeerId, DeviceAccess.Connect)) return Task.FromResult(true);
                if (peer.Resuming) return Task.FromResult(false);
                Interlocked.Increment(ref prompts);
                return Task.FromResult(true);
            }, () => new Capabilities { HostOs = "Authorization regression" },
                new IPEndPoint(IPAddress.Loopback, 0), IPAddress.IsLoopback);
            host.Start();
            host.StateChanged += state => { if (state.Status=="Listening") idle.TrySetResult(); };
            async Task<ControlSession> Connect(DeviceIdentity who, TrustStore trust) =>
                await SessionClient.ConnectAsync(who, trust, IPAddress.Loopback, host.Endpoint.Port, b.Id,
                    (_, _) => Task.FromResult(true), ct, IPAddress.IsLoopback);
            async Task<ControlSession> Resume(DeviceIdentity who, TrustStore trust, ControlSession old) =>
                await SessionClient.ResumeAsync(who, trust, old, IPAddress.Loopback, host.Endpoint.Port, ct, IPAddress.IsLoopback);
            async Task Denied(Func<Task<ControlSession>> connect)
            {
                try
                {
                    await using var unexpected = await connect();
                    throw new InvalidOperationException("Unexpected resumed session.");
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or System.Net.Sockets.SocketException) { }
            }
            async Task Idle()
            {
                await idle.Task.WaitAsync(ct);
                idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            // A durable grant may continue only after an unexpected interruption.
            var first = await Connect(a, at);
            Check(prompts == 0 && first.CanResume, "Durable connection prompted or missing continuation.");
            await first.AbortAsync();
            await Idle();
            await Denied(() => Resume(c, other, first));
            // Invalid continuation never calls the approval handler.
            Check(attempts == 1, "Foreign certificate continuation reached approval.");
            var resumed = await Resume(a, at, first);
            await resumed.PingAsync(ct);
            Check(prompts == 0, "Continuation prompted.");
            await resumed.DisposeAsync();
            await Idle();
            await Denied(() => Resume(a, at, first)); // old token rotated
            await Denied(() => Resume(a, at, resumed)); // graceful close invalidates current token

            var revoked = await Connect(a, at);
            bt.SetAccess(a.Id, DeviceAccess.Connect | DeviceAccess.View);
            await Idle();
            await Denied(() => Resume(a, at, revoked));
            await revoked.DisposeAsync();
            Check(!bt.Grant(a.Id,a.Name,DeviceAccess.Input,revision), "Stale grant resurrected reduced permission.");
            Check(!bt.Allows(a.Id,DeviceAccess.Input), "Input not revoked.");

            var stopped = await Connect(a, at);
            host.DisconnectCurrent();
            await Idle();
            await Denied(() => Resume(a, at, stopped));
            await stopped.DisposeAsync();

            var sleeping = await Connect(a, at);
            host.SetSuspended(true);
            Check(host.IsRunning && !host.CanAcceptConnections, "Suspended listener advertised availability.");
            await Denied(() => Connect(a, at));
            host.SetSuspended(false);
            await Idle();
            Check(host.CanAcceptConnections && bt.Allows(a.Id, DeviceAccess.Connect), "Wake did not preserve the durable grant.");
            await Denied(() => Resume(a, at, sleeping));
            await sleeping.DisposeAsync();

            // Finish TLS before sleeping but withhold Hello until after wake.
            // Such a connection must not be admitted into the new awake epoch.
            using (var oldTcp = new System.Net.Sockets.TcpClient())
            {
                await oldTcp.ConnectAsync(IPAddress.Loopback, host.Endpoint.Port, ct);
                await using var oldTls = await SecureHandshake.AuthenticateClientAsync(oldTcp, a, b.Id, ct);
                host.SetSuspended(true);
                host.SetSuspended(false);
                await Idle();
                try
                {
                    await FrameCodec.WriteAsync(oldTls, new Envelope { Hello = SecureHandshake.NewHello(a) }, ct);
                    await FrameCodec.ReadAsync(oldTls, ct);
                    throw new InvalidOperationException("Pre-sleep handshake was admitted after wake.");
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or System.Net.Sockets.SocketException) { }
            }
            var afterWake = await Connect(a, at);
            await afterWake.PingAsync(ct);
            await afterWake.DisposeAsync();
            await Idle();
            Check(prompts==0, "Wake changed persistent authorization or prompted for it again.");

            var once = await Connect(c, other);
            Check(prompts==1 && bt.Contains(c.Id) && !bt.Allows(c.Id,DeviceAccess.Connect), "Once approval became permanent.");
            await once.AbortAsync();
            await Idle();
            await Denied(() => Resume(c, other, once));
            Check(prompts==1, "Denied continuation triggered a new approval.");

            bt.Revoke(a.Id);
            Check(!bt.Contains(a.Id) && !new TrustStore(btPath).Contains(a.Id), "Revocation was not durable.");
            await host.DisposeAsync();
            Console.WriteLine("PASS scoped device grants, durable resident preferences, certificate-bound single-use continuation, immediate permission reduction, explicit disconnect, suspend/wake admission epochs and one-time approval.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
