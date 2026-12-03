using System.Text;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

// Explicit user-initiated plain-text transfer only. No polling, history,
// rich-format conversion, implicit file transfer, or clipboard persistence.
public interface ITextClipboard
{
    Task<string?> ReadTextAsync(CancellationToken ct);
    Task WriteTextAsync(string text, CancellationToken ct);
}

public sealed record ClipboardTransferResult(bool Accepted, string? Text = null, string Reason = "");

public static class ClipboardProtocol
{
    public const int MaxUtf8Bytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ByteString Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text.Length > MaxUtf8Bytes || text.Contains('\0'))
            throw new InvalidDataException("Clipboard text is empty, too large, or contains NUL.");
        try
        {
            if (Utf8.GetByteCount(text) > MaxUtf8Bytes)
                throw new InvalidDataException("Clipboard text exceeds 128 KiB in UTF-8.");
            return ByteString.CopyFrom(Utf8.GetBytes(text));
        }
        catch (EncoderFallbackException) { throw new InvalidDataException("Clipboard text contains invalid Unicode."); }
    }

    public static string Decode(ByteString bytes)
    {
        if (bytes.Length is 0 or > MaxUtf8Bytes)
            throw new InvalidDataException("Invalid clipboard text size.");
        try
        {
            var text = Utf8.GetString(bytes.Span);
            if (text.Contains('\0')) throw new InvalidDataException("Clipboard text contains NUL.");
            return text;
        }
        catch (DecoderFallbackException) { throw new InvalidDataException("Invalid clipboard UTF-8."); }
    }

    public static void Validate(ClipboardExchange request)
    {
        if (request.Generation == 0 || request.Read && !request.Utf8Text.IsEmpty)
            throw new InvalidDataException("Invalid clipboard exchange.");
        if (!request.Read) _ = Decode(request.Utf8Text);
    }

    public static ClipboardTransferResult ReadResult(ClipboardResult result, bool read)
    {
        if (result.Reason.Length > 256 || result.Reason.Any(char.IsControl) ||
            !result.Accepted && !result.Utf8Text.IsEmpty ||
            result.Accepted && !read && !result.Utf8Text.IsEmpty ||
            result.Accepted && result.Reason.Length != 0)
            throw new InvalidDataException("Invalid clipboard response.");
        return new(result.Accepted, result.Accepted && read ? Decode(result.Utf8Text) : null, result.Reason);
    }

    internal static async Task<ClipboardResult> ExchangeAsync(ITextClipboard clipboard, ClipboardExchange request,
        CancellationToken ct)
    {
        Validate(request);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (request.Read)
            {
                var text = await clipboard.ReadTextAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(text)) return new() { Reason = "No plain text available." };
                return new() { Accepted = true, Utf8Text = Encode(text) };
            }
            await clipboard.WriteTextAsync(Decode(request.Utf8Text), ct).ConfigureAwait(false);
            return new() { Accepted = true };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Never return exception text or clipboard content to the peer on failure.
            return new() { Reason = "Clipboard unavailable or text exceeds the supported limit." };
        }
    }
}
