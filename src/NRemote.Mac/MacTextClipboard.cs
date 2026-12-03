using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Google.Protobuf;
using NRemote.Core;

namespace NRemote.Mac;

public sealed class MacTextClipboard : ITextClipboard
{
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_clipboard_read([Out] byte[] data,uint capacity,out uint count);
    [DllImport(MacPlatform.Library)] private static extern int nr_mac_clipboard_write(byte[] data,uint count);
    public Task<string?> ReadTextAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var buffer = new byte[ClipboardProtocol.MaxUtf8Bytes];
        try
        {
            var status = nr_mac_clipboard_read(buffer, (uint)buffer.Length, out var count);
            ct.ThrowIfCancellationRequested();
            if (status == 1) return Task.FromResult<string?>(null);
            MacPlatform.Check(status, "Reading plain text from clipboard");
            if (count > buffer.Length) throw new InvalidDataException("Invalid clipboard byte count.");
            return Task.FromResult<string?>(ClipboardProtocol.Decode(ByteString.CopyFrom(buffer,0,checked((int)count))));
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    public Task WriteTextAsync(string text,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data=ClipboardProtocol.Encode(text).ToByteArray();
        try { MacPlatform.Check(nr_mac_clipboard_write(data,(uint)data.Length),"Writing plain text to clipboard"); }
        finally { CryptographicOperations.ZeroMemory(data); }
        return Task.CompletedTask;
    }
}
