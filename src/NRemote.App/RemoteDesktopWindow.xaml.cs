using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Interop;
using NRemote.Core;
using NRemote.Protocol;
using NRemote.Windows;

namespace NRemote.App;

public partial class RemoteDesktopWindow : Window
{
    private readonly ControlSession _session;
    private readonly DesktopStart _request;
    private readonly DisplayRequest? _configuration;
    private readonly bool _followLocalDpi;
    private bool _muted;
    private readonly ITextClipboard _clipboard;
    private Task? _clipboardTask;
    private string _clipboardNotice = "";
    private readonly VideoHost _video = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _inputScheduled;
    private readonly DispatcherTimer _followTimer = new() { Interval = TimeSpan.FromMilliseconds(850) };
    private readonly DispatcherTimer _chromeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Popup _chrome = new() { Placement = PlacementMode.Relative, StaysOpen = true };
    private long _chromeLastHover;
    private bool _systemScaleMenuOpen;
    private readonly List<InputEvent> _pending = [];
    private NativeMedia? _media;
    private DesktopOffer? _offer;
    private Task? _startTask, _sendTask, _stopTask, _resizeTask;
    private bool _switching;
    private bool _followPending, _manualScale;
    private uint? _manualDpi;
    private DisplayIntent? _lastAttempt;
    private string _followNotice = "";
    private bool _loaded, _closing, _allowClose, _panDragging, _fullscreen, _inputReady;
    private bool _mediaFailed;
    private long _readyAt;
    public event Action? Ready;
    public bool CanResume => !_closing && (_offer?.Accepted == true || _startTask is { IsCompleted:false });
    public bool Stable => _readyAt != 0 && Stopwatch.GetElapsedTime(_readyAt) >= TimeSpan.FromSeconds(30);
    public void SetViewPreferences(int mode, double zoom)
    {
        ViewMode.SelectedIndex = Math.Clamp(mode,0,4);
        Zoom.Value = Math.Clamp(double.IsFinite(zoom)?zoom*100:100,25,400);
    }

    private async void AbortLostMedia()
    {
        try { if (!_closing) await _session.AbortAsync(); }
        catch (Exception) { }
    }
    private WindowState _normalState;
    private PixelPoint _pan, _panLast;
    private MediaViewport _view;
    private long _statTime;
    private ulong _statFrames, _statBytes;

    public RemoteDesktopWindow(ControlSession session, Display display, uint fps, uint bitrate, bool requestInput,
        DisplayRequest? configuration = null, bool followLocalDpi = false, bool requestClipboard = false, bool requestAudio = false, VideoCodec codec = VideoCodec.H264Main, bool requestScale = false)
    {
        _session = session;
        _configuration = configuration; _followLocalDpi = followLocalDpi;
        _request = new DesktopStart { DisplayId = display.Id, Fps = fps, Bitrate = bitrate, RequestInput = requestInput, RequestClipboard = requestClipboard, RequestAudio = requestAudio, Codec = codec, RequestScale = requestScale };
        _clipboard = new WindowsTextClipboard(Dispatcher);
        InitializeComponent();
        _chrome.PlacementTarget = VideoGrid;
        _chromeTimer.Tick += (_, _) => UpdateFullscreenChrome();
        PeerText.Text = session.PeerName + " · " + display.Name;
        VideoGrid.Children.Add(_video);
        _video.Pointer += OnPointer;
        _video.Key += OnKey;
        _video.InputReleased += ReleaseInput;
        _statsTimer.Tick += (_, _) => UpdateStats();
        _followTimer.Tick += (_, _) =>
        {
            _followTimer.Stop();
            _resizeTask = FollowAsync();
        };
        LocationChanged += (_, _) => ScheduleFollow();
        DpiChanged += (_, _) => ScheduleFollow();
        StateChanged += (_, _) => ScheduleFollow();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += LocalDisplaySettingsChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        _startTask = StartAsync();
    }

    private async Task StartAsync()
    {
        NativeMedia? created = null;
        try
        {
            var hwnd = _video.NativeWindow;
            if (hwnd == 0) throw new InvalidOperationException("远控渲染窗口尚未创建。");
            if (_configuration is not null)
            {
                _request.DisplayIntent = BuildCurrentIntent();
                _lastAttempt = _request.DisplayIntent.Clone();
                DesktopProtocol.Validate(_request);
            }
            _offer = await _session.StartDesktopAsync(_request, async (offer, local, remote, ct) =>
            {
                return await Task.Run(() =>
                {
                    var view = NativeMedia.OpenView(hwnd, local, remote, offer);
                    try
                    {
                        if (offer.AudioGranted) view.SetMuted(_muted);
                        view.SetRemoteDescription(offer.Sdp);
                        var answer = new DesktopAnswer { Sdp = view.LocalDescription() };
                        ct.ThrowIfCancellationRequested();
                        created = view;
                        return answer;
                    }
                    catch { view.Dispose(); throw; }
                }, ct).ConfigureAwait(false);
            }, _lifetime.Token);
            if (!_offer.Accepted)
            {
                StatusText.Text = "被控端未启动桌面：" + _offer.Reason;
                return;
            }
            _media = created ?? throw new InvalidOperationException("媒体接收端未创建。");
            created = null;
            if (_closing) return;
            PeerText.Text = _session.PeerName + " · " + _offer.Display.Name +
                (_offer.VirtualDisplayUsed ? " · 超级屏" : "") +
                (_offer.ConfigurationApplied ? " · 显示配置租约" : "");
            ControlMode.IsEnabled = _offer.InputGranted;
            ControlMode.IsChecked = _offer.InputGranted;
            UpdateView();
            _statTime = Stopwatch.GetTimestamp();
            _statsTimer.Start();
            StatusText.Text = "正在建立 DTLS-SRTP 直连媒体通道...";
            ScheduleFollow();
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            if (!_closing) StatusText.Text = "远控连接失败：" + ex.Message;
        }
        finally { if (created is not null) await Task.Run(created.Dispose); }
    }

    private DisplayIntent BuildCurrentIntent()
    {
        var configuration = _configuration ?? throw new InvalidOperationException("未指定显示配置。");
        var local = WindowsDisplayCatalog.ForWindow(new WindowInteropHelper(this).Handle);
        if (configuration.Policy == ResolutionPolicy.FollowControllerDisplay)
        {
            if (local is null) throw new InvalidOperationException("无法读取当前主控显示器。");
            configuration = configuration with { Size = new((int)local.Current.Width, (int)local.Current.Height),
                RefreshMilliHz = (int)local.Current.RefreshMillihz };
        }
        else if (configuration.Policy == ResolutionPolicy.FollowViewport)
        {
            var size = _video.PhysicalSize();
            configuration = configuration with { Size = new(size.Width & ~1, size.Height & ~1),
                RefreshMilliHz = (int)(local?.Current.RefreshMillihz ?? 60000) };
        }
        if (_manualDpi is { } manualDpi)
            configuration = configuration with { DpiPercent = checked((int)manualDpi) };
        else if (_followLocalDpi && local is not null)
            configuration = configuration with { DpiPercent = (int)Math.Round(local.DpiX * 100.0 / 96.0) };
        var intent = DesktopProtocol.ToIntent(configuration);
        intent.DynamicFollow = configuration.Policy is ResolutionPolicy.FollowControllerDisplay or ResolutionPolicy.FollowViewport;
        intent.FollowDpi = intent.DynamicFollow && _followLocalDpi && _manualDpi is null && configuration.DpiPercent != 0;
        DesktopProtocol.ValidateIntent(intent);
        return intent;
    }

    private void LocalDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(ScheduleFollow);
    }

    private void ScheduleFollow()
    {
        if (!_loaded || _closing || _mediaFailed || _manualScale || _offer?.DynamicFollow != true) return;
        _followPending = true;
        if (_switching || WindowState == WindowState.Minimized || _media is null) return;
        _followTimer.Stop();
        _followTimer.Start();
    }

    private async Task FollowAsync(SystemScale? scale = null)
    {
        bool manual=scale is not null;
        if (_closing || _switching || _mediaFailed || _media is null || _offer is null ||
            (manual ? !_offer.ScaleGranted : !_offer.DynamicFollow || _manualScale) ||
            WindowState == WindowState.Minimized) return;
        NativeMedia? replacement = null;
        var old = _media;
        var previous = _offer;
        try
        {
            var stats = old.Stats();
            if (!stats.Open || stats.Processed == 0) return; // Retry when the first frame arrives.
            _followPending = false;
            DisplayIntent intent;
            try
            {
                if (scale is not null)
                {
                    if (!previous.Display.Scales.Contains(scale)) return;
                    intent=new DisplayIntent { Mode=scale.Mode.Clone(),DpiPercent=scale.DpiPercent };
                }
                else intent=BuildCurrentIntent();
            }
            catch (Exception ex) { _followNotice = " · 显示配置暂不可用：" + ex.Message; return; }
            if (intent.Mode is null || !manual && intent.Equals(_lastAttempt)) return;
            if (!manual) _lastAttempt = intent.Clone();
            if (previous.Width == intent.Mode.Width && previous.Height == intent.Mode.Height &&
                Math.Abs((long)previous.Display.Current.RefreshMillihz - intent.Mode.RefreshMillihz) <= 1000 &&
                (intent.DpiPercent == 0 || Math.Round(previous.Display.DpiX * 100.0 / 96.0) == intent.DpiPercent))
            {
                _followNotice = ""; return;
            }

            _switching = true;
            SystemScaleMenu.IsEnabled = false;
            ClipboardActions.IsEnabled = false;
            AudioMute.IsEnabled = false;
            _inputReady = false;
            _pending.Clear();
            ControlMode.IsEnabled = false;
            StatusText.Text = manual ? "正在调整被控系统缩放，重建加密视频通道..." : $"正在跟随分辨率 {intent.Mode.Width}×{intent.Mode.Height}，重建加密视频通道...";
            if (_sendTask is not null) await _sendTask;
            if (_clipboardTask is not null) await _clipboardTask;
            if (_mediaFailed || _closing) return;
            // Release prior-generation input before any topology or coordinate change.
            if (previous.InputGranted)
            {
                var release = new InputBatch();
                release.Events.Add(new InputEvent { Kind = InputKind.InputReleaseAll });
                await _session.SendInputAsync(release, _lifetime.Token);
            }
            var hwnd = _video.NativeWindow;
            var offer = await _session.ResizeDesktopAsync(intent.Mode, intent.DpiPercent,
                async (next, local, remote, ct) =>
                {
                    return await Task.Run(() =>
                    {
                        old.Dispose(); // The old DXGI swap chain must release this HWND first.
                        var view = NativeMedia.OpenView(hwnd, local, remote, next);
                        try
                        {
                            if (next.AudioGranted) view.SetMuted(_muted);
                            view.SetRemoteDescription(next.Sdp);
                            var answer = new DesktopAnswer { Sdp = view.LocalDescription() };
                            ct.ThrowIfCancellationRequested();
                            replacement = view;
                            return answer;
                        }
                        catch { view.Dispose(); throw; }
                    }, ct).ConfigureAwait(false);
                }, _lifetime.Token, systemScale: manual);
            if (!offer.Accepted)
            {
                _followNotice = " · 显示调整被拒绝：" + offer.Reason;
                return; // Host preflight refused the request; old media is still live.
            }
            _media = replacement ?? throw new InvalidOperationException("未创建新一代媒体接收端。");
            replacement = null;
            _offer = offer;
            _statTime = Stopwatch.GetTimestamp(); _statFrames = 0; _statBytes = 0;
            _pan = default;
            if (manual)
            {
                // Quartz HiDPI chooses a backing mode, so it must override
                // automatic resolution following. Windows DPI is independent.
                if (offer.Display.ScaleUsesModes)
                {
                    _manualScale=true;_followPending=false;_followTimer.Stop();
                }
                else { _manualDpi=scale!.DpiPercent; _lastAttempt=null; }
            }
            _followNotice = previous.DynamicFollow
                ? _manualScale ? " · 自动显示跟随已暂停" : _manualDpi is not null ? " · 手动系统比例，分辨率仍跟随" : ""
                : "";
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            _mediaFailed = true;
            _inputReady = false;
            _pending.Clear();
            if (!_closing) StatusText.Text = "显示重协商失败，会话已停止：" + ex.Message;
            if (ex is System.IO.IOException or System.Net.Sockets.SocketException or TimeoutException)
                await _session.AbortAsync();
            else await _session.DisposeAsync();
        }
        finally
        {
            if (replacement is not null) await Task.Run(replacement.Dispose);
            _switching = false;
            if (!_closing && !_mediaFailed)
            {
                ControlMode.IsEnabled = _offer?.InputGranted == true;
                UpdateView();
                ScheduleInput();
                if (_followPending) ScheduleFollow();
            }
        }
    }
    private void ViewChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        ReleaseInput();
        Zoom.IsEnabled = ViewMode.SelectedIndex == (int)ViewScaleMode.Custom;
        ZoomText.Text = $"{Zoom.Value:0}%";
        _pan = default;
        UpdateView();
    }

    private void ViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_loaded)
        {
            Dispatcher.BeginInvoke(UpdateView, DispatcherPriority.Background);
            ScheduleFollow();
        }
    }

    private void UpdateView()
    {
        if (_closing || _switching || _mediaFailed || _media is null || _offer is not { Accepted: true }) return;
        var frame = new PixelSize((int)_offer.Width, (int)_offer.Height);
        var viewport = _video.PhysicalSize();
        if (!frame.Valid || !viewport.Valid) { _view = default; return; }
        var transform = new ViewportTransform(frame, frame, viewport, _offer.Display.X, _offer.Display.Y,
            (ViewScaleMode)Math.Max(0, ViewMode.SelectedIndex), Zoom.Value / 100, _pan);
        _view = MediaViewport.Create(transform, frame, viewport);
        _media.SetViewport(_view);
    }

    private bool TryMap(int x, int y, out (int X, int Y) p)
    {
        p = default;
        return _offer is { Accepted: true } && _view.TryMap(x, y, _video.PhysicalSize(), _offer.Display, out p);
    }

    private bool CanControl => !_closing && !_switching && _inputReady && ControlMode.IsChecked == true && PanMode.IsChecked != true;

    private void OnPointer(VideoPointer pointer)
    {
        if (_closing || _media is null) return;
        if (PanMode.IsChecked == true)
        {
            if (pointer.Kind == PointerKind.Button && pointer.Code == 1)
            {
                _panDragging = pointer.Down;
                _panLast = new(pointer.X, pointer.Y);
            }
            else if (pointer.Kind == PointerKind.Move && _panDragging)
            {
                _pan = new(_pan.X + pointer.X - _panLast.X, _pan.Y + pointer.Y - _panLast.Y);
                _panLast = new(pointer.X, pointer.Y);
                UpdateView();
            }
            return;
        }
        if (!CanControl) return;
        if (TryMap(pointer.X, pointer.Y, out var p))
        {
            Queue(new InputEvent { Kind = InputKind.InputMove, X = p.X, Y = p.Y });
            if (pointer.Kind == PointerKind.Button)
                Queue(new InputEvent { Kind = InputKind.InputButton, Code = pointer.Code, Down = pointer.Down });
            else if (pointer.Kind == PointerKind.Wheel && pointer.Wheel != 0)
                Queue(new InputEvent { Kind = InputKind.InputWheel, Wheel = Math.Clamp(pointer.Wheel, -1200, 1200) });
        }
        else if (pointer.Kind == PointerKind.Button && !pointer.Down)
            Queue(new InputEvent { Kind = InputKind.InputButton, Code = pointer.Code, Down = false });
    }

    private void OnKey(VideoKey key)
    {
        if (!CanControl) return;
        Queue(new InputEvent { Kind = InputKind.InputKey, Code = key.ScanCode, Extended = key.Extended, Down = key.Down });
    }

    private void Queue(InputEvent input)
    {
        if (!CanControl) return;
        if (input.Kind == InputKind.InputMove && _pending.Count > 0 && _pending[^1].Kind == InputKind.InputMove)
            _pending[^1] = input;
        else if (_pending.Count < 256) _pending.Add(input);
        else
        {
            _pending.Clear();
            _pending.Add(new InputEvent { Kind = InputKind.InputReleaseAll });
            ControlMode.IsChecked = false;
            StatusText.Text = "输入队列过载，已停止键鼠控制。";
        }
        ScheduleInput();
    }

    private void ScheduleInput()
    {
        if (_inputScheduled || _closing || _switching || !_inputReady || _pending.Count == 0) return;
        _inputScheduled = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            _inputScheduled = false;
            PumpInput();
        }));
    }

    private void ReleaseInput()
    {
        _panDragging = false;
        if (!_inputReady || _offer?.InputGranted != true) return;
        _pending.Clear();
        _pending.Add(new InputEvent { Kind = InputKind.InputReleaseAll });
        ScheduleInput();
    }

    private void InputModeChanged(object sender, RoutedEventArgs e)
    {
        if (_loaded) ReleaseInput();
    }

    private void OnDeactivated(object? sender, EventArgs e) => ReleaseInput();

    private void PumpInput()
    {
        if (_closing || _switching || !_inputReady || _pending.Count == 0 || _sendTask is { IsCompleted: false }) return;
        var count = Math.Min(DesktopProtocol.MaxInputEvents, _pending.Count);
        var batch = new InputBatch();
        batch.Events.AddRange(_pending.Take(count));
        _pending.RemoveRange(0, count);
        _sendTask = SendAsync(batch);
    }

    private async Task SendAsync(InputBatch batch)
    {
        try { await _session.QueueInputAsync(batch, _lifetime.Token); }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            _inputReady = false; _pending.Clear(); ControlMode.IsEnabled = false; ControlMode.IsChecked = false;
            _mediaFailed = true;
            if (!_closing) StatusText.Text = "远程输入已停止：" + ex.Message;
            AbortLostMedia();
        }
        finally { ScheduleInput(); }
    }

    private void UpdateStats()
    {
        if (_media is null || _closing || _switching || _mediaFailed) return;
        try
        {
            var stats = _media.Stats();
            var audio = _offer?.AudioGranted == true ? _media.AudioStats() : default;
            SystemScaleMenu.IsEnabled = stats.Open && stats.Processed>0 && !stats.Failed && !_switching && !_closing && _offer?.ScaleGranted==true;
            SystemScaleMenu.Content = _offer is null ? "系统缩放" : "系统缩放 " + SystemScaling.Current(_offer.Display);
            AudioMute.IsEnabled = stats.Open && !stats.Failed && audio.Available;
            AudioMute.Content = _muted ? "取消静音" : "静音";
            ClipboardActions.IsEnabled = stats.Open && stats.Processed > 0 && _offer?.ClipboardGranted == true &&
                _clipboardTask is not { IsCompleted: false } && !_closing && !_switching && !stats.Failed;
            if (stats.Failed)
            {
                _inputReady = false;
                ControlMode.IsEnabled = false;
                _mediaFailed = true;
                StatusText.Text = $"媒体连接已停止：0x{stats.Error:X8}，正在检查重连。";
                AbortLostMedia();
                return;
            }
            if (stats.Open && stats.Processed > 0 && _readyAt == 0)
            { _readyAt = Stopwatch.GetTimestamp(); Ready?.Invoke(); }
            _inputReady = stats.Open && stats.Processed > 0 && _offer?.InputGranted == true;
            if (_followPending && !_followTimer.IsEnabled && stats.Open && stats.Processed > 0) ScheduleFollow();
            var elapsed = Stopwatch.GetElapsedTime(_statTime).TotalSeconds;
            var fps = elapsed > 0 ? (stats.Processed - _statFrames) / elapsed : 0;
            var mbps = elapsed > 0 ? (stats.Bytes - _statBytes) * 8 / elapsed / 1_000_000 : 0;
            _statTime = Stopwatch.GetTimestamp(); _statFrames = stats.Processed; _statBytes = stats.Bytes;
            StatusText.Text = stats.Open
                ? $"局域网 DTLS-SRTP · {_offer!.Width}×{_offer.Height} · {VideoQuality.Label(_offer.Codec)} · 渲染 {fps:0.0} FPS · {mbps:0.0} Mbps · 丢弃 {stats.Dropped} 帧 · " +
                  (CanControl ? "键鼠控制" : "观看模式") + _followNotice + _clipboardNotice + audio.Status
                : "正在建立加密媒体通道...";
        }
        catch (Exception ex)
        {
            _mediaFailed = true; _inputReady = false; ControlMode.IsEnabled = false; ClipboardActions.IsEnabled = false; SystemScaleMenu.IsEnabled=false;
            StatusText.Text = "媒体状态读取失败：" + ex.Message;
            AbortLostMedia();
        }
    }

    private void ToggleAudio(object sender, RoutedEventArgs e)
    {
        if (_media is null || _closing || _switching || _mediaFailed || _offer?.AudioGranted != true) return;
        try
        {
            _muted = !_muted; _media.SetMuted(_muted);
            AudioMute.Content = _muted ? "取消静音" : "静音";
        }
        catch (Exception) { AudioMute.IsEnabled = false; }
    }
    private void UpdateFullscreenChrome()
    {
        if (!_fullscreen || _closing || !VideoGrid.IsLoaded) return;
        bool menus = _systemScaleMenuOpen || ViewMode.IsDropDownOpen || ClipboardActions.ContextMenu?.IsOpen == true;
        var mouse = System.Windows.Forms.Control.MousePosition;
        Point p;
        try { p = VideoGrid.PointFromScreen(new Point(mouse.X, mouse.Y)); }
        catch (InvalidOperationException) { return; }
        bool horizontal = p.X >= 0 && p.X < VideoGrid.ActualWidth;
        bool edge = horizontal && p.Y >= -1 && p.Y <= 5;
        bool over = horizontal && p.Y >= -1 && p.Y <= ToolbarBar.Height + 8;
        bool pressed = System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None;
        if (IsActive && edge && !pressed || _chrome.IsOpen && (menus || over || pressed && IsActive))
        {
            _chromeLastHover = Stopwatch.GetTimestamp();
            if (!_chrome.IsOpen)
            {
                ReleaseInput();
                ToolbarBar.Width = VideoGrid.ActualWidth;
                _chrome.IsOpen = true;
            }
        }
        else if (_chrome.IsOpen && (!IsActive || Stopwatch.GetElapsedTime(_chromeLastHover) >= TimeSpan.FromMilliseconds(600)))
        {
            _chrome.IsOpen = false;
        }
    }

    private void ToggleFullscreen(object sender, RoutedEventArgs e)
    {
        ReleaseInput();
        if (!_fullscreen)
        {
            _normalState = WindowState;
            DesktopLayout.Children.Remove(ToolbarBar);
            _chrome.Child = ToolbarBar;
            StatusBar.Visibility = Visibility.Collapsed;
            _chromeLastHover = 0;
            _chromeTimer.Start();
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            _chromeTimer.Stop();
            _chrome.IsOpen = false;
            _chrome.Child = null;
            ToolbarBar.Width = double.NaN;
            DesktopLayout.Children.Insert(0, ToolbarBar);
            StatusBar.Visibility = Visibility.Visible;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _normalState;
        }
        _fullscreen = !_fullscreen;
        FullscreenButton.Content = _fullscreen ? "退出全屏" : "全屏";
    }

    private void Disconnect(object sender, RoutedEventArgs e) => Close();
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        await StopAsync();
        if (!_allowClose) { _allowClose = true; Close(); }
    }

    private void OpenSystemScaleMenu(object sender, RoutedEventArgs e)
    {
        if (!SystemScaleMenu.IsEnabled || _offer?.ScaleGranted!=true || _switching || _closing) return;
        var menu=new ContextMenu();
        menu.Items.Add(new MenuItem
        {
            Header=_offer.Display.ScaleUsesModes?"macOS 逻辑桌面（会切换原生采集模式）":"系统缩放（保持当前分辨率）",
            IsEnabled=false
        });
        foreach (var scale in _offer.Display.Scales)
        {
            var item=new MenuItem {Header=SystemScaling.Label(_offer.Display,scale),
                IsCheckable=true,IsChecked=SystemScaling.IsCurrent(_offer.Display,scale)};
            var selected=scale.Clone();
            item.Click+=(_,_)=>
            {
                if (_switching || _closing || _mediaFailed) return;
                _resizeTask=FollowAsync(selected);
            };
            menu.Items.Add(item);
        }
        if (_offer.DynamicFollow)menu.Items.Add(new MenuItem{Header=_offer.Display.ScaleUsesModes?"手动选择 HiDPI 后暂停本次分辨率跟随":"手动系统比例不影响自动分辨率跟随",IsEnabled=false});
        menu.PlacementTarget=SystemScaleMenu;
        menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;
        _systemScaleMenuOpen=true;
        menu.Closed+=(_,_)=>_systemScaleMenuOpen=false;
        menu.IsOpen=true;
    }

    private void OpenClipboardMenu(object sender, RoutedEventArgs e)
    {
        if (!ClipboardActions.IsEnabled) return;
        var menu = ClipboardActions.ContextMenu;
        menu.PlacementTarget = ClipboardActions;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }
    private void SendClipboard(object sender, RoutedEventArgs e) => BeginClipboardTransfer(true);
    private void ReceiveClipboard(object sender, RoutedEventArgs e) => BeginClipboardTransfer(false);
    private void BeginClipboardTransfer(bool send)
    {
        if (_closing || _switching || _mediaFailed || !ClipboardActions.IsEnabled || _offer?.ClipboardGranted != true ||
            _clipboardTask is { IsCompleted: false }) return;
        ClipboardActions.IsEnabled = false;
        ReleaseInput();
        PumpInput();
        _clipboardTask = TransferClipboardAsync(send);
    }
    private async Task TransferClipboardAsync(bool send)
    {
        try
        {
            if (_sendTask is not null) await _sendTask;
            if (_closing || _switching || _mediaFailed) return;
            // A prior input batch may have delayed the queued release.
            PumpInput();
            if (_sendTask is not null) await _sendTask;
            if (_closing || _switching || _mediaFailed) return;
            var ct = _lifetime.Token;
            var outgoing = send ? await _clipboard.ReadTextAsync(ct) : null;
            if (send && string.IsNullOrEmpty(outgoing))
            {
                _clipboardNotice = " · 本机没有纯文本";
                return;
            }
            var result = await _session.ExchangeClipboardAsync(outgoing, ct);
            if (!result.Accepted) { _clipboardNotice = " · 剪贴板操作未完成"; return; }
            if (!send) await _clipboard.WriteTextAsync(result.Text!, ct);
            _clipboardNotice = send ? " · 文本已发送" : " · 文本已接收";
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception) { if (!_closing) _clipboardNotice = " · 剪贴板不可用或文本超过 128 KiB"; }
    }

    public Task StopAsync() => _stopTask ??= StopCoreAsync();
    private async Task StopCoreAsync()
    {
        _closing = true; _chromeTimer.Stop(); _chrome.IsOpen = false; _statsTimer.Stop(); _followTimer.Stop();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= LocalDisplaySettingsChanged;
        await _lifetime.CancelAsync();
        if (_startTask is not null) await _startTask;
        if (_resizeTask is not null) await _resizeTask;
        if (_sendTask is not null) await _sendTask;
        if (_clipboardTask is not null) await _clipboardTask;
        // Host releases all input states when the authenticated desktop lease ends.
        try { await _session.StopDesktopAsync(); }
        catch (Exception) { /* A broken control stream is already disconnected. */ }
        if (_media is not null) { await Task.Run(_media.Dispose); _media = null; }
        _lifetime.Dispose();
    }
}
