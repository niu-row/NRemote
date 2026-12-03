using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NRemote.Core;

namespace NRemote.App;

internal static class DesktopApprovalWindow
{
    public static Task<ApprovalChoice> ShowAsync(Window owner, DesktopPermissionRequest request, DeviceAccess missing, CancellationToken ct) =>
        owner.Dispatcher.InvokeAsync(() => Show(owner, request, missing, ct)).Task.Unwrap();

    private static Task<ApprovalChoice> Show(Window owner, DesktopPermissionRequest request, DeviceAccess missing, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<ApprovalChoice>(ct);
        var result = new TaskCompletionSource<ApprovalChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window
        {
            Owner = null, Title = "批准远程桌面", Width = 560, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = true
        };
        var panel = new StackPanel { Margin = new Thickness(26) };
        panel.Children.Add(new TextBlock
        {
            Text = request.Peer.PeerName + " · " + request.Peer.Address,
            FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "请求共享显示器：" + request.Display.Name +
                $"\n{request.Display.Current.Width} × {request.Display.Current.Height} · {request.Fps} FPS\n{VideoQuality.Label(request.Codec)} · {VideoQuality.PixelFormat(request.Codec)}\n" +
                (request.RequestInput ? "允许观看并操作本机键盘和鼠标。" : "仅允许观看，不允许键鼠操作。") +
                (request.RequestClipboard ? "\n允许对端手动读取、写入本机纯文本剪贴板（可能包含敏感内容）。" : "\n不允许访问本机剪贴板。") +
                (request.RequestAudio ? "\n同时共享默认播放设备的系统声音（包括其他应用，不采集麦克风）。" : "\n不共享系统声音。"),
            Margin = new Thickness(0, 14, 0, 14), TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "本次尚未长期授权：" + DeviceAuthorization.Describe(missing) + "\n\n" + DeviceAuthorization.PersistentDesktopNotice,
            Foreground = (Brush)Application.Current.FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18)
        });
        if (request.Configuration is { } configuration)
        {
            var mode = configuration.Mode;
            var action = configuration.Action switch
            {
                DisplayAction.Preserve => "保留当前桌面分辨率",
                DisplayAction.ChangePhysicalMode => "临时修改当前物理屏幕分辨率",
                DisplayAction.CreateSuperScreen => "启用独占超级屏（虚拟屏成为主屏，迁移现有应用窗口；物理屏保留，断开恢复）",
                DisplayAction.CreateVirtualExtension => "启用虚拟扩展屏",
                _ => "不支持的显示配置"
            };
            panel.Children.Add(new TextBlock
            {
                Text = action + (mode is null ? "" : $"：{mode.Width} × {mode.Height} / {mode.RefreshMillihz / 1000.0:0.##} Hz") +
                    (configuration.DpiPercent == 0 ? "\n保持系统 DPI" : $"\n临时调整被控系统缩放至 {configuration.DpiPercent}%") +
                    (request.DynamicFollow ? "\n同时批准连接中自动调整同一显示器的分辨率和刷新率" + (request.FollowDpi ? "及 DPI。" : "。") : "") +
                    (request.RequestScale ? "\n允许在连接中调整同一显示器的系统缩放比例（不会改变分辨率）。" : "") +
                    "\n断开后由独立恢复进程撤销本次修改；本地手动修改优先。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18)
            });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var reject = new Button { Content = "拒绝", MinWidth = 90 };
        var allow = new Button { Content = "仅本次允许", MinWidth = 130, Margin = new Thickness(8,0,0,0) };
        reject.Click += (_, _) => { result.TrySetResult(ApprovalChoice.Deny); window.Close(); };
        allow.Click += (_, _) => { result.TrySetResult(ApprovalChoice.Once); window.Close(); };
        var always = new Button { Content = "始终允许远控", MinWidth = 155, Margin = new Thickness(8,0,0,0), Style = (Style)Application.Current.FindResource("PrimaryButton") };
        always.Click += (_, _) => { result.TrySetResult(ApprovalChoice.Always); window.Close(); };
        buttons.Children.Add(reject); buttons.Children.Add(allow); buttons.Children.Add(always); panel.Children.Add(buttons);
        window.Content = new Border { Background = Brushes.White, Child = panel };
        CancellationTokenRegistration registration = default;
        window.Closed += (_, _) => { result.TrySetResult(ApprovalChoice.Deny); registration.Dispose(); };
        registration = ct.Register(() =>
        {
            result.TrySetCanceled(ct);
            if (!owner.Dispatcher.HasShutdownStarted)
                _ = owner.Dispatcher.BeginInvoke(() => { if (window.IsVisible) window.Close(); });
        });
        if (ct.IsCancellationRequested) { registration.Dispose(); return result.Task; }
        window.Show(); window.Activate();
        return result.Task;
    }
}
