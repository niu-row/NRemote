using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NRemote.Core;

namespace NRemote.Mac.App;

internal sealed class MacFileInteraction(int role) : IFileTransferInteraction
{
    private const string Library = "libNRemote.Mac.Platform.dylib";
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<string?>> Picks = new();
    private static long _nextId;

    [DllImport(Library, EntryPoint = "nr_mac_ui_file_pick")]
    private static extern void Pick(long id, int role, int save,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string suggested);
    [DllImport(Library, EntryPoint = "nr_mac_ui_file_cancel_pick")]
    private static extern void CancelPick(long id);
    [DllImport(Library, EntryPoint = "nr_mac_ui_file_state")]
    private static extern void State(int role, int phase, int active, double percent,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string amount);

    internal static void Complete(long id, string? path)
    {
        if (Picks.TryRemove(id, out var result)) result.TrySetResult(path);
    }

    public async Task<string?> ChoosePathAsync(FileTransferRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Receiving) FileTransferProtocol.Validate(request.File!);
        var id = Interlocked.Increment(ref _nextId);
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Picks[id] = result;
        try
        {
            var peer = $"{request.PeerName} ({request.PeerAddress})";
            Pick(id, role, request.Receiving ? 1 : 0,
                request.Receiving ? $"接收 {peer} 的文件" : $"选择发送给 {peer} 的文件",
                request.Receiving
                    ? $"{request.File!.Name} · {FileTransferProtocol.SizeLabel((long)request.File.Size)}\n请选择新的保存位置，不覆盖已有文件。"
                    : "仅发送您明确选中的本机文件。",
                request.File?.Name ?? "");
            // Queue native cancellation after the picker creation request.
            using var registration = ct.Register(() =>
            {
                if (Picks.TryRemove(id, out var pending)) pending.TrySetCanceled(ct);
                CancelPick(id);
            });
            return await result.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { Picks.TryRemove(id, out _); }
    }

    public void Report(FileTransferProgress progress)
    {
        var message = progress.Phase switch
        {
            FileTransferPhase.Waiting => "等待选择文件或对端确认保存位置…",
            FileTransferPhase.Transferring => progress.Receiving ? "正在接收并校验文件…" : "正在发送文件…",
            FileTransferPhase.Completed => progress.Receiving ? "文件已校验并保存。" : "对端已确认完整保存。",
            FileTransferPhase.Declined => "传输未获确认。",
            FileTransferPhase.Cancelled => "传输已取消；请核对已完成的文件。",
            _ => "传输未完成或未收到保存确认。请核对接收端；不会自动重试。"
        };
        var amount = progress.Total != 0 || progress.Phase is FileTransferPhase.Transferring or FileTransferPhase.Completed
            ? $"{FileTransferProtocol.SizeLabel(progress.Bytes)} / {FileTransferProtocol.SizeLabel(progress.Total)}" : "";
        var percent = progress.Phase == FileTransferPhase.Completed ? 100 :
            progress.Total == 0 ? 0 : 100.0 * progress.Bytes / progress.Total;
        State(role, (int)progress.Phase, progress.Active ? 1 : 0, percent, progress.FileName, message, amount);
    }
}
