using NRemote.Windows;

internal static class DisplayGuardVerification
{
    private sealed class Backend(DisplayState initial) : IDisplayLeaseBackend
    {
        public DisplayState State = initial;
        public bool FailAfterConfigure;
        public bool RejectValidation;
        public uint? ModeDpi;
        public DisplayState? Find(DisplayState target) => State.SameTarget(target) ? State : null;
        public void Validate(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true)
        {
            if (RejectValidation) throw new InvalidOperationException("Unsupported simulated mode");
            Check(State.SameLayout(expected), "Stale topology");
            Check(!enabled || mode.Valid, "Invalid mode");
        }
        public void Configure(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true)
        {
            Validate(expected, mode, x, y, enabled);
            State.Active = enabled ? 1u : 0u;
            State.Mode = mode; State.X = x; State.Y = y; State.Rotation = 1;
            if (ModeDpi is uint dpi) State.DpiPercent = dpi;
            if (FailAfterConfigure) { FailAfterConfigure = false; throw new IOException("Simulated interrupted write"); }
        }
        public void SetDpi(DisplayState expected, uint percent)
        {
            Check(State.SameLayout(expected), "Stale DPI target");
            State.DpiPercent = percent;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "nremote-display-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "lease.json");
            var original = new DisplayState
            {
                Adapter = "adapter", Monitor = "monitor", Source = "source", Name = "test",
                TargetId = 1, Active = 1, MutableMode = 1, Rotation = 1,
                Mode = new(1920, 1080, 60000), DpiSupported = 1, DpiPercent = 125, DpiMin = 100, DpiMax = 300
            };
            var requested = new PhysicalMode(2560, 1440, 60000);
            var spec = new DisplayLeaseSpec(original, requested, 0, 0, 175);
            var backend = new Backend(original);
            var state = new DisplayGuardEngine(path, backend).Apply(spec);
            Check(state.Mode.Matches(requested) && state.DpiPercent == 175 && File.Exists(path), "Lease application failed");
            // Simulate a new recovery process loading the persisted journal.
            Check(new DisplayGuardEngine(path, backend).Restore().Ok, "Journal recovery failed");
            Check(backend.State.SameLayout(original) && backend.State.DpiPercent == 125 && !File.Exists(path), "Original state not restored");
            backend.FailAfterConfigure = true;
            try { new DisplayGuardEngine(path, backend).Apply(spec); throw new InvalidOperationException("Expected interrupted mutation"); }
            catch (IOException) { }
            Check(new DisplayGuardEngine(path, backend).Restore().Ok && backend.State.SameLayout(original) && !File.Exists(path), "Interrupted mutation not restored");
            new DisplayGuardEngine(path, backend).Apply(spec);
            backend.State.Mode = new(1600, 900, 60000);
            var local = backend.State;
            Check(new DisplayGuardEngine(path, backend).Restore().Ok && backend.State.SameLayout(local) && !File.Exists(path), "Local change overwritten");
            backend.State = original;
            backend.ModeDpi = 150;
            new DisplayGuardEngine(path, backend).Apply(spec with { DpiPercent = 0 });
            Check(new DisplayGuardEngine(path, backend).Restore().Ok && backend.State.DpiPercent == 125, "Mode-induced DPI change not restored");
            backend.ModeDpi = null;
            backend.State = original;
            var engine = new DisplayGuardEngine(path, backend);
            engine.Apply(spec with { Dynamic = true });
            var first = backend.State;
            var second = new PhysicalMode(3840,2160,60000);
            backend.RejectValidation = true;
            var rejected = engine.Resize(new(second, 200, true));
            Check(!rejected.Ok && backend.State.SameLayout(first) && backend.State.DpiPercent == first.DpiPercent,
                "Preflight rejection interrupted the existing lease.");
            backend.RejectValidation = false;
            Check(engine.Resize(new(second, 200, true)).Ok && engine.Resize(new(second, 200, false)).Ok,
                "Second-generation display lease failed.");
            Check(backend.State.Mode.Matches(second) && backend.State.DpiPercent == 200, "Second-generation state mismatch.");
            Check(new DisplayGuardEngine(path, backend).Restore().Ok &&
                backend.State.SameLayout(original) && backend.State.DpiPercent == original.DpiPercent && !File.Exists(path),
                "Multiple resizes did not recover the original desktop.");
            engine = new DisplayGuardEngine(path, backend);
            engine.Apply(spec with { Dynamic = true });
            backend.FailAfterConfigure = true;
            try { engine.Resize(new(second, 200, false)); throw new InvalidOperationException("Expected interrupted resize."); }
            catch (IOException) { }
            Check(new DisplayGuardEngine(path, backend).Restore().Ok && backend.State.SameLayout(original) &&
                backend.State.DpiPercent == original.DpiPercent && !File.Exists(path), "Interrupted second resize not restored.");
            Console.WriteLine("PASS repeated dynamic lease transitions, rejected mode preflight and recovery after interrupted resize");
            // A scale-only session snapshots the unchanged physical display
            // and restores its exact original DPI after multiple choices.
            engine = new DisplayGuardEngine(path, backend);
            engine.Apply(new DisplayLeaseSpec(original, original.Mode, 0, 0, 0, Dynamic: true));
            Check(engine.Resize(new(original.Mode, 200, true)).Ok && backend.State.DpiPercent==125,"Scale preflight mutated DPI.");
            Check(!engine.Resize(new(original.Mode, 135, true)).Ok,"Nonstandard scale accepted.");
            Check(engine.Resize(new(original.Mode, 200, false)).Ok && backend.State.SameLayout(original) &&
                backend.State.DpiPercent==200,"DPI-only change modified physical mode.");
            Check(engine.Resize(new(original.Mode, 150, false)).Ok && backend.State.SameLayout(original),"Repeated scale change failed.");
            Check(new DisplayGuardEngine(path, backend).Restore().Ok && backend.State.SameLayout(original) &&
                backend.State.DpiPercent==125 && !File.Exists(path),"Scale-only lease failed to restore original DPI.");
            Console.WriteLine("PASS independent DPI-only lease, fixed physical pixels and original scale recovery.");
            var virtualBefore = original;
            virtualBefore.Active = 0; virtualBefore.ManagedVirtual = 1;
            backend.State = virtualBefore;
            new DisplayGuardEngine(path, backend).Apply(new(virtualBefore, requested, 1920, 0, 0));
            Check(backend.State.Active == 1, "Virtual activation failed");
            Check(new DisplayGuardEngine(path, backend).Restore().Ok && backend.State.Active == 0 && !File.Exists(path), "Virtual lease not disconnected");
            Console.WriteLine("PASS simulated display lease, journal replay, interrupted apply, local edits, DPI and virtual recovery");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}