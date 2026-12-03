using NRemote.Core;
using NRemote.Protocol;
using NRemote.Windows;

// Test-only adapter: no PnP, CCD, DPI or registry writes. The actual
// desktop and actual native encoder/decoder remain in use.
internal sealed class ReadOnlyDisplayLeaseProvider : IDisplayLeaseProvider
{
    public DisplayLeaseSpec? Prepare(Display display, DisplayRequest request, CancellationToken ct, bool dynamic)
    {
        ct.ThrowIfCancellationRequested();
        if (!dynamic) return null;
        var state = DisplayTopology.Read().Single(s => DisplayTopology.IsCurrent(s, display.Id));
        var current = new PhysicalMode(display.Current);
        if (!state.Mode.Matches(current) || request.Size.Width != current.Width ||
            request.Size.Height != current.Height || request.RefreshMilliHz != current.RefreshMilliHz ||
            request.DpiPercent != 0)
            throw new InvalidOperationException("Read-only media verification may only lease the unchanged desktop.");
        state.MutableMode = 1;
        return new DisplayLeaseSpec(state, current, state.X, state.Y, 0, Dynamic: true);
    }

    public IDisplayLease Open(DisplayLeaseSpec spec, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new Lease(spec.Before);
    }

    private sealed class Lease(DisplayState state) : IDisplayLease
    {
        public DisplayState State { get; } = state;
        public bool Healthy { get; private set; } = true;
        public DisplayGuardReply Resize(PhysicalMode mode, uint dpi, bool validateOnly)
        {
            if (!Healthy) throw new ObjectDisposedException(nameof(Lease));
            if (!State.Mode.Matches(mode) || dpi != 0)
                return new(false, "Read-only media test rejects all actual mode changes.", State);
            return new(true, "Same-mode media reconfiguration only.", State);
        }
        public void Dispose() => Healthy = false;
    }
}
