using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NRemote.Core;

namespace NRemote.App;

// Modeless, per-session transfer workspace. File picking is the authorization
// action; it is separate from desktop view, input and clipboard permission.
internal sealed class FileTransferWindow : Window, IFileTransferInteraction
{
    private readonly ControlSession? _session;
    private readonly Action? _cancelHost;
    private readonly TextBlock _title, _name, _status, _amount;
    private readonly ProgressBar _bar;
    private readonly Button _send, _receive, _cancel;
    private CancellationTokenSource? _operation;
    private Task? _task;
    private bool _active, _closed, _closingPermanently, _picking;
    private string _peerAddress = "";

    internal FileTransferWindow(Window owner, ControlSession? session = null, Action? cancelHost = null)
    {
        Owner = session is null ? null : owner; _session = session; _cancelHost = cancelHost; _peerAddress = session?.PeerAddress ?? "";
        Title = "NRemote · 文件传输";
        Width = 520; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("Canvas");
        var root = new StackPanel { Margin = new Thickness(24) };
        _title = new TextBlock { Text = session is null ? "被控端文件传输" : session.PeerName,
            FontSize = 24, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        root.Children.Add(_title);
        root.Children.Add(new TextBlock { Text = "局域网 · 独立双向 TLS · 每个文件单独确认",
            Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 5, 0, 18) });
        var card = new StackPanel();
        _name = new TextBlock { Text = "尚未开始传输", FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 15 };
        _status = new TextBlock { Text = "选择发送本机文件，或请对端选择要发送的文件。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
        _bar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, Value = 0,
            Foreground = (Brush)Application.Current.FindResource("Accent") };
        _amount = new TextBlock { Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 8, 0, 0) };
        card.Children.Add(_name); card.Children.Add(_status); card.Children.Add(_bar); card.Children.Add(_amount);
        root.Children.Add(new Border { Style = (Style)Application.Current.FindResource("Card"), Child = card });
        root.Children.Add(new TextBlock
        {
            Text = "单文件最多 64 GiB。保存时选择新文件名，不覆盖已有文件。未通过完整性校验的文件不会保存。",
            Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 14, 0, 14)
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _send = new Button { Content = "发送本机文件", Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("PrimaryButton") };
        _receive = new Button { Content = "请求远端文件", Margin = new Thickness(0, 0, 8, 0) };
        _cancel = new Button { Content = "关闭", MinWidth = 90 };
        if (session is not null) { actions.Children.Add(_send); actions.Children.Add(_receive); }
        actions.Children.Add(_cancel); root.Children.Add(actions);
        Content = root;
        _send.Click += (_, _) => Start(true);
        _receive.Click += (_, _) => Start(false);
        _cancel.Click += (_, _) => { if (_active) Cancel(); else Hide(); };
        Closing += OnClosing;
        Closed += (_, _) => { _closed = true; _operation?.Cancel(); };
        UpdateActions();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingPermanently) return;
        e.Cancel = true;
        if (_active) Cancel(); else Hide();
    }

    private void Cancel()
    {
        _status.Text = "正在取消传输…";
        _cancel.IsEnabled = false;
        _operation?.Cancel();
        _cancelHost?.Invoke();
    }

    private void UpdateActions()
    {
        bool ready = _session?.FilesAvailable == true && !_active && !_closingPermanently;
        _send.IsEnabled = _receive.IsEnabled = ready;
        _cancel.Content = _active ? "取消传输" : "关闭";
        _cancel.Style = (Style)Application.Current.FindResource(_active ? "DangerButton" : "PrimaryButton");
        _cancel.IsEnabled = true;
    }

    public void Report(FileTransferProgress progress)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(() => Apply(progress));
    }

    private void Apply(FileTransferProgress progress)
    {
        if (_closed || _closingPermanently) return;
        var wasActive = _active;
        _active = progress.Active;
        if (_active && !IsVisible && !wasActive) { Show(); Activate(); }
        _name.Text = progress.FileName.Length == 0 ? "文件传输" : progress.FileName;
        _name.ToolTip = progress.FileName;
        _status.Text = progress.Phase switch
        {
            FileTransferPhase.Waiting => "等待选择文件或对端确认保存位置…",
            FileTransferPhase.Transferring => progress.Receiving ? "正在接收并校验文件…" : "正在发送文件…",
            FileTransferPhase.Completed => progress.Receiving ? "文件已校验并保存。" : "对端已确认完整保存。",
            FileTransferPhase.Declined => "传输未获确认。",
            FileTransferPhase.Cancelled => "传输已取消；请核对已完成的文件。",
            _ => "传输未完成或未收到保存确认。请核对接收端；不会自动重试。"
        };
        _bar.IsIndeterminate = progress.Phase == FileTransferPhase.Waiting;
        _bar.Value = progress.Phase == FileTransferPhase.Completed ? 100 :
            progress.Total == 0 ? 0 : 100.0 * progress.Bytes / progress.Total;
        _amount.Text = progress.Total != 0 || progress.Phase is FileTransferPhase.Transferring or FileTransferPhase.Completed
            ? $"{FileTransferProtocol.SizeLabel(progress.Bytes)} / {FileTransferProtocol.SizeLabel(progress.Total)}" : "";
        UpdateActions();
    }

    public async Task<string?> ChoosePathAsync(FileTransferRequest request, CancellationToken ct)
    {
        return await Dispatcher.InvokeAsync(() =>
        {
            if (_closed || _closingPermanently || _picking || ct.IsCancellationRequested) return null;
            _picking = true;
            try
            {
                _title.Text = request.PeerName;
                _peerAddress = request.PeerAddress;
                if (!IsVisible) { Show(); Activate(); }
                if (request.Receiving)
                {
                    _name.Text = request.File!.Name;
                    _amount.Text = FileTransferProtocol.SizeLabel((long)request.File.Size);
                    _status.Text = "对端请求发送文件。请选择新的保存位置，或取消拒绝。";
                }
                else _status.Text = "对端请求接收文件。仅发送您明确选中的文件。";
                return WindowsFilePicker.Choose(this, request, ct);
            }
            finally { _picking = false; }
        }, DispatcherPriority.Normal, ct).Task;
    }

    private void Start(bool send)
    {
        if (_session?.FilesAvailable != true || _active || _task is { IsCompleted: false }) return;
        _operation = new CancellationTokenSource();
        _task = RunAsync(send, _operation);
    }

    private void ReportControllerProgress(FileTransferProgress progress)
    {
        if (progress.Active) Report(progress);
    }

    private async Task RunAsync(bool send, CancellationTokenSource operation)
    {
        var ct = operation.Token;
        var resultPhase = FileTransferPhase.Declined;
        string name = ""; long size = 0;
        Apply(new("", !send, 0, 0, FileTransferPhase.Waiting));
        try
        {
            FileTransferResult result;
            if (send)
            {
                var path = await ChoosePathAsync(new(_session!.PeerName, _peerAddress, false, null), ct);
                if (path is null) return;
                result = await Task.Run(() => _session.SendFileAsync(path, ReportControllerProgress, ct), ct);
            }
            else result = await Task.Run(() => _session!.ReceiveFileAsync(ChoosePathAsync, ReportControllerProgress, ct), ct);
            name = result.FileName; size = result.Bytes;
            resultPhase = result.Accepted ? FileTransferPhase.Completed : FileTransferPhase.Declined;
        }
        catch (OperationCanceledException) { resultPhase = FileTransferPhase.Cancelled; }
        catch (Exception) { resultPhase = FileTransferPhase.Failed; }
        finally
        {
            if (ReferenceEquals(_operation, operation)) _operation = null;
            operation.Dispose();
            Apply(new(name, !send, resultPhase == FileTransferPhase.Completed ? size : 0, size, resultPhase));
        }
    }

    internal async Task StopAsync()
    {
        if (_closed || _closingPermanently) return;
        _closingPermanently = true;
        _operation?.Cancel();
        if (_task is not null) await _task;
        Close();
    }
}
