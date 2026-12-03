using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using NRemote.Core;

namespace NRemote.App;

// Vista-style native file picker. A cancellation token closes the actual
// dialog by its exact owner/thread; it never accepts an expired network request.
internal static class WindowsFilePicker
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool EnumWindow(nint hwnd, nint state);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumThreadWindows(uint thread, EnumWindow callback, nint state);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder name, int capacity);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    private static async Task CancelNativeDialogAsync(nint owner, uint thread, CancellationToken cancel, CancellationToken finished)
    {
        // The shell owns its modal message pump. Do not depend on WPF
        // Dispatcher callbacks or issue cross-apartment COM calls. The
        // dedicated transfer window owns at most one native file dialog.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel, finished);
        try { await Task.Delay(Timeout.Infinite, waiting.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        if (!cancel.IsCancellationRequested || finished.IsCancellationRequested) return;
        var name = new StringBuilder(64);
        EnumWindow close = (hwnd, state) =>
        {
            if (finished.IsCancellationRequested || GetWindow(hwnd, 4) != owner) return true; // GW_OWNER
            name.Clear();
            if (GetClassName(hwnd, name, name.Capacity) > 0 && name.ToString() == "#32770")
                _ = PostMessage(hwnd, 0x0010, 0, 0); // WM_CLOSE only to our owned native dialog.
            return true;
        };
        try
        {
            while (!finished.IsCancellationRequested)
            {
                _ = EnumThreadWindows(thread, close, 0);
                await Task.Delay(100, finished).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (finished.IsCancellationRequested) { }
    }

    private const int Cancelled = unchecked((int)0x800704C7);
    private static readonly Guid OpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid SaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");

    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint count, nint filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(nint folder);
        void SetFolder(nint folder);
        void GetFolder(out nint folder);
        void GetCurrentSelection(out nint item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out nint name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult([MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        void AddPlace(nint item, uint alignment);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        [PreserveSig] int Close(int result);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out nint result);
        void GetParent(out nint parent);
        void GetDisplayName(uint type, out nint name);
    }

    public static string? Choose(Window owner, FileTransferRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        owner.Dispatcher.VerifyAccess();
        var save = request.Receiving;
        if (save) FileTransferProtocol.Validate(request.File ?? throw new ArgumentException("Missing incoming file metadata."));
        var type = Type.GetTypeFromCLSID(save ? SaveDialog : OpenDialog, throwOnError: true)!;
        var dialog = (IFileDialog)Activator.CreateInstance(type)!;
        try
        {
            dialog.GetOptions(out var options);
            // FORCEFILESYSTEM, PATHMUSTEXIST, NOCHANGEDIR, NODEREFERENCELINKS,
            // DONTADDTORECENT; existing files are never overwritten by the core.
            options |= 0x40 | 0x800 | 0x8 | 0x100000 | 0x2000000;
            if (save) { options &= ~0x2u; options |= 0x10000; }
            else options |= 0x1000;
            dialog.SetOptions(options);
            var peer = $"{request.PeerName} ({request.PeerAddress})";
            dialog.SetTitle(save
                ? $"接收 {peer} 的文件 · {FileTransferProtocol.SizeLabel((long)request.File!.Size)}"
                : $"选择发送给 {peer} 的文件");
            dialog.SetOkButtonLabel(save ? "接收并保存" : "发送所选文件");
            if (save) dialog.SetFileName(request.File!.Name);
            var hwnd = new WindowInteropHelper(owner).EnsureHandle();
            var thread = GetWindowThreadProcessId(hwnd, out var process);
            if (thread == 0 || process != (uint)Environment.ProcessId)
                throw new InvalidOperationException("Invalid file dialog owner.");
            using var finished = new CancellationTokenSource();
            var watcher = Task.Run(() => CancelNativeDialogAsync(hwnd, thread, ct, finished.Token));
            int result;
            try
            {
                ct.ThrowIfCancellationRequested();
                result = dialog.Show(hwnd);
            }
            finally
            {
                finished.Cancel();
                watcher.GetAwaiter().GetResult();
            }
            ct.ThrowIfCancellationRequested();
            if (result == Cancelled) return null;
            Marshal.ThrowExceptionForHR(result);
            dialog.GetResult(out var item);
            try
            {
                item.GetDisplayName(0x80058000, out var name); // SIGDN_FILESYSPATH
                try { return Marshal.PtrToStringUni(name); }
                finally { Marshal.FreeCoTaskMem(name); }
            }
            finally { Marshal.FinalReleaseComObject(item); }
        }
        finally { Marshal.FinalReleaseComObject(dialog); }
    }
}
