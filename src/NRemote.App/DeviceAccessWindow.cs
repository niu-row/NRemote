using System.Windows;
using System.Windows.Controls;
using NRemote.Core;

namespace NRemote.App;

internal static class DeviceAccessWindow
{
    internal static DeviceAccess? Edit(Window owner, TrustedDevice device)
    {
        DeviceAccess? result = null;
        var dialog = new Window { Owner = owner, Title = "管理设备长期授权", Width = 550, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = device.Name, FontSize = 22, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "以下权限适用于此证书对应设备的后续连接。移除权限立即结束当前被控会话。文件仍逐项确认。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,10) });
        var choices = DeviceAuthorization.Options.Select(x => (x.Access, Box: new CheckBox { Content = x.Label, IsChecked = (device.Access & x.Access) != 0, Margin = new Thickness(0,4,0,4) })).ToArray();
        var allDesktop = new Button { Content = "选择全部桌面权限", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,8) };
        allDesktop.Click += (_, _) => { foreach (var choice in choices) if ((choice.Access & DeviceAuthorization.AllDesktop) != 0) choice.Box.IsChecked = true; };
        panel.Children.Add(allDesktop);
        foreach (var choice in choices) panel.Children.Add(choice.Box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,14,0,0) };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 90 };
        var save = new Button { Content = "保存授权", MinWidth = 110, Margin = new Thickness(8,0,0,0) };
        save.Click += (_, _) =>
        {
            var access = choices.Where(x => x.Box.IsChecked == true).Aggregate(DeviceAccess.None, (a,x) => a | x.Access);
            var normalized = DeviceAuthorization.Normalize(access);
            if (normalized != access) { MessageBox.Show(dialog, "请先勾选允许直接连接；桌面相关权限需要同时允许观看桌面，DPI 跟随需要分辨率跟随。"); return; }
            result = access;
            dialog.DialogResult = true;
        };
        buttons.Children.Add(cancel); buttons.Children.Add(save); panel.Children.Add(buttons); dialog.Content = panel;
        dialog.ShowDialog();
        return result;
    }
}
