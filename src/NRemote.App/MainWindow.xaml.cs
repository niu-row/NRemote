using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using NRemote.Core;
using NRemote.Windows;

namespace NRemote.App;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly HashSet<ConnectionWindow> _connections = [];
    private DeviceIdentity? _identity;
    private TrustStore? _trust;
    private DiscoveryService? _discovery;
    private HostServer? _host;
    private FileTransferWindow? _hostFiles;
    private bool _connecting, _closing, _allowClose, _initialized, _hostChanging;
    private bool _hostConnected, _suspended;
    private int _powerEpoch;
    private Task _powerCleanup = Task.CompletedTask;
    private CancellationTokenSource? _connectStop;
    private ResidentTray? _tray;
    private ApplicationPreferences? _preferences;
    internal bool HostEnabled => _host is not null;
    internal bool HostConnected => _hostConnected;

    internal void Reveal()
    {
        if (_closing) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    internal async void ToggleHostFromTray() => await ToggleHostAsync();
    internal void DisconnectHostPeer() => _host?.DisconnectCurrent();
    internal async void ExitFromTray() => await ExitAsync();

    public MainWindow()
    {
        InitializeComponent();
        void SelectPage()
        {
            var index = Navigation.SelectedIndex;
            DevicesPage.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
            TrustPage.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            DisplayPage.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        Navigation.SelectionChanged += (_, _) => SelectPage();
        SelectPage();
        DeviceGrid.SelectionChanged += (_, _) => UpdateConnectionActions();
        ManualAddress.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && ConnectManual.IsEnabled)
            {
                e.Handled = true;
                ConnectByIp(ConnectManual, e);
            }
        };
        _refresh.Tick += (_, _) => RefreshLists();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            _identity = DeviceIdentity.LoadOrCreate(new WindowsIdentityStore(DeviceIdentity.DefaultDirectory));
            _trust = new TrustStore(DeviceIdentity.DefaultDirectory);
            _preferences = new ApplicationPreferences(DeviceIdentity.DefaultDirectory);
            _tray = new ResidentTray(this);
            Microsoft.Win32.SystemEvents.PowerModeChanged += PowerModeChanged;
            if (Environment.GetCommandLineArgs().Contains("--background", StringComparer.Ordinal)) Hide();
            LocalName.Text = _identity.Name;
            LocalIdentity.Text = "设备指纹  " + _identity.Id[..16] + "…";
            LocalAddresses.Text = string.Join("    ", LanNetwork.Interfaces().Select(x => x.Address.ToString()).Distinct());
            try { _discovery = new DiscoveryService(_identity, () => _host?.CanAcceptConnections == true); }
            catch (SocketException ex) { StatusText.Text = "发现端口无法使用，仍可手动 IP 连接：" + ex.Message; }
            _refresh.Start();
            RefreshLists();
            if (_discovery is not null) StatusText.Text = "局域网发现已启动。可信设备可以直接连接。";
            await ReadEngineAsync();
            RestoreDisplayButton.IsEnabled = DisplayGuardProtocol.Available;
            if (DisplayGuardProtocol.RecoveryPending)
            {
                try
                {
                    if (DisplayGuardProtocol.Available)
                    {
                        var recovery = await DisplayGuardClient.RecoverAsync();
                        StatusText.Text = (recovery.Ok ? "显示恢复：" : "显示恢复待处理：") + recovery.Message;
                        await ReadEngineAsync();
                    }
                    else StatusText.Text = "存在未恢复的显示租约，请回到本机控制台执行恢复。";
                }
                catch (Exception ex) { StatusText.Text = "显示恢复待处理：" + ex.Message; }
            }
            if (!_closing && _preferences.HostEnabled && !DisplayGuardProtocol.RecoveryPending && _host is null)
                await ToggleHostAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "初始化失败：" + ex.Message;
            HostToggle.IsEnabled = ConnectManual.IsEnabled = ConnectSelected.IsEnabled = false;
        }
    }

    private void UpdateConnectionActions()
    {
        var ready = !_connecting && !_closing && !_suspended && _identity is not null && _trust is not null;
        ConnectManual.IsEnabled = ready;
        ConnectSelected.IsEnabled = ready && DeviceGrid.SelectedItem is DeviceRow;
    }

    private void RefreshLists()
    {
        if (_trust is null) return;
        var selected = DeviceGrid.SelectedItem as DeviceRow;
        var rows = _discovery?.Snapshot().Select(x =>
            new DeviceRow(x.Id, x.Name, x.Address.ToString(), _trust.Contains(x.Id) ? "已配对" : "未配对")).ToArray() ?? [];
        var old = DeviceGrid.ItemsSource as DeviceRow[];
        if (old is null || !old.SequenceEqual(rows))
        {
            DeviceGrid.ItemsSource = rows;
            if (selected is not null)
                DeviceGrid.SelectedItem = rows.FirstOrDefault(x => x.Id == selected.Id && x.Address == selected.Address);
        }
        var trusted = _trust.Snapshot();
        var oldTrusted = TrustGrid.ItemsSource as TrustedDevice[];
        if (oldTrusted is null || !oldTrusted.SequenceEqual(trusted))
            TrustGrid.ItemsSource = trusted;
        UpdateConnectionActions();
    }

    private async void RefreshDevices(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_discovery is not null) await _discovery.ScanAsync(_lifetime.Token);
            RefreshLists();
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex) { StatusText.Text = "刷新失败：" + ex.Message; }
    }

    private async void ToggleHost(object sender, RoutedEventArgs e) => await ToggleHostAsync();

    private async Task ToggleHostAsync(bool persist = true)
    {
        if (_identity is null || _trust is null || _closing || _hostChanging || _suspended) return;
        _hostChanging = true;
        HostToggle.IsEnabled = false;
        try
        {
            if (_host is not null)
            {
                var host = _host;
                _host = null;
                _hostConnected = false;
                try { await host.DisposeAsync(); }
                finally
                {
                    try { if (_hostFiles is not null) await _hostFiles.StopAsync(); }
                    finally
                    {
                        _hostFiles = null;
                        HostState.Text = "被控服务未启用";
                        HostIndicator.Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(147,160,179));
                        HostToggle.Content = "启用局域网被控";
                        HostToggle.Style = (Style)FindResource("PrimaryButton");
                        if (persist) _preferences?.SetHostEnabled(false);
                    }
                }
            }
            else
            {
                if (DisplayGuardProtocol.RecoveryPending) throw new InvalidOperationException("请先恢复显示配置。");
                var files = new FileTransferWindow(this, cancelHost: () => _host?.CancelFileTransfer());
                var host = new HostServer(_identity, _trust, ApproveIncomingAsync, WindowsDisplayCatalog.Capabilities,
                    desktopFactory: (request, peer, local, remote, ct) =>
                        WindowsDesktopSession.StartAsync(request, peer, local, remote,
                            ApproveDesktopAsync, ct),
                    clipboard: new WindowsTextClipboard(Dispatcher), files: files,
                    allowFileRequests: peer => !_trust.Allows(peer.PeerId, DeviceAccess.Connect) || _trust.Allows(peer.PeerId, DeviceAccess.FileRequests));
                host.StateChanged += state =>
                {
                    if (_closing) return;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_host != host || _closing) return;
                        _hostConnected = state.Status is "AwaitingApproval" or "Connected" or "Viewing" or "Controlling";
                        _tray?.Update(true, _hostConnected);
                        HostState.Text = state.Status switch
                        {
                            "Listening" => "允许局域网连接 · 等待配对",
                            "Suspended" => "系统休眠 · 暂停连接",
                            "AwaitingApproval" => $"等待本机确认 · {state.PeerName}",
                            "Connected" => $"已连接 · {state.PeerName}",
                            "Viewing" => $"正在共享桌面 · {state.PeerName}",
                            "Controlling" => $"正在被远程控制 · {state.PeerName}",
                            "ListenerFailed" => "监听失败",
                            "DisplayRecoveryRequired" => "需要本机恢复显示 · 请恢复后重新启用被控服务",
                            _ => "连接已结束"
                        };
                        HostIndicator.Fill = new System.Windows.Media.SolidColorBrush(state.Status switch
                        {
                            "Listening" or "Connected" or "Viewing" or "Controlling" => System.Windows.Media.Color.FromRgb(77,211,170),
                            "AwaitingApproval" => System.Windows.Media.Color.FromRgb(255,194,100),
                            "ListenerFailed" or "DisplayRecoveryRequired" => System.Windows.Media.Color.FromRgb(255,132,146),
                            _ => System.Windows.Media.Color.FromRgb(147,160,179)
                        });
                        RefreshLists();
                    });
                };
                _host = host; _hostFiles = files;
                try { host.Start(); }
                catch
                {
                    _host = null; _hostFiles = null;
                    try { await host.DisposeAsync(); } finally { await files.StopAsync(); }
                    throw;
                }
                HostToggle.Content = "停止被控服务";
                HostToggle.Style = (Style)FindResource("DangerButton");
                if (persist) _preferences?.SetHostEnabled(true);
                StatusText.Text = "被控服务已启用。已长期授权的设备可直接连接。";
            }
        }
        catch (Exception ex) { StatusText.Text = "被控服务操作失败：" + ex.Message; }
        finally
        {
            _hostChanging = false;
            _tray?.Update(HostEnabled, HostConnected);
            if (!_closing) HostToggle.IsEnabled = !_suspended;
        }
    }

    private async Task<bool> ApproveIncomingAsync(ConnectionApproval request, CancellationToken ct)
    {
        var trust = _trust!;
        var revision = trust.Revision(request.PeerId);
        if (trust.Allows(request.PeerId, DeviceAccess.Connect)) return true;
        if (request.Resuming) return false;
        var choice = await ApprovalWindow.ShowAsync(this, request, true, ct);
        ct.ThrowIfCancellationRequested();
        return choice == ApprovalChoice.Once || choice == ApprovalChoice.Always &&
            trust.Grant(request.PeerId, request.PeerName, DeviceAuthorization.All, revision);
    }

    private async Task<bool> ApproveDesktopAsync(DesktopPermissionRequest request, CancellationToken ct)
    {
        var trust = _trust!;
        var required = DeviceAuthorization.Required(request);
        var revision = trust.Revision(request.Peer.PeerId);
        if (trust.Allows(request.Peer.PeerId, required)) return true;
        if (request.Peer.Resuming) return false;
        var choice = await DesktopApprovalWindow.ShowAsync(this, request, required & ~trust.Access(request.Peer.PeerId), ct);
        ct.ThrowIfCancellationRequested();
        return choice == ApprovalChoice.Once || choice == ApprovalChoice.Always &&
            trust.Grant(request.Peer.PeerId, request.Peer.PeerName, DeviceAuthorization.AllDesktop, revision);
    }

    private async Task<bool> ApproveOutgoingAsync(ConnectionApproval request, CancellationToken ct) =>
        _trust!.Contains(request.PeerId) || await ApprovalWindow.ShowAsync(this, request, false, ct) != ApprovalChoice.Deny;

    private async void ConnectSelectedDevice(object sender, RoutedEventArgs e) => await ConnectSelectionAsync();
    private async void DeviceDoubleClick(object sender, MouseButtonEventArgs e) => await ConnectSelectionAsync(true);

    private async Task ConnectSelectionAsync(bool quick=false)
    {
        if (DeviceGrid.SelectedItem is DeviceRow row && IPAddress.TryParse(row.Address, out var address))
            await ConnectAsync(address, row.Id, quick);
        else StatusText.Text = "请选择局域网设备。";
    }

    private async void ConnectByIp(object sender, RoutedEventArgs e)
    {
        if (!IPAddress.TryParse(ManualAddress.Text.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            StatusText.Text = "请输入有效的局域网 IPv4 地址。";
            return;
        }
        await ConnectAsync(address, null, true);
    }

    private async Task ConnectAsync(IPAddress address, string? expectedId, bool quick)
    {
        if (_connecting || _closing || _suspended || _identity is null || _trust is null) return;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _connectStop = attempt;
        _connecting = true;
        ConnectManual.IsEnabled = ConnectSelected.IsEnabled = false;
        StatusText.Text = $"正在连接 {address}，请在双方确认设备身份。";
        ControlSession? session = null;
        try
        {
            session = await SessionClient.ConnectAsync(_identity, _trust, address, LanNetwork.ControlPort,
                expectedId, ApproveOutgoingAsync, attempt.Token);
            if (_closing || _suspended || attempt.IsCancellationRequested) return;
            var window = new ConnectionWindow(session, _preferences!, ResumeAsync, quick);
            _connections.Add(window);
            window.Closed += (_, _) => _connections.Remove(window);
            window.Show();
            session = null; // Ownership moves to the connection window.
            StatusText.Text = "已建立加密控制会话。";
            RefreshLists();
        }
        catch (OperationCanceledException) { if (!_closing) StatusText.Text = "连接取消或超时。"; }
        catch (Exception ex) { StatusText.Text = "连接失败：" + ex.Message; }
        finally
        {
            if (session is not null) await session.DisposeAsync();
            _connectStop = null;
            _connecting = false;
            UpdateConnectionActions();
        }
    }

    private Task<ControlSession> ResumeAsync(ControlSession old, CancellationToken ct)
    {
        var address = _discovery?.Snapshot().FirstOrDefault(d => d.Id.Equals(old.PeerId, StringComparison.OrdinalIgnoreCase))?.Address
            ?? IPAddress.Parse(old.PeerAddress);
        return SessionClient.ResumeAsync(_identity!, _trust!, old, address, LanNetwork.ControlPort, ct);
    }

    private void ManageAccess(object sender, RoutedEventArgs e)
    {
        if (_trust is null || TrustGrid.SelectedItem is not TrustedDevice device) return;
        if (DeviceAccessWindow.Edit(this, device) is { } access)
        {
            try { _trust.SetAccess(device.Id, access); RefreshLists(); StatusText.Text = "设备授权已更新。"; }
            catch (Exception ex) { StatusText.Text = "更新授权失败：" + ex.Message; }
        }
    }

    private void RevokeTrust(object sender, RoutedEventArgs e)
    {
        if (_trust is null || TrustGrid.SelectedItem is not TrustedDevice d) return;
        if (MessageBox.Show(this, $"撤销 {d.Name} 的设备信任？将断开该设备当前被控连接，后续需重新配对及授权。", "撤销信任",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            _trust.Revoke(d.Id);
            foreach (var connection in _connections.Where(w => w.PeerId.Equals(d.Id, StringComparison.OrdinalIgnoreCase)).ToArray()) connection.Close();
            _preferences?.ForgetPreset(d.Id); RefreshLists(); StatusText.Text = "已撤销信任。";
        }
        catch (Exception ex) { StatusText.Text = "撤销失败：" + ex.Message; }
    }

    private async void RefreshEngine(object sender, RoutedEventArgs e) => await ReadEngineAsync();

    private async void RestoreDisplay(object sender, RoutedEventArgs e)
    {
        if (!DisplayGuardProtocol.Available || _closing) return;
        if (MessageBox.Show("结束当前 NRemote 显示租约并尝试恢复原显示配置？", "紧急恢复显示",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        RestoreDisplayButton.IsEnabled = false;
        try
        {
            var result = await DisplayGuardClient.RecoverAsync(emergency: true);
            StatusText.Text = (result.Ok ? "显示恢复：" : "恢复失败：") + result.Message;
            await ReadEngineAsync();
        }
        catch (Exception ex) { StatusText.Text = "显示恢复失败：" + ex.Message; }
        finally { if (!_closing) RestoreDisplayButton.IsEnabled = DisplayGuardProtocol.Available; }
    }

    private async Task ReadEngineAsync()
    {
        try
        {
            var result = await Task.Run(() => (Displays: WindowsDisplayCatalog.Read(), Codecs: WindowsCodecInventory.Read()));
            if (_closing) return;
            DisplayGrid.ItemsSource = result.Displays.Select(x => new
            {
                Name = x.Name + (x.Primary ? " · 主屏" : ""),
                Resolution = $"{x.Current.Width} × {x.Current.Height}",
                Refresh = $"{x.Current.RefreshMillihz / 1000.0:0.##} Hz",
                Dpi = $"{x.DpiX / 96.0:P0}",
                Modes = x.Modes.Count
            }).ToArray();
            var c = result.Codecs;
            CodecState.Text = $"Media Foundation 注册能力（非实测）：H.264 硬编 {c.H264HardwareEncoders} / 硬解 {c.H264HardwareDecoders}；" +
                $"HEVC 硬编 {c.HevcHardwareEncoders} / 硬解 {c.HevcHardwareDecoders}。";
        }
        catch (Exception ex) { if (!_closing) CodecState.Text = "原生引擎检测失败：" + ex.Message; }
    }

    private void PowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode is Microsoft.Win32.PowerModes.Suspend or Microsoft.Win32.PowerModes.Resume)
            _ = Dispatcher.BeginInvoke(new Action(() => ApplyPowerMode(e.Mode == Microsoft.Win32.PowerModes.Suspend)));
    }

    private async void ApplyPowerMode(bool suspended)
    {
        if (_closing || _identity is null || _trust is null) return;
        int epoch = ++_powerEpoch;
        try
        {
            if (suspended)
            {
                _suspended = true;
                HostToggle.IsEnabled = false;
                _host?.SetSuspended(true);
                _connectStop?.Cancel();
                UpdateConnectionActions();
                var closing = _connections.ToArray();
                foreach (var window in closing) window.Close();
                _powerCleanup = Task.WhenAll(_powerCleanup, Task.WhenAll(closing.Select(w => w.StopAsync())));
                StatusText.Text = "系统休眠，远控连接已暂停。";
                await _powerCleanup;
                return;
            }
            if (_suspended)
            {
                try { await _powerCleanup; }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Power transition cleanup: {0}", ex.GetType().Name); }
                if (_closing || epoch != _powerEpoch) return;
                _powerCleanup = Task.CompletedTask;
            }
            if (_closing || epoch != _powerEpoch) return;
            _suspended = false;
            _host?.SetSuspended(false);
            // The listener may have failed while the network interface was
            // unavailable. Recreate it without changing the resident setting.
            while (_hostChanging && !_closing && epoch == _powerEpoch) await Task.Delay(25);
            if (_closing || epoch != _powerEpoch) return;
            if (_host is { IsRunning: false }) await ToggleHostAsync(persist: false);
            if (_host is null && _preferences?.HostEnabled == true && !DisplayGuardProtocol.RecoveryPending)
                await ToggleHostAsync(persist: false);
            if (_closing || epoch != _powerEpoch) return;
            LocalAddresses.Text = string.Join("    ", LanNetwork.Interfaces().Select(x => x.Address.ToString()).Distinct());
            if (_discovery is not null) await _discovery.ScanAsync(_lifetime.Token);
            RefreshLists();
            StatusText.Text = DisplayGuardProtocol.RecoveryPending ? "显示恢复待处理，请先恢复原显示配置。" : "系统已唤醒，局域网发现已刷新；可重新连接。";
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex) { if (!_closing) StatusText.Text = "休眠恢复失败：" + ex.Message; }
        finally
        {
            if (!_closing && epoch == _powerEpoch)
            {
                HostToggle.IsEnabled = !_suspended && !_hostChanging;
                UpdateConnectionActions();
            }
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (!_closing && _tray is not null) Hide();
        else if (!_closing) _ = ExitAsync();
    }

    private async Task ExitAsync()
    {
        if (_closing) return;
        _closing = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerModeChanged;
        _refresh.Stop();
        await _lifetime.CancelAsync();
        try
        {
            while (_hostChanging || _connecting) await Task.Delay(25);
            foreach (var window in _connections.ToArray())
            {
                window.Close();
                await window.StopAsync();
            }
            try { await _powerCleanup; } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Power transition cleanup: {0}", ex.GetType().Name); }
            try { if (_host is not null) await _host.DisposeAsync(); }
            finally { if (_hostFiles is not null) await _hostFiles.StopAsync(); }
            if (_discovery is not null) await _discovery.DisposeAsync();
        }
        finally
        {
            _identity?.Dispose();
            _lifetime.Dispose();
            _tray?.Dispose();
            _allowClose = true;
            Application.Current.Shutdown();
        }
    }

    private sealed record DeviceRow(string Id, string Name, string Address, string Trust);
}
