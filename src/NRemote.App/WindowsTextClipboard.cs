using System.Windows;
using System.Windows.Threading;
using NRemote.Core;

namespace NRemote.App;

internal sealed class WindowsTextClipboard(Dispatcher dispatcher) : ITextClipboard
{
    public Task<string?> ReadTextAsync(CancellationToken ct) =>
        dispatcher.InvokeAsync<string?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var data = Clipboard.GetDataObject();
            if (data is null || !data.GetDataPresent(DataFormats.UnicodeText, autoConvert: false)) return null;
            var text = data.GetData(DataFormats.UnicodeText, autoConvert: false) as string;
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(text)) _ = ClipboardProtocol.Encode(text);
            return text;
        }, DispatcherPriority.Normal, ct).Task;

    public Task WriteTextAsync(string text, CancellationToken ct)
    {
        _ = ClipboardProtocol.Encode(text);
        return dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            Clipboard.SetText(text, TextDataFormat.UnicodeText);
        }, DispatcherPriority.Normal, ct).Task;
    }
}
