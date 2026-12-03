using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace NRemote.Core;

/// <summary>Platform-owned durable secret storage. Load returns caller-owned plaintext; Create must not overwrite an existing identity.</summary>
public interface IDeviceIdentityStore
{
    byte[]? Load();
    void Create(ReadOnlySpan<byte> pfx);
}

public sealed class DeviceIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Id { get; }
    public string Name { get; }

    private DeviceIdentity(X509Certificate2 certificate, string name)
    {
        Certificate = certificate;
        Id = Fingerprint(certificate);
        Name = name;
    }

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NRemote");

    public static DeviceIdentity LoadOrCreate(IDeviceIdentityStore store, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        X509Certificate2 cert;
        if (store.Load() is { } plain)
        {
            try { cert = X509CertificateLoader.LoadPkcs12(plain, null, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (!cert.HasPrivateKey || cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            {
                cert.Dispose();
                throw new CryptographicException("Device identity expired or invalid; explicit re-pairing is required.");
            }
        }
        else
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=NRemote device", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var eku = new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") };
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
            var pfx = generated.Export(X509ContentType.Pkcs12);
            try
            {
                store.Create(pfx);
                cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
            }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
        return new DeviceIdentity(cert, string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim());
    }

    public static string Fingerprint(X509Certificate cert) =>
        Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));

    public static bool IsFingerprint(string? id) => id is { Length: 64 } &&
        id.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f');

    public static bool ValidPeerCertificate(X509Certificate? certificate, string? expectedId)
    {
        if (certificate is null) return false;
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            using var key = cert.GetECDsaPublicKey();
            var now = DateTime.UtcNow;
            return key?.KeySize == 256 && cert.NotBefore.ToUniversalTime() <= now &&
                cert.NotAfter.ToUniversalTime() > now &&
                (expectedId is null || string.Equals(Fingerprint(cert), expectedId, StringComparison.OrdinalIgnoreCase));
        }
        catch (CryptographicException) { return false; }
    }

    public void Dispose() => Certificate.Dispose();
}

internal static class AtomicFile
{
    public static void Create(string path, byte[] content) => Write(path, content, false);
    public static void Replace(string path, byte[] content) => Write(path, content, true);

    private static void Write(string path, byte[] content, bool overwrite)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed record TrustedDevice(string Id, string Name, DateTimeOffset PairedAt, DeviceAccess Access = DeviceAccess.None)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string AccessSummary => DeviceAuthorization.Describe(Access);
}

public sealed class TrustStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, TrustedDevice> _devices;
    private readonly Dictionary<string, long> _revisions = new(StringComparer.OrdinalIgnoreCase);
    public event Action<string>? AccessReduced;

    public TrustStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "trusted-devices.json");
        var devices = File.Exists(_path)
            ? JsonSerializer.Deserialize<TrustedDevice[]>(File.ReadAllBytes(_path)) ?? []
            : [];
        _devices = devices.Where(d => DeviceIdentity.IsFingerprint(d.Id))
            .ToDictionary(d => d.Id, d => d with { Access = DeviceAuthorization.Normalize(d.Access) }, StringComparer.OrdinalIgnoreCase);
    }

    public bool Contains(string id) { lock (_gate) return _devices.ContainsKey(id); }
    public TrustedDevice[] Snapshot() { lock (_gate) return _devices.Values.OrderBy(x => x.Name).ToArray(); }

    public DeviceAccess Access(string id) { lock (_gate) return _devices.TryGetValue(id, out var d) ? d.Access : DeviceAccess.None; }
    public bool Allows(string id, DeviceAccess access) => access != DeviceAccess.None && (Access(id) & access) == access;
    public long Revision(string id) { lock (_gate) return _revisions.GetValueOrDefault(id); }

    // Explicit local approval is the only way to create or expand a durable grant.
    public bool Grant(string id, string name, DeviceAccess access, long revision)
    {
        if (!DeviceIdentity.IsFingerprint(id)) throw new ArgumentException("Invalid certificate fingerprint.", nameof(id));
        lock (_gate)
        {
            if (_revisions.GetValueOrDefault(id) != revision) return false;
            var old = _devices.GetValueOrDefault(id) ?? new TrustedDevice(id, name, DateTimeOffset.UtcNow);
            var next = old with { Access = DeviceAuthorization.Normalize(old.Access | access) };
            var updated = new Dictionary<string, TrustedDevice>(_devices, StringComparer.OrdinalIgnoreCase) { [id] = next };
            Save(updated);
            _devices[id] = next;
            return true;
        }
    }

    public void SetAccess(string id, DeviceAccess access)
    {
        bool reduced;
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var old)) throw new InvalidOperationException("Device is not paired.");
            access = DeviceAuthorization.Normalize(access);
            if (old.Access == access) return;
            var updated = new Dictionary<string, TrustedDevice>(_devices, StringComparer.OrdinalIgnoreCase)
                { [id] = old with { Access = access } };
            Save(updated);
            _devices[id] = updated[id];
            reduced = (old.Access & ~access) != 0;
            if (reduced) _revisions[id] = checked(_revisions.GetValueOrDefault(id) + 1);
        }
        if (reduced) AccessReduced?.Invoke(id);
    }

    public bool RememberIfCurrent(string id, string name, long revision)
    {
        lock (_gate)
        {
            if (_revisions.GetValueOrDefault(id) != revision) return false;
            Remember(id, name);
            return true;
        }
    }

    public void Remember(string id, string name)
    {
        if (!DeviceIdentity.IsFingerprint(id)) throw new ArgumentException("Invalid certificate fingerprint.", nameof(id));
        lock (_gate)
        {
            if (_devices.ContainsKey(id)) return;
            var updated = new Dictionary<string, TrustedDevice>(_devices, StringComparer.OrdinalIgnoreCase)
            {
                [id] = new(id, name, DateTimeOffset.UtcNow)
            };
            Save(updated);
            _devices[id] = updated[id];
        }
    }

    public void Revoke(string id)
    {
        lock (_gate)
        {
            if (!_devices.ContainsKey(id)) return;
            var updated = new Dictionary<string, TrustedDevice>(_devices, StringComparer.OrdinalIgnoreCase);
            updated.Remove(id);
            Save(updated);
            _devices.Remove(id);
            _revisions[id] = checked(_revisions.GetValueOrDefault(id) + 1);
        }
        AccessReduced?.Invoke(id);
    }

    private void Save(Dictionary<string, TrustedDevice> devices) =>
        AtomicFile.Replace(_path, JsonSerializer.SerializeToUtf8Bytes(devices.Values.ToArray(),
            new JsonSerializerOptions { WriteIndented = true }));
}
