using System.Security.Cryptography;
using NRemote.Core;

sealed class MemoryIdentityStore : IDeviceIdentityStore,IDisposable
{
    private byte[]? _data;
    public byte[]? Load()=>_data?.ToArray();
    public void Create(ReadOnlySpan<byte> bytes)
    {
        if(_data is not null)throw new InvalidOperationException("Identity already exists.");
        _data=bytes.ToArray();
    }
    public void Dispose(){if(_data is not null)CryptographicOperations.ZeroMemory(_data);}
}
