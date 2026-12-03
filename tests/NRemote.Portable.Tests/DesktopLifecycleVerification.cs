using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using NRemote.Core;
using NRemote.Protocol;

internal static class DesktopLifecycleVerification
{
    internal static async Task RunAsync()
    {
        await ExerciseAsync(unhealthy: true, cleanupFails: false, abortAnswer: false);
        await ExerciseAsync(unhealthy: false, cleanupFails: true, abortAnswer: false);
        await ExerciseAsync(unhealthy: false, cleanupFails: true, abortAnswer: true);
        Console.WriteLine("PASS unhealthy media can stop cleanly; failed desktop cleanup requires local recovery and does not advertise listening.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task ExerciseAsync(bool unhealthy, bool cleanupFails, bool abortAnswer)
    {
        var root = Path.Combine(Path.GetTempPath(), "NRemote.DesktopLifecycle." + Guid.NewGuid().ToString("N"));
        try
        {
            using var aStore = new MemoryIdentityStore();
            using var bStore = new MemoryIdentityStore();
            using var a = DeviceIdentity.LoadOrCreate(aStore, "Lifecycle controller");
            using var b = DeviceIdentity.LoadOrCreate(bStore, "Lifecycle host");
            var at = new TrustStore(Path.Combine(root, "a"));
            var bt = new TrustStore(Path.Combine(root, "b"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            var display = new Display { Id = "lifecycle-test", Name = "Synthetic display", Primary = true,
                DpiX = 96, DpiY = 96, Current = new DisplayMode { Width = 1920, Height = 1080, RefreshMillihz = 60000 } };
            var states = new ConcurrentQueue<string>();
            var terminal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int connected = 0;
            ProbeDesktop? desktop = null;
            await using var host = new HostServer(b, bt, (peer, _) => Task.FromResult(peer.PeerId == a.Id), () =>
            {
                var caps = new Capabilities { HostOs = "Synthetic lifecycle verification", DesktopStreaming = true };
                caps.Displays.Add(display.Clone());
                return caps;
            }, new IPEndPoint(IPAddress.Loopback, 0), IPAddress.IsLoopback,
                (request, _, _, _, _) =>
                    Task.FromResult<IHostDesktopSession?>(desktop = new ProbeDesktop(display, request, unhealthy, cleanupFails)));
            host.StateChanged += state =>
            {
                states.Enqueue(state.Status);
                if (state.Status == "Connected") Volatile.Write(ref connected, 1);
                if (state.Status == "DisplayRecoveryRequired" ||
                    state.Status == "Listening" && Volatile.Read(ref connected) != 0)
                    terminal.TrySetResult(state.Status);
            };
            host.Start();
            await using var session = await SessionClient.ConnectAsync(a, at, IPAddress.Loopback, host.Endpoint.Port, b.Id,
                (peer, _) => Task.FromResult(peer.PeerId == b.Id), ct, IPAddress.IsLoopback);
            var request = new DesktopStart { DisplayId = display.Id, Fps = 30, Bitrate = 8_000_000 };
            if (abortAnswer)
            {
                try
                {
                    await session.StartDesktopAsync(request, (_, _, _, _) => throw new IOException("Synthetic answer failure."), ct);
                    throw new InvalidOperationException("Answer failure was not propagated.");
                }
                catch (IOException) { }
            }
            else
            {
                var offer = await session.StartDesktopAsync(request, (_, _, _, _) =>
                    Task.FromResult(new DesktopAnswer { Sdp = "v=0\r\n" }), ct);
                Check(offer.Accepted, "Synthetic desktop was declined.");
                if (cleanupFails)
                {
                    try
                    {
                        await session.StopDesktopAsync(ct);
                        throw new InvalidOperationException("Failed desktop cleanup was acknowledged.");
                    }
                    catch (Exception ex) when (ex is IOException or AuthenticationException) { }
                }
                else
                {
                    await session.StopDesktopAsync(ct);
                    await session.PingAsync(ct);
                }
            }
            await session.DisposeAsync();
            var status = await terminal.Task.WaitAsync(ct);
            Check(status == (cleanupFails ? "DisplayRecoveryRequired" : "Listening"), "Incorrect terminal host state: " + status);
            Check(desktop?.DisposeCalls == 1, "Desktop cleanup did not run exactly once.");
            if (cleanupFails)
            {
                // A recovery fault is latched until this host service is restarted.
                try
                {
                    await using var unexpected = await SessionClient.ConnectAsync(a, at, IPAddress.Loopback, host.Endpoint.Port, b.Id,
                        (_, _) => Task.FromResult(true), ct, IPAddress.IsLoopback);
                    throw new InvalidOperationException("Host accepted a new control connection before recovery.");
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException) { }
            }
            await host.DisposeAsync();
            var observed = states.ToArray();
            Check(observed.Count(s => s == "Listening") == (cleanupFails ? 1 : 2), "Recovery status was overwritten by listening.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class ProbeDesktop(Display display, DesktopStart request, bool unhealthy, bool cleanupFails) : IHostDesktopSession
    {
        public DesktopOffer Offer { get; } = new() { Accepted = true, Display = display.Clone(), Width = display.Current.Width,
            Height = display.Current.Height, Fps = request.Fps, Bitrate = request.Bitrate, Sdp = "v=0\r\n", Generation = 1 };
        public bool IsHealthy => !unhealthy;
        public int DisposeCalls { get; private set; }
        public Task ApplyAnswerAsync(DesktopAnswer answer, CancellationToken ct) => Task.CompletedTask;
        public void HandleInput(InputBatch batch) => throw new InvalidOperationException("No input in lifecycle verification.");
        public Task<DesktopOffer> ResizeAsync(DesktopResize request, CancellationToken ct) =>
            throw new InvalidOperationException("No display changes in lifecycle verification.");
        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            if (cleanupFails) throw new IOException("Synthetic display recovery failure.");
            return ValueTask.CompletedTask;
        }
    }
}
