using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NRemote.Core;
using NRemote.Protocol;
using NRemote.Windows;

namespace NRemote.App;

public partial class ConnectionWindow : Window
{
    private ControlSession _session;
    private readonly ApplicationPreferences _preferences;
    private readonly Func<ControlSession, CancellationToken, Task<ControlSession>> _resume;
    private readonly bool _quick;
    private int _resumeBudget = 4;
    private ControllerPreset? _lastPreset;
    public string PeerId => _session.PeerId;
    private readonly CancellationTokenSource _stop = new();
    private Task? _heartbeat;
    private Task? _stopTask;
    private Display? _local;
    private bool _ready, _updating;
    private PixelPoint _pan;
    private Point? _drag;
    private ViewportTransform? _transform;
    private RemoteDesktopWindow? _desktop;
    private FileTransferWindow? _files;

    public ConnectionWindow(ControlSession session, ApplicationPreferences preferences,
        Func<ControlSession, CancellationToken, Task<ControlSession>> resume, bool quick)
    {
        _session = session; _preferences = preferences; _resume = resume; _quick = quick;
        InitializeComponent();
        ApplyCapabilities();
    }

    private void ApplyCapabilities()
    {
        var session = _session;
        PeerTitle.Text = session.PeerName;
        FilesButton.IsEnabled = session.FilesAvailable;
        ConnectionInfo.Text = session.Encryption;
        RemoteDisplays.ItemsSource = session.Capabilities.Displays.Select(d => new DisplayChoice(d)).ToArray();
        RemoteDisplays.SelectedIndex = session.Capabilities.Displays.Count > 0 ? 0 : -1;
        StartDesktopButton.IsEnabled = session.Capabilities.DesktopStreaming && session.Capabilities.Displays.Count > 0;
        ResolutionMode.SelectedIndex = 1;
        ResolutionMode.IsEnabled = session.Capabilities.DisplayConfiguration;
        RequestClipboard.IsEnabled = session.Capabilities.ClipboardText;
        RequestAudio.IsEnabled = session.Capabilities.SystemAudio && NativeMedia.AudioAvailable(false);
        AllowSuper.IsEnabled = session.Capabilities.VirtualDisplay;
        AllowSuper.IsChecked = false;
        ApplyDpi.IsEnabled = session.Capabilities.DpiChange;
        RequestControl.IsChecked = true;
    }

    private Display? Selected => (RemoteDisplays.SelectedItem as DisplayChoice)?.Display;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_ready) return;
        _ready = true;
        UpdateLocal();
        UpdateDisplay();
        ApplyPreset(_preferences.Preset(_session.PeerId));
        _heartbeat = HeartbeatAsync();
        if (_quick) Dispatcher.BeginInvoke(() => StartDesktop(this, new RoutedEventArgs()));
    }

    private static void SelectValue(ComboBox box, string value)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
            if (item.Content?.ToString() == value) { box.SelectedItem = item; return; }
    }

    private bool ApplyPreset(ControllerPreset? preset)
    {
        if (preset is null) return true;
        var match = RemoteDisplays.Items.OfType<DisplayChoice>().FirstOrDefault(x => x.Display.Id == preset.DisplayId);
        if (match is not null) RemoteDisplays.SelectedItem = match;
        UpdateDisplay();
        RequestControl.IsChecked = preset.Input;
        RequestClipboard.IsChecked = RequestClipboard.IsEnabled && preset.Clipboard;
        RequestAudio.IsChecked = RequestAudio.IsEnabled && preset.Audio;
        RequestScale.IsChecked = RequestScale.IsEnabled && preset.Scale;
        ResolutionMode.SelectedIndex = ResolutionMode.IsEnabled ? (ResolutionPolicy)preset.Policy switch
        {
            ResolutionPolicy.FollowControllerDisplay => 0, ResolutionPolicy.FollowRemote => 1,
            ResolutionPolicy.Custom => 2, ResolutionPolicy.VirtualExtension => 3,
            ResolutionPolicy.FollowViewport => 4, _ => 1
        } : 1;
        AllowSuper.IsChecked = AllowSuper.IsEnabled && preset.SuperScreen;
        ApplyDpi.IsChecked = ApplyDpi.IsEnabled && (preset.Dpi || preset.InitialDpi > 0);
        FollowLocalDpi.IsChecked = preset.Dpi;
        if (preset.InitialDpi > 0 && !preset.Dpi) DpiMode.Text = preset.InitialDpi.ToString(CultureInfo.InvariantCulture);
        if (ResolutionMode.SelectedIndex is 2 or 3 && preset.Width > 0 && preset.Height > 0 && preset.RefreshMilliHz > 0)
        {
            WidthText.Text = preset.Width.ToString(CultureInfo.InvariantCulture);
            HeightText.Text = preset.Height.ToString(CultureInfo.InvariantCulture);
            RefreshText.Text = (preset.RefreshMilliHz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        }
        SelectValue(StreamFps, preset.Fps.ToString(CultureInfo.InvariantCulture));
        SelectValue(StreamBitrate, (preset.Bitrate / 1_000_000).ToString(CultureInfo.InvariantCulture));
        var codecIndex = preset.Codec + 1;
        StreamCodec.SelectedIndex = codecIndex >= 1 && codecIndex < StreamCodec.Items.Count &&
            StreamCodec.Items[codecIndex] is ComboBoxItem { IsEnabled:true } ? codecIndex : 0;
        ViewMode.SelectedIndex = Math.Clamp(preset.ViewMode, 0, 4);
        Zoom.Value = Math.Clamp(double.IsFinite(preset.Zoom) ? preset.Zoom * 100 : 100, 25, 400);
        RefreshPlan();
        return match is not null;
    }

    private void OnLocationChanged(object? sender, EventArgs e)
    {
        if (!_ready) return;
        var previousDisplay=_local?.Id;
        UpdateLocal();
        if(previousDisplay!=_local?.Id)UpdateCodecChoices();
        RefreshPlan();
    }

    private void UpdateLocal()
    {
        try
        {
            var local = WindowsDisplayCatalog.ForWindow(new WindowInteropHelper(this).Handle);
            if (_local?.Id == local?.Id && _local?.Current.Equals(local?.Current) == true && _local?.DpiX == local?.DpiX) return;
            _local = local;
            SyncFields();
        }
        catch { /* The display topology may be changing; keep the last valid choice. */ }
    }

    private void DisplayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) UpdateDisplay();
    }

    private void UpdateDisplay()
    {
        var d = Selected;
        DisplaySummary.Text = d is null ? "被控端没有活动显示器" :
            $"{d.Current.Width}×{d.Current.Height} · {d.Current.RefreshMillihz / 1000.0:0.##} Hz · 系统缩放 {SystemScaling.Current(d)}";
        DisplaySummary.ToolTip = d is null ? null : $"桌面原点 ({d.X}, {d.Y}) · {d.Modes.Count} 个显示模式";
        ResolutionMode.IsEnabled = d?.CanChangeMode == true || _session.Capabilities.VirtualDisplay;
        if (!ResolutionMode.IsEnabled) ResolutionMode.SelectedIndex = 1;
        RequestScale.IsEnabled=d?.Scales.Count>=2;
        RequestScale.IsChecked=RequestScale.IsEnabled&&RequestScale.IsChecked==true;
        ApplyDpi.IsEnabled = d?.CanChangeDpi == true && _session.Capabilities.DisplayConfiguration;
        if (!ApplyDpi.IsEnabled) ApplyDpi.IsChecked = false;
        UpdateCodecChoices();
        _pan = default;
        SyncFields();
        RefreshPlan();
    }

    private void UpdateCodecChoices()
    {
        var d=Selected;
        var window=new WindowInteropHelper(this).Handle;
        HevcChoice.IsEnabled=d?.HevcMain==true&&NativeMedia.DecodeAvailable(d.Current.Width,d.Current.Height,VideoCodec.HevcMain,window);
        FourFourFourChoice.IsEnabled=d?.Hevc444==true&&NativeMedia.DecodeAvailable(d.Current.Width,d.Current.Height,VideoCodec.Hevc444,window);
        HdrChoice.IsEnabled=d?.HevcHdr10==true&&NativeMedia.DecodeAvailable(d.Current.Width,d.Current.Height,VideoCodec.HevcHdr10,window);
    }

    private void SyncFields()
    {
        if (!_ready || _updating || WidthText is null) return;
        _updating = true;
        try
        {
            var source = ResolutionMode.SelectedIndex switch { 0 => _local, 1 => Selected, _ => null };
            WidthText.IsEnabled = HeightText.IsEnabled = RefreshText.IsEnabled = ResolutionMode.SelectedIndex is 2 or 3;
            if (ResolutionMode.SelectedIndex == 4 && Preview is not null && Preview.ActualWidth > 32 && Preview.ActualHeight > 32)
            {
                var scale = VisualTreeHelper.GetDpi(Preview);
                WidthText.Text = (Math.Max(32, ((int)(Preview.ActualWidth * scale.DpiScaleX)) & ~1)).ToString(CultureInfo.InvariantCulture);
                HeightText.Text = (Math.Max(32, ((int)(Preview.ActualHeight * scale.DpiScaleY)) & ~1)).ToString(CultureInfo.InvariantCulture);
                RefreshText.Text = ((_local?.Current.RefreshMillihz ?? 60000) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            }
            FollowLocalDpi.IsEnabled = ApplyDpi.IsChecked == true;
            DpiMode.IsEnabled = ApplyDpi.IsChecked == true && FollowLocalDpi.IsChecked != true;
            if (FollowLocalDpi.IsChecked == true && _local is not null)
                DpiMode.Text = Math.Round(_local.DpiX * 100.0 / 96.0).ToString(CultureInfo.InvariantCulture);
            if (source?.Current is not null)
            {
                WidthText.Text = source.Current.Width.ToString(CultureInfo.InvariantCulture);
                HeightText.Text = source.Current.Height.ToString(CultureInfo.InvariantCulture);
                RefreshText.Text = (source.Current.RefreshMillihz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            }
        }
        finally { _updating = false; }
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready || _updating) return;
        if (sender == ResolutionMode && ResolutionMode.SelectedIndex is 2 or 3) AdvancedDisplay.IsExpanded = true;
        if (sender == ResolutionMode || sender == FollowLocalDpi || sender == ApplyDpi || (sender == Preview && ResolutionMode.SelectedIndex == 4)) SyncFields();
        Zoom.IsEnabled = ViewMode.SelectedIndex == (int)ViewScaleMode.Custom;
        if (sender == ViewMode || sender == Zoom) _pan = default;
        RefreshPlan();
    }

    private void DpiInputChanged(object sender, KeyboardFocusChangedEventArgs e) => RefreshPlan();

    private DisplayRequest BuildRequest()
    {
        if (Selected is not { } display) throw new InvalidOperationException("请选择被控显示器。");
        var policy = ResolutionMode.SelectedIndex switch
        {
            0 => ResolutionPolicy.FollowControllerDisplay, 1 => ResolutionPolicy.FollowRemote,
            2 => ResolutionPolicy.Custom, 3 => ResolutionPolicy.VirtualExtension, _ => ResolutionPolicy.FollowViewport
        };
        int w = (int)display.Current.Width, h = (int)display.Current.Height;
        double hz = display.Current.RefreshMillihz / 1000.0;
        int dpi = 0;
        if (policy != ResolutionPolicy.FollowRemote &&
            (!int.TryParse(WidthText.Text, out w) || !int.TryParse(HeightText.Text, out h) ||
             !double.TryParse(RefreshText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out hz) ||
             !double.IsFinite(hz) || hz is < 1 or > 240))
            throw new ArgumentException("请输入有效的分辨率和刷新率。");
        if (ApplyDpi.IsChecked == true &&
            (!int.TryParse(DpiMode.Text, out dpi) || !DisplayTopology.StandardScales.Contains((uint)dpi)))
            throw new ArgumentException("请选择有效的系统 DPI 缩放比例。");
        var request = new DisplayRequest(policy, new(w, h), (int)Math.Round(hz * 1000), dpi,
            AllowSuper.IsChecked == true);
        // Window-follow uses the actual remote render HWND after layout, not this preview's size.
        if (policy != ResolutionPolicy.FollowViewport) DesktopProtocol.ValidateIntent(DesktopProtocol.ToIntent(request));
        return request;
    }

    private void RefreshPlan()
    {
        if (!_ready || _updating || Selected is not { } display) return;
        try
        {
            var request = BuildRequest();
            var plan = DisplayPlanner.Plan(display, request, _session.Capabilities.VirtualDisplay,
                request.Policy is ResolutionPolicy.FollowControllerDisplay or ResolutionPolicy.FollowViewport);
            var action = plan.Action switch
            {
                DisplayAction.Preserve => "保留现有显示模式",
                DisplayAction.ChangePhysicalMode => display.CanChangeMode ? "物理显示器支持目标模式" : "此显示器不允许更改模式",
                DisplayAction.CreateSuperScreen => "启用独占超级屏（虚拟主屏及应用窗口迁移）",
                DisplayAction.CreateVirtualExtension => "启用虚拟扩展屏",
                _ => "目标模式不可用；请选择已支持的分辨率，或准备独立虚拟屏"
            };
            if (request.Policy == ResolutionPolicy.FollowViewport)
                action = "根据远控窗口实际渲染区域的物理像素自动跟随（目标模式需支持）";
            string dpi = request.DpiPercent == 0 ? "保持原系统 DPI" : $"目标 DPI：{request.DpiPercent}%";
            PlanText.Text = $"{action}\n{dpi}\n显示修改需授权，断开后恢复。";
            var actual = plan.Mode ?? display.Current;
            DrawGeometry(new((int)actual.Width, (int)actual.Height), display);
        }
        catch (Exception ex) { PlanText.Text = ex.Message; }
    }

    private void DrawGeometry(PixelSize pixels, Display display)
    {
        var dpi = VisualTreeHelper.GetDpi(Preview);
        var vp = new PixelSize((int)(Preview.ActualWidth * dpi.DpiScaleX),
            (int)(Preview.ActualHeight * dpi.DpiScaleY));
        if (!vp.Valid || !pixels.Valid) return;
        _transform = new ViewportTransform(pixels, pixels, vp, display.X, display.Y,
            (ViewScaleMode)Math.Max(0, ViewMode.SelectedIndex), Zoom.Value / 100, _pan);
        var rect = _transform.Content;
        Canvas.SetLeft(FrameOutline, rect.X / dpi.DpiScaleX);
        Canvas.SetTop(FrameOutline, rect.Y / dpi.DpiScaleY);
        FrameOutline.Width = rect.Width / dpi.DpiScaleX;
        FrameOutline.Height = rect.Height / dpi.DpiScaleY;
        GeometryText.Text = $"{pixels.Width}×{pixels.Height}  |  窗口物理像素 {vp.Width}×{vp.Height}  |  " +
            $"画面比例 {rect.Width / pixels.Width:P0}，拖动可平移超出窗口的内容。";
    }

    private void OnViewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_ready || (Keyboard.Modifiers & ModifierKeys.Control) == 0 ||
            Keyboard.FocusedElement is TextBox) return;
        if (e.Key is Key.D0 or Key.NumPad0)
        {
            ViewMode.SelectedIndex = (int)ViewScaleMode.Fit;
            Zoom.Value = 100;
        }
        else if (e.Key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract)
        {
            ViewMode.SelectedIndex = (int)ViewScaleMode.Custom;
            Zoom.Value = Math.Clamp(Zoom.Value + (e.Key is Key.OemPlus or Key.Add ? 25 : -25), 25, 400);
        }
        else return;
        e.Handled = true;
    }

    private void PanStart(object sender, MouseButtonEventArgs e)
    {
        _drag = e.GetPosition(Preview);
        Preview.CaptureMouse();
    }

    private void PanMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Preview);
        var dpi = VisualTreeHelper.GetDpi(Preview);
        if (_drag is Point previous && e.LeftButton == MouseButtonState.Pressed)
        {
            _pan = new(_pan.X + (p.X - previous.X) * dpi.DpiScaleX, _pan.Y + (p.Y - previous.Y) * dpi.DpiScaleY);
            _drag = p;
            RefreshPlan();
        }
        if (_transform?.TryMapToDesktop(new(p.X * dpi.DpiScaleX, p.Y * dpi.DpiScaleY), out var target) == true)
            SessionState.Text = $"显示方案预览 · 远端坐标 ({target.X}, {target.Y})；未发送输入。";
    }

    private void PanStop(object sender, MouseButtonEventArgs e)
    {
        _drag = null;
        Preview.ReleaseMouseCapture();
    }

    private async Task HeartbeatAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            do
            {
                try
                {
                    var rtt = await _session.PingAsync(_stop.Token);
                    ConnectionInfo.Text = $"{_session.Encryption}  ·  RTT {rtt.TotalMilliseconds:0.0} ms";
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    FilesButton.IsEnabled = false;
                    SessionState.Text = "连接已中断：" + ex.Message;
                    if (!await RecoverAsync()) break;
                }
            } while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task<bool> RecoverAsync()
    {
        var failed = _session;
        var desktop = _desktop;
        var preset = _lastPreset;
        if (desktop?.Stable == true) _resumeBudget = 4;
        if (_stop.IsCancellationRequested || !failed.CanResume || _resumeBudget <= 0 || desktop?.CanResume != true || preset is null)
        { await failed.DisposeAsync(); return false; }
        await failed.AbortAsync();
        if (_files is not null) { await _files.StopAsync(); _files = null; }
        await desktop.StopAsync(); desktop.Close();
        StartDesktopButton.IsEnabled = false;
        try
        {
            for (int attempt=0; _resumeBudget>0; attempt++)
            {
                _stop.Token.ThrowIfCancellationRequested();
                _resumeBudget--;
                SessionState.Text = $"网络中断，正在安全重连（剩余 {_resumeBudget} 次）...";
                await Task.Delay(TimeSpan.FromSeconds(attempt==0?1:attempt==1?2:4), _stop.Token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    var next = await _resume(failed, deadline.Token);
                    if (_stop.IsCancellationRequested) { await next.DisposeAsync(); return false; }
                    _session = next;
                    ApplyCapabilities();
                    UpdateDisplay();
                    if (ApplyPreset(preset)) StartDesktop(this, new RoutedEventArgs());
                    else SessionState.Text = "原显示器不可用，请重新选择。";
                    return true;
                }
                catch (AuthenticationException) { break; }
                catch (Exception ex) when (!_stop.IsCancellationRequested && ex is (IOException or SocketException or OperationCanceledException or TimeoutException)) { }
            }
            SessionState.Text = "自动重连未成功，请重新连接。";
            return false;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
    }

    private void StartDesktop(object sender, RoutedEventArgs e)
    {
        if (_desktop is not null || Selected is not { } display || !_session.Capabilities.DesktopStreaming) return;
        if (!uint.TryParse((StreamFps.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var fps) ||
            !uint.TryParse((StreamBitrate.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var bitrate)) return;
        DisplayRequest request;
        try { request = BuildRequest(); }
        catch (Exception ex) { PlanText.Text = ex.Message; return; }
        var width = request.Policy == ResolutionPolicy.FollowRemote ? display.Current.Width : checked((uint)request.Size.Width);
        var height = request.Policy == ResolutionPolicy.FollowRemote ? display.Current.Height : checked((uint)request.Size.Height);
        var window=new WindowInteropHelper(this).Handle;
        var codec=StreamCodec.SelectedIndex switch
        {
            2=>VideoCodec.HevcMain,
            3=>VideoCodec.Hevc444,
            4=>VideoCodec.HevcHdr10,
            0 when display.HevcMain&&NativeMedia.DecodeAvailable(width,height,VideoCodec.HevcMain,window)=>VideoCodec.HevcMain,
            _=>VideoCodec.H264Main
        };
        if (!VideoQuality.CanEncode(display,codec)||!NativeMedia.DecodeAvailable(width,height,codec,window))
        { PlanText.Text = "所选画质需要双端具备对应硬件与显示能力。请更换画质或显示模式。"; return; }
        var session = _session;
        var preset = new ControllerPreset(display.Id, fps, bitrate * 1_000_000, (int)codec, RequestControl.IsChecked == true,
            RequestClipboard.IsChecked == true, RequestAudio.IsChecked == true, (int)request.Policy,
            ApplyDpi.IsChecked == true && FollowLocalDpi.IsChecked == true, RequestScale.IsChecked == true,
            request.AllowSuperScreen, request.Size.Width, request.Size.Height, request.RefreshMilliHz, request.DpiPercent,
            ViewMode.SelectedIndex, Zoom.Value / 100);
        _lastPreset = preset;
        var desktop = new RemoteDesktopWindow(_session, display, fps, bitrate * 1_000_000,
            RequestControl.IsChecked == true, request, ApplyDpi.IsChecked == true && FollowLocalDpi.IsChecked == true,
            RequestClipboard.IsChecked == true, RequestAudio.IsChecked == true, codec, RequestScale.IsChecked == true);
        desktop.Ready += () =>
        {
            try { _preferences.RememberPreset(session.PeerId, preset); }
            catch (Exception ex) { SessionState.Text = "保存连接设置失败：" + ex.Message; }
        };
        desktop.SetViewPreferences(preset.ViewMode, preset.Zoom);
        _desktop = desktop;
        StartDesktopButton.IsEnabled = false;
        desktop.Closed += (_, _) => { _desktop = null; if (!_stop.IsCancellationRequested) StartDesktopButton.IsEnabled = true; };
        desktop.Show();
    }

    private void OpenFiles(object sender, RoutedEventArgs e)
    {
        if (!_session.FilesAvailable || _stop.IsCancellationRequested) return;
        _files ??= new FileTransferWindow(this, _session);
        if (!_files.IsVisible) _files.Show();
        _files.Activate();
    }
    private void Disconnect(object sender, RoutedEventArgs e) => Close();
    private async void OnClosed(object? sender, EventArgs e)
    {
        try { await StopAsync(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Connection shutdown: {0}", ex.GetType().Name); }
    }
    public Task StopAsync() => _stopTask ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        try
        {
            try { await _stop.CancelAsync(); }
            finally
            {
                try { if (_files is not null) await _files.StopAsync(); }
                finally
                {
                    try
                    {
                        if (_desktop is not null)
                        {
                            var desktop = _desktop;
                            try { await desktop.StopAsync(); }
                            finally { desktop.Close(); }
                        }
                    }
                    finally { if (_heartbeat is not null) await _heartbeat; }
                }
            }
        }
        finally
        {
            try { await _session.DisposeAsync(); }
            finally { _stop.Dispose(); }
        }
    }

    private sealed record DisplayChoice(Display Display)
    {
        public override string ToString() => $"{Display.Name} ({Display.Current.Width}×{Display.Current.Height})";
    }
}
