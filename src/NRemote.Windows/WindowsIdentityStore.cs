using System.Security.Cryptography;
using NRemote.Core;

namespace NRemote.Windows;

/// <summary>Current-user DPAPI storage; the existing on-disk identity remains unchanged.</summary>
public sealed class WindowsIdentityStore : IDeviceIdentityStore
{
    private readonly string _path;
    public WindowsIdentityStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "identity.pfx.dpapi");
    }

    public byte[]? Load() => File.Exists(_path)
        ? ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser) : null;

    public void Create(ReadOnlySpan<byte> pfx)
    {
        var plain = pfx.ToArray();
        byte[]? encrypted = null;
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
