using System.Net;
using System.Runtime.InteropServices;
using System.Diagnostics;
using NRemote.Core;
using NRemote.Protocol;
using NRemote.Windows;

internal static class DesktopSessionVerification
{
    public static async Task RunAsync(IPAddress address)
    {
        var display = WindowsDisplayCatalog.Read().FirstOrDefault(d => d.Primary)
            ?? throw new InvalidOperationException("No primary display.");
        var root = Path.Combine(Path.GetTempPath(), "NRemote.Verify." + Guid.NewGuid().ToString("N"));
        try
        {
            using var controller = DeviceIdentity.LoadOrCreate(new WindowsIdentityStore(Path.Combine(root, "controller")), "Verification controller");
            using var host = DeviceIdentity.LoadOrCreate(new WindowsIdentityStore(Path.Combine(root, "host")), "Verification host");
            var trustA = new TrustStore(Path.Combine(root, "controller"));
            var trustB = new TrustStore(Path.Combine(root, "host"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            await using var listener = new HostServer(host, trustB, (_, _) => Task.FromResult(true),
                WindowsDisplayCatalog.Capabilities, new IPEndPoint(address, 0), a => a.Equals(address),
                (request, peer, local, remote, token) => WindowsDesktopSession.StartAsync(request, peer, local, remote,
                    (permission, _) => Task.FromResult(!permission.RequestInput), new ReadOnlyDisplayLeaseProvider(), token));
            listener.Start();
            await using var connection = await SessionClient.ConnectAsync(controller, trustA, address,
                listener.Endpoint.Port, host.Id, (_, _) => Task.FromResult(true), ct, a => a.Equals(address));
            var request = new DesktopStart
            {
                DisplayId = display.Id, Fps = 30, Bitrate = 20_000_000, RequestInput = true
            };
            var denied = await connection.StartDesktopAsync(request, (_, _, _, _) =>
                throw new InvalidOperationException("Denied desktop request created a receiver."), ct);
            if (denied.Accepted) throw new InvalidOperationException("Input request was not denied.");

            using var window = new HiddenWindow();
            NativeMedia? viewer = null;
            try
            {
                request.RequestInput = false;
                // Exercise renegotiation at the actual current display mode.
                // This opens a dynamic lease but never changes resolution or DPI.
                request.DisplayIntent = new DisplayIntent
                    {
                        Policy = (DisplayResolutionPolicy)(int)ResolutionPolicy.FollowControllerDisplay,
                        Mode = display.Current.Clone(), DynamicFollow = true
                    };
                var offer = await connection.StartDesktopAsync(request, (offer, local, remote, _) =>
                {
                    viewer = NativeMedia.OpenView(window.Handle, local, remote, offer);
                    viewer.SetRemoteDescription(offer.Sdp);
                    return Task.FromResult(new DesktopAnswer { Sdp = viewer.LocalDescription() });
                }, ct);
                if (!offer.Accepted || offer.InputGranted || viewer is null)
                    throw new InvalidOperationException("View-only negotiation failed.");
                var start = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(12))
                {
                    var stats = viewer.Stats();
                    if (stats.Failed) throw new InvalidOperationException($"Desktop media failed: 0x{stats.Error:X8}, stage={stats.FailureStage}, last=0x{stats.LastError:X8}, received={stats.Frames}, presented={stats.Processed}.");
                    if (stats.Open && stats.Frames >= 8 && stats.Processed > 0) break;
                    await Task.Delay(100, ct);
                }
                var result = viewer.Stats();
                if (!result.Open || result.Frames < 8 || result.Processed == 0)
                    throw new InvalidOperationException($"No complete hidden-window video: received={result.Frames}, rendered={result.Processed}.");
                Console.WriteLine($"PASS real desktop / approved view-only TLS signaling / SRTP / swap chain: {offer.Width}x{offer.Height}, received={result.Frames}, presented={result.Processed}; no desktop content saved or sent outside this machine.");
                {
                    var firstGeneration = offer.Generation;
                    if (!offer.DynamicFollow || firstGeneration != 1) throw new InvalidOperationException("Dynamic lease was not authorized.");
                    try
                    {
                        await connection.ResizeDesktopAsync(display.Current, 125,
                            (_,_,_,_) => throw new InvalidOperationException("Unauthorized DPI created media."), ct);
                        throw new InvalidOperationException("Unauthorized DPI request was accepted.");
                    }
                    catch (InvalidDataException) { }
                    var other = display.Current.Clone();
                    other.Width = other.Width > 320 ? other.Width - 2 : other.Width + 2;
                    var refused = await connection.ResizeDesktopAsync(other, 0,
                        (_,_,_,_) => throw new InvalidOperationException("Rejected mode attempted media replacement."), ct);
                    if (refused.Accepted || !viewer.Stats().Open)
                        throw new InvalidOperationException("Rejected mode interrupted the existing stream.");
                    await Task.Delay(2100, ct); // The production host enforces a two-second change limit.
                    var resized = await connection.ResizeDesktopAsync(display.Current, 0, (next, local, remote, _) =>
                    {
                        viewer.Dispose();
                        viewer = NativeMedia.OpenView(window.Handle, local, remote, next);
                        viewer.SetRemoteDescription(next.Sdp);
                        return Task.FromResult(new DesktopAnswer { Sdp = viewer.LocalDescription() });
                    }, ct);
                    if (!resized.Accepted || resized.Generation != firstGeneration + 1 || resized.InputGranted)
                        throw new InvalidOperationException("Dynamic media generation did not advance.");
                    var wait = Stopwatch.StartNew();
                    while (wait.Elapsed < TimeSpan.FromSeconds(12))
                    {
                        var stats = viewer.Stats();
                        if (stats.Failed) throw new InvalidOperationException($"Resize media failed: 0x{stats.Error:X8}.");
                        if (stats.Open && stats.Processed >= 5) break;
                        await Task.Delay(100, ct);
                    }
                    var after = viewer.Stats();
                    if (!after.Open || after.Processed < 5) throw new InvalidOperationException("Resized media did not present frames.");
                    var current = WindowsDisplayCatalog.Read().Single(d => d.Id == display.Id);
                    if (!current.Current.Equals(display.Current) || current.DpiX != display.DpiX || current.DpiY != display.DpiY)
                        throw new InvalidOperationException("Same-mode media test changed the actual display.");
                    Console.WriteLine($"PASS real GPU/DTLS-SRTP media generation {firstGeneration} -> {resized.Generation} with simulated read-only lease, rendered={after.Processed}; rejected unsupported mode and unauthorized DPI; desktop unchanged");
                }

                await connection.StopDesktopAsync(ct);

                await connection.PingAsync(ct);
                Console.WriteLine("PASS rejected control request, authorized viewing, desktop stop and retained control connection");
            }
            finally { viewer?.Dispose(); }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}
