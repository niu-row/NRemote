using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NRemote.Core;

namespace NRemote.App;

internal static class ApprovalWindow
{
    public static Task<ApprovalChoice> ShowAsync(Window owner, Core.ConnectionApproval request, bool persistent, CancellationToken ct)
    {
        return owner.Dispatcher.InvokeAsync(() => Show(owner, request, persistent, ct)).Task.Unwrap();
    }

    private static Task<ApprovalChoice> Show(Window owner, Core.ConnectionApproval request, bool persistent, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<ApprovalChoice>(ct);
        var tcs = new TaskCompletionSource<ApprovalChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window
        {
            Title = request.KnownDevice ? "确认可信设备连接" : "核对设备配对码",
            Owner = !persistent && owner.IsVisible ? owner : null, Width = 560, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = !persistent && owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = persistent || !owner.IsVisible
        };
        var panel = new StackPanel { Margin = new Thickness(26) };
        panel.Children.Add(new TextBlock
        {
            Text = request.PeerName + "  ·  " + request.Address,
            FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = request.KnownDevice
                ? "设备证书已配对。请选择单次连接或长期远控。"
                : "首次连接。请通过可信渠道核对双方显示的配对码，确认完全一致后再接受。",
            Margin = new Thickness(0, 12, 0, 12), TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = request.VerificationCode, FontFamily = new FontFamily("Consolas"), FontSize = 32,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 16)
        });
        panel.Children.Add(new TextBlock { Text = "设备证书 SHA-256 指纹", Foreground = (Brush)Application.Current.FindResource("Muted") });
        panel.Children.Add(new TextBox
        {
            Text = request.PeerId, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"), Margin = new Thickness(0, 5, 0, 18)
        });
        if (persistent) panel.Children.Add(new TextBlock { Text = DeviceAuthorization.PersistentDesktopNotice + " 仅本次允许不会创建长期授权，开启桌面仍需确认。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var deny = new Button { Content = "拒绝", IsCancel = true, MinWidth = 100 };
        var accept = new Button { Content = persistent ? "仅本次允许" : "配对码一致，接受", MinWidth = 150, Margin = new Thickness(8,0,0,0) };
        deny.Click += (_, _) => { tcs.TrySetResult(ApprovalChoice.Deny); window.Close(); };
        accept.Click += (_, _) => { tcs.TrySetResult(ApprovalChoice.Once); window.Close(); };
        buttons.Children.Add(deny); buttons.Children.Add(accept);
        if (persistent)
        {
            var always = new Button { Content = "始终允许远控", MinWidth = 145, Margin = new Thickness(8,0,0,0), Style = (Style)Application.Current.FindResource("PrimaryButton") };
            always.Click += (_, _) => { tcs.TrySetResult(ApprovalChoice.Always); window.Close(); };
            buttons.Children.Add(always);
        }
        panel.Children.Add(buttons);
        window.Content = new Border { Background = Brushes.White, Child = panel };
        CancellationTokenRegistration registration = default;
        window.Closed += (_, _) => { tcs.TrySetResult(ApprovalChoice.Deny); registration.Dispose(); };
        registration = ct.Register(() =>
        {
            tcs.TrySetCanceled(ct);
            if (!owner.Dispatcher.HasShutdownStarted)
                _ = owner.Dispatcher.BeginInvoke(() => { if (window.IsVisible) window.Close(); });
        });
        if (ct.IsCancellationRequested) { registration.Dispose(); return tcs.Task; }
        window.Show(); window.Activate();
        return tcs.Task;
    }
}
