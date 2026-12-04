using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace NRemote.App;

internal sealed class ResidentTray : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly System.Drawing.Icon _trayImage;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _host, _disconnect, _startup;
    private readonly MainWindow _window;

    public ResidentTray(MainWindow window)
    {
        _window = window;
        _menu = new Forms.ContextMenuStrip();
        _menu.Items.Add("打开 NRemote", null, (_, _) => Dispatch(window.Reveal));
        _host = new Forms.ToolStripMenuItem("启用被控");
        _host.Click += (_, _) => Dispatch(window.ToggleHostFromTray);
        _menu.Items.Add(_host);
        _disconnect = new Forms.ToolStripMenuItem("断开当前被控连接");
        _disconnect.Click += (_, _) => Dispatch(window.DisconnectHostPeer);
        _menu.Items.Add(_disconnect);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _startup = new Forms.ToolStripMenuItem("登录 Windows 时启动");
        _startup.Click += (_, _) => Dispatch(ToggleStartup);
        _menu.Items.Add(_startup);
        _menu.Items.Add("退出 NRemote", null, (_, _) => Dispatch(window.ExitFromTray));
        _menu.Opening += (_, _) => Update(window.HostEnabled, window.HostConnected);
        using var artwork = typeof(ResidentTray).Assembly.GetManifestResourceStream("NRemote.Tray.ico")
            ?? throw new InvalidOperationException("NRemote tray artwork is missing.");
        _trayImage = new System.Drawing.Icon(artwork, Forms.SystemInformation.SmallIconSize);
        _icon = new Forms.NotifyIcon { Icon = _trayImage, Text = "NRemote", ContextMenuStrip = _menu, Visible = true };
        _icon.DoubleClick += (_, _) => Dispatch(window.Reveal);
    }

    private void Dispatch(Action action)
    {
        if (!_window.Dispatcher.HasShutdownStarted) _ = _window.Dispatcher.BeginInvoke(action);
    }
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string StartupCommand => $"\"{Environment.ProcessPath}\" --background";
    private static bool StartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue("NRemote") as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
    }
    private void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (StartupEnabled()) key.DeleteValue("NRemote", false);
            else key.SetValue("NRemote", StartupCommand, RegistryValueKind.String);
            _startup.Checked = StartupEnabled();
        }
        catch (Exception ex) { _window.Reveal(); System.Windows.MessageBox.Show(_window, "无法更新登录启动设置：" + ex.Message, "NRemote"); }
    }
    public void Update(bool enabled, bool connected)
    {
        _host.Text = enabled ? "停止被控服务" : "启用被控服务";
        _disconnect.Enabled = connected;
        _startup.Checked = StartupEnabled();
        _icon.Text = connected ? "NRemote · 被控连接中" : enabled ? "NRemote · 等待连接" : "NRemote · 被控未启用";
    }
    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _trayImage.Dispose();
        _menu.Dispose();
    }
}
