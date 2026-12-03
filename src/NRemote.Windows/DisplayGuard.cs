using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Windows;

// These records are local IPC and recovery state, not remote protocol.
public sealed record DisplayLeaseSpec(DisplayState Before, PhysicalMode Mode, int X, int Y, uint DpiPercent,
    bool DryRun = false, bool Dynamic = false, bool PrimaryWorkspace = false);
public sealed record DisplayGuardResize(PhysicalMode Mode, uint DpiPercent, bool ValidateOnly);
public sealed record DisplayGuardReply(bool Ok, string Message, DisplayState? State = null);

public static class DisplayGuardProtocol
{
    public const string MutexName = @"Local\NRemote.DisplayLease";
    public const string StopEventName = @"Local\NRemote.DisplayLease.Stop";
    public static readonly JsonSerializerOptions Json = new() { IncludeFields = true, MaxDepth = 16 };
    public static string JournalPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NRemote", "display-lease.json");
    public static string Executable => Path.Combine(AppContext.BaseDirectory, "NRemote.DisplayGuard.exe");
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    public static bool IsConsole => (uint)Process.GetCurrentProcess().SessionId == WTSGetActiveConsoleSessionId();
    public static bool Available => IsConsole && File.Exists(Executable);
    public static bool RecoveryPending => File.Exists(JournalPath);
}

internal interface IDisplayLease : IDisposable
{
    DisplayState State { get; }
    bool Healthy { get; }
    DisplayGuardReply Resize(PhysicalMode mode, uint dpi, bool validateOnly);
}
internal interface IDisplayLeaseProvider
{
    DisplayLeaseSpec? Prepare(Display display, DisplayRequest request, CancellationToken ct, bool dynamic);
    IDisplayLease Open(DisplayLeaseSpec spec, CancellationToken ct);
}
internal sealed class GuardDisplayLeaseProvider : IDisplayLeaseProvider
{
    public DisplayLeaseSpec? Prepare(Display display, DisplayRequest request, CancellationToken ct, bool dynamic) =>
        DisplayLeasePlanner.Prepare(display, request, ct, dynamic);
    public IDisplayLease Open(DisplayLeaseSpec spec, CancellationToken ct) => DisplayGuardClient.Open(spec, ct);
}

public sealed class DisplayGuardClient : IDisplayLease
{
    private readonly Process _process;
    private long _lastHeartbeat;
    private bool _closed, _protocolFaulted;
    public DisplayState State { get; private set; }
    public bool Healthy
    {
        get
        {
            if (_closed || _protocolFaulted || _process.HasExited) return false;
            if (Stopwatch.GetElapsedTime(_lastHeartbeat) >= TimeSpan.FromSeconds(1))
            {
                try { _process.StandardInput.WriteLine("keepalive"); _process.StandardInput.Flush(); }
                catch (IOException) { return false; }
                catch (InvalidOperationException) { return false; }
                _lastHeartbeat = Stopwatch.GetTimestamp();
            }
            return true;
        }
    }

    private DisplayGuardClient(Process process, DisplayState state)
    {
        _process = process; State = state; _lastHeartbeat = Stopwatch.GetTimestamp();
    }

    private static Process Start(string argument)
    {
        if (!DisplayGuardProtocol.Available)
            throw new InvalidOperationException("Independent display recovery helper is missing.");
        return Process.Start(new ProcessStartInfo
        {
            FileName = DisplayGuardProtocol.Executable, Arguments = argument,
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = System.Text.Encoding.UTF8
        }) ?? throw new InvalidOperationException("Display recovery process could not start.");
    }

    private static DisplayGuardReply ReadReply(Process process, TimeSpan timeout)
    {
        var line = process.StandardOutput.ReadLineAsync().WaitAsync(timeout).GetAwaiter().GetResult();
        if (line is null || line.Length > 64 * 1024)
            throw new InvalidOperationException("Display recovery process returned no valid result.");
        return JsonSerializer.Deserialize<DisplayGuardReply>(line, DisplayGuardProtocol.Json)
            ?? throw new InvalidOperationException("Invalid display recovery response.");
    }

    public static DisplayGuardClient Open(DisplayLeaseSpec spec, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var process = Start("--lease");
        try
        {
            process.StandardInput.WriteLine(JsonSerializer.Serialize(spec, DisplayGuardProtocol.Json));
            process.StandardInput.Flush();
            var reply = ReadReply(process, TimeSpan.FromSeconds(25));
            if (!reply.Ok || reply.State is null) throw new InvalidOperationException(reply.Message);
            ct.ThrowIfCancellationRequested();
            return new DisplayGuardClient(process, reply.State.Value);
        }
        catch
        {
            // Closing stdin is the independent recovery process's stop signal.
            try { process.StandardInput.Close(); } catch (IOException) { }
            process.WaitForExit(15000);
            process.Dispose();
            throw;
        }
    }

    public DisplayGuardReply Resize(PhysicalMode mode, uint dpi, bool validateOnly)
    {
        if (_closed || _protocolFaulted || _process.HasExited) throw new IOException("The display lease has ended.");
        try
        {
            _process.StandardInput.WriteLine("resize " + JsonSerializer.Serialize(
                new DisplayGuardResize(mode, dpi, validateOnly), DisplayGuardProtocol.Json));
            _process.StandardInput.Flush();
            var reply = ReadReply(_process, TimeSpan.FromSeconds(20));
            _lastHeartbeat = Stopwatch.GetTimestamp();
            if (reply.State is not { } state || !state.SameTarget(State))
                throw new IOException("The display lease could not be updated: " + reply.Message);
            if (reply.Ok && !validateOnly) State = state;
            return reply;
        }
        catch
        {
            _protocolFaulted = true;
            try { _process.StandardInput.Close(); } catch (IOException) { }
            throw;
        }
    }

    public static Task<DisplayGuardReply> RecoverAsync(bool emergency = false) => Task.Run(() =>
    {
        using var process = Start(emergency ? "--emergency-restore" : "--recover");
        var reply = ReadReply(process, TimeSpan.FromSeconds(35));
        if (!process.WaitForExit(5000)) throw new InvalidOperationException("Display recovery did not exit.");
        return reply;
    });

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            if (_protocolFaulted)
            {
                if (!_process.WaitForExit(15000) || DisplayGuardProtocol.RecoveryPending)
                    throw new IOException("Display recovery requires local attention.");
            }
            else if (!_process.HasExited)
            {
                try { _process.StandardInput.WriteLine("stop"); _process.StandardInput.Flush(); }
                catch (IOException) { }
                finally { _process.StandardInput.Close(); }
                if (!_process.WaitForExit(15000))
                    throw new IOException("Display recovery is still running; use local emergency restore if necessary.");
                var reply = ReadReply(_process, TimeSpan.FromSeconds(2));
                if (!reply.Ok) throw new IOException(reply.Message);
            }
            else if (DisplayGuardProtocol.RecoveryPending)
                throw new IOException("Display recovery process stopped unexpectedly; local recovery required.");
        }
        finally { _process.Dispose(); }
    }
}

public static class DisplayLeasePlanner
{
    public static DisplayLeaseSpec? Prepare(Display display, DisplayRequest request, CancellationToken ct, bool dynamic = false)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Policy == ResolutionPolicy.FollowRemote && request.DpiPercent == 0 && !dynamic) return null;
        if (!DisplayGuardProtocol.Available) throw new InvalidOperationException("Display recovery helper is unavailable.");
        if (DisplayGuardProtocol.RecoveryPending) throw new InvalidOperationException("A previous display lease requires local recovery.");
        var topology = DisplayTopology.Read();
        var matches = topology.Where(s => DisplayTopology.IsCurrent(s, display.Id)).ToArray();
        var virtualTarget = topology.Where(s => s.Active == 0 && s.ManagedVirtual != 0 && s.MutableMode != 0).ToArray();
        var effective = display.Clone();
        effective.CanChangeMode = matches.Length == 1 && matches[0].MutableMode != 0;
        var plan = DisplayPlanner.Plan(effective, request, virtualTarget.Length == 1, dynamic);
        if (plan.Action == DisplayAction.Unsupported) throw new InvalidOperationException(plan.Reason);
        var virtualMode = plan.Action is DisplayAction.CreateSuperScreen or DisplayAction.CreateVirtualExtension;
        DisplayState before;
        int x, y;
        if (virtualMode)
        {
            if (virtualTarget.Length != 1) throw new InvalidOperationException("Exactly one disconnected, dedicated VDD output is required.");
            before = virtualTarget[0];
            var active = topology.Where(s => s.Active != 0).ToArray();
            if (active.Length == 0) throw new InvalidOperationException("A stable local display is required for this version.");
            if (plan.Action == DisplayAction.CreateSuperScreen) { x = 0; y = 0; }
            else
            {
                x = checked(active.Max(s => s.X + (int)s.Mode.Width));
                y = active.First(s => s.X + (int)s.Mode.Width == x).Y;
            }
        }
        else
        {
            if (matches.Length != 1) throw new InvalidOperationException("Cloned or ambiguous display paths cannot be changed.");
            before = matches[0];
            x = before.X; y = before.Y;
        }
        var mode = new PhysicalMode(plan.Mode ?? display.Current);
        var dpi = (uint)request.DpiPercent;
        if (!dynamic && !virtualMode && before.Mode.Matches(mode) && (dpi == 0 || dpi == before.DpiPercent)) return null;
        if (before.MutableMode == 0) throw new InvalidOperationException("This display belongs to another adapter or is not safe to change.");
        if (!mode.Valid) throw new InvalidOperationException("Target display mode is outside the supported range.");
        if (dpi != 0 && before.Active != 0 && !DisplayTopology.SupportsScale(before, dpi))
            throw new InvalidOperationException("The requested per-monitor DPI is unsupported.");
        return new DisplayLeaseSpec(before, mode, x, y, dpi, Dynamic: dynamic, PrimaryWorkspace: plan.Action == DisplayAction.CreateSuperScreen);
    }
}
