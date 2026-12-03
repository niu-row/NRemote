using System.Text.Json;

namespace NRemote.Core;

public sealed record ControllerPreset(string DisplayId, uint Fps, uint Bitrate, int Codec,
    bool Input, bool Clipboard, bool Audio, int Policy, bool Dpi, bool Scale, bool SuperScreen,
    int Width=0, int Height=0, int RefreshMilliHz=0, int InitialDpi=0, int ViewMode=0, double Zoom=1);

public sealed class ApplicationPreferences
{
    private sealed record State(bool HostEnabled, Dictionary<string, ControllerPreset>? Presets);
    private readonly object _gate = new();
    private readonly string _path;
    private State _state;

    public ApplicationPreferences(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "preferences.json");
        _state = File.Exists(_path) ? JsonSerializer.Deserialize<State>(File.ReadAllBytes(_path)) ?? new(false, null) : new(false, null);
    }

    public bool HostEnabled { get { lock (_gate) return _state.HostEnabled; } }
    public void SetHostEnabled(bool enabled)
    {
        lock (_gate) Save(_state with { HostEnabled = enabled });
    }
    public ControllerPreset? Preset(string id)
    {
        lock (_gate) return _state.Presets?.GetValueOrDefault(id);
    }
    public void RememberPreset(string id, ControllerPreset preset)
    {
        if (!DeviceIdentity.IsFingerprint(id)) throw new ArgumentException("Invalid device fingerprint.");
        lock (_gate)
        {
            var presets = new Dictionary<string, ControllerPreset>(_state.Presets ?? [], StringComparer.OrdinalIgnoreCase) { [id] = preset };
            Save(_state with { Presets = presets });
        }
    }
    public void ForgetPreset(string id)
    {
        lock (_gate)
        {
            if (_state.Presets is null || !_state.Presets.ContainsKey(id)) return;
            var presets = new Dictionary<string, ControllerPreset>(_state.Presets, StringComparer.OrdinalIgnoreCase);
            presets.Remove(id);
            Save(_state with { Presets = presets });
        }
    }
    private void Save(State state)
    {
        AtomicFile.Replace(_path, JsonSerializer.SerializeToUtf8Bytes(state, new JsonSerializerOptions { WriteIndented = true }));
        _state = state;
    }
}
