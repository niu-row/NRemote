using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using NRemote.Protocol;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential)]
public struct PhysicalMode
{
    public uint Width, Height, RefreshMilliHz;
    public PhysicalMode(uint width, uint height, uint refreshMilliHz) =>
        (Width, Height, RefreshMilliHz) = (width, height, refreshMilliHz);
    public PhysicalMode(DisplayMode mode) : this(mode.Width, mode.Height, mode.RefreshMillihz) { }
    public readonly DisplayMode ToProtocol() => new()
    { Width = Width, Height = Height, RefreshMillihz = RefreshMilliHz };
    [JsonIgnore] public readonly bool Valid => Width is >= 320 and <= 8192 && Height is >= 200 and <= 8192 &&
        (Width & 1) == 0 && (Height & 1) == 0 && RefreshMilliHz is >= 1000 and <= 240000;
    public readonly bool Matches(PhysicalMode other, uint tolerance = 0) =>
        Width == other.Width && Height == other.Height &&
        Math.Abs((long)RefreshMilliHz - other.RefreshMilliHz) <= tolerance;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct DisplayState
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Adapter;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Monitor;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Source;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
    public uint TargetId, Active, ManagedVirtual, MutableMode;
    public int X, Y;
    public PhysicalMode Mode;
    public uint Rotation, DpiSupported, DpiPercent, DpiMin, DpiMax;

    public readonly bool SameTarget(DisplayState other) =>
        ManagedVirtual == other.ManagedVirtual && TargetId == other.TargetId && !string.IsNullOrEmpty(Adapter) && !string.IsNullOrEmpty(Monitor) &&
        string.Equals(Adapter, other.Adapter, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Monitor, other.Monitor, StringComparison.OrdinalIgnoreCase);

    public readonly bool SameLayout(DisplayState other, uint refreshTolerance = 0) =>
        SameTarget(other) && Active == other.Active &&
        (Active == 0 || X == other.X && Y == other.Y && Rotation == other.Rotation &&
            Mode.Matches(other.Mode, refreshTolerance));
}

internal sealed class TopologyHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public TopologyHandle() : base(true) { }
    protected override bool ReleaseHandle() { DisplayTopology.Close(handle); return true; }
}

public static class DisplayTopology
{
    private const string Dll = "NRemote.Native.dll";
    public static readonly uint[] StandardScales = [100,125,150,175,200,225,250,300,350,400,450,500];
    [DllImport(Dll, ExactSpelling = true)] private static extern int nr_topology_open(out TopologyHandle handle);
    [DllImport(Dll, ExactSpelling = true, EntryPoint = "nr_topology_close")] internal static extern void Close(nint handle);
    [DllImport(Dll, ExactSpelling = true)] private static extern uint nr_topology_count(TopologyHandle handle);
    [DllImport(Dll, ExactSpelling = true)] private static extern int nr_topology_get(TopologyHandle handle, uint index, out DisplayState state);
    [DllImport(Dll, ExactSpelling = true)]
    private static extern int nr_display_configure(in DisplayState expected, in PhysicalMode mode, int x, int y, uint enabled, uint apply);
    [DllImport(Dll, ExactSpelling = true)]
    private static extern int nr_display_workspace(in DisplayState expected, in PhysicalMode mode,
        [In] DisplayState[] before, [In] DisplayState[] after, uint count, uint enabled, uint apply);
    internal static void Workspace(DisplayState expected, PhysicalMode mode, DisplayState[] before,
        DisplayState[] after, bool enabled, bool apply)
    {
        if (before.Length != after.Length || before.Length is < 1 or > 16)
            throw new ArgumentException("Invalid workspace topology.");
        Marshal.ThrowExceptionForHR(nr_display_workspace(in expected, in mode, before, after,
            (uint)before.Length, enabled ? 1u : 0u, apply ? 1u : 0u));
    }

    [DllImport(Dll, ExactSpelling = true)] private static extern int nr_display_set_dpi(in DisplayState expected, uint percent);

    public static DisplayState[] Read()
    {
        Marshal.ThrowExceptionForHR(nr_topology_open(out var handle));
        using (handle)
        {
            var count = nr_topology_count(handle);
            if (count > 128) throw new InvalidOperationException("Too many display targets.");
            var states = new DisplayState[count];
            for (uint i = 0; i < count; ++i)
                Marshal.ThrowExceptionForHR(nr_topology_get(handle, i, out states[i]));
            return states;
        }
    }

    public static DisplayState? Find(DisplayState target) =>
        Read().Where(x => x.SameTarget(target)).Select(x => (DisplayState?)x).SingleOrDefault();

    public static void Validate(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true) =>
        Marshal.ThrowExceptionForHR(nr_display_configure(in expected, in mode, x, y, enabled ? 1u : 0u, 0));

    internal static void Configure(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true) =>
        Marshal.ThrowExceptionForHR(nr_display_configure(in expected, in mode, x, y, enabled ? 1u : 0u, 1));

    internal static void SetDpi(DisplayState expected, uint percent) =>
        Marshal.ThrowExceptionForHR(nr_display_set_dpi(in expected, percent));

    internal static void DescribeScales(Display display, DisplayState state)
    {
        display.Scales.Clear();
        if (state.Active == 0 || state.MutableMode == 0 ||
            !SupportsScale(state,state.DpiPercent) || !state.Mode.Valid ||
            display.Current.Width != state.Mode.Width || display.Current.Height != state.Mode.Height ||
            Math.Round(display.DpiX*100.0/96.0)!=state.DpiPercent || Math.Round(display.DpiY*100.0/96.0)!=state.DpiPercent)
            return;
        foreach (var percent in StandardScales.Where(p => SupportsScale(state,p)))
            display.Scales.Add(new SystemScale
            {
                Mode = display.Current.Clone(), DpiPercent = percent,
                LogicalWidth = (uint)Math.Round(display.Current.Width * 100.0 / percent, MidpointRounding.AwayFromZero),
                LogicalHeight = (uint)Math.Round(display.Current.Height * 100.0 / percent, MidpointRounding.AwayFromZero)
            });
        if (display.Scales.Count < 2) display.Scales.Clear();
    }

    public static bool SupportsScale(DisplayState state, uint percent) =>
        state.DpiSupported != 0 && percent >= state.DpiMin && percent <= state.DpiMax && StandardScales.Contains(percent);

    public static bool IsCurrent(DisplayState state, string source) =>
        state.Active != 0 && string.Equals(state.Source, source, StringComparison.OrdinalIgnoreCase);
}
