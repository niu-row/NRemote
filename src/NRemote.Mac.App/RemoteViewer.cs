using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using NRemote.Core;
using NRemote.Mac;
using NRemote.Protocol;

namespace NRemote.Mac.App;

internal sealed class RemoteViewer : IDisposable
{
    private readonly ControlSession _session;
    private readonly DesktopStart _request;
    private readonly ResolutionPolicy _policy;
    private readonly bool _dpi,_super;
    private readonly Action? _ready;
    private bool _readyReported;
    private long _readyAt;
    public bool Stable => Interlocked.Read(ref _readyAt) is var time && time!=0 &&
        Stopwatch.GetElapsedTime(time)>=TimeSpan.FromSeconds(30);
    private int _userClosed,_retryableFailure;
    public bool UserClosed => Volatile.Read(ref _userClosed)!=0;
    public bool RetryableFailure => Volatile.Read(ref _retryableFailure)!=0;
    private readonly MacTextClipboard _clipboard=new();
    private bool _clipboardReady,_muted,_audioReady,_scaleReady,_manualScale;
    private uint? _manualDpi;
    private string _clipboardNotice="";
    private readonly CancellationTokenSource _stop;
    private readonly MacUi.VideoCallback _callback;
    private readonly object _eventGate=new();
    // Single pending wake-up, not one allocation or timer tick per mouse event.
    private readonly SemaphoreSlim _wake=new(0,1);
    private ulong _cursorShape;
    private long _lastCursor;
    private Task<CursorState?>? _cursorTask;
    private Task? _clipboardTask;
    private List<UiEvent> _events=new(256),_draining=new(256);
    private readonly record struct UiEvent(int Kind,int X,int Y,uint Code,int Value,MediaViewport Raster=default);
    private nint _view;
    private MacMedia? _media;
    private DesktopOffer? _offer;
    private ViewScaleMode _mode;
    private double _zoom=1;
    private PixelPoint _pan;
    private bool _dirty=true,_inputReady,_overflow,_followPending;
    private DisplayIntent? _lastAttempt;
    private long _lastLayout=Stopwatch.GetTimestamp(),_lastFollow,_lastStats;
    private ulong _previousFrames,_previousBytes;
    private string _notice="";
    private double _lastInputAckMs;
    private int _closing;

    public RemoteViewer(ControlSession session,string display,uint fps,uint bitrate,bool input,ResolutionPolicy policy,bool dpi,bool super,CancellationToken ct,bool requestClipboard=false,bool requestAudio=false,VideoCodec codec=VideoCodec.H264Main,bool requestScale=false,Action? ready=null)
    {
        _session=session;_request=new(){DisplayId=display,Fps=fps,Bitrate=bitrate,RequestInput=input,RequestClipboard=requestClipboard,RequestAudio=requestAudio,Codec=codec,RequestScale=requestScale,RequestSeparateCursor=input};
        if(policy is not (ResolutionPolicy.FollowRemote or ResolutionPolicy.FollowControllerDisplay or ResolutionPolicy.FollowViewport or ResolutionPolicy.VirtualExtension))
            throw new ArgumentOutOfRangeException(nameof(policy));
        _ready=ready;_policy=policy;_dpi=dpi;_super=super;_stop=CancellationTokenSource.CreateLinkedTokenSource(ct);_callback=OnEvent;
    }
    public void Cancel(){if(Interlocked.Exchange(ref _closing,1)==0)_stop.Cancel();}
    private void OnEvent(int kind,int x,int y,uint code,int value,nint raster)
    {
        try
        {
            if(kind==6){Interlocked.Exchange(ref _userClosed,1);Cancel();return;}
            if(_stop.IsCancellationRequested)return;
            lock(_eventGate)
            {
                if(kind==5)_events.RemoveAll(e=>e.Kind is >=1 and <=5);
                var item=new UiEvent(kind,x,y,code,value,raster==0?default:Marshal.PtrToStructure<MediaViewport>(raster));
                if((kind is 1 or 7)&&_events.Count>0&&_events[^1].Kind==kind)_events[^1]=item;
                else if(_events.Count<256)_events.Add(item);
                else{_events.Clear();_events.Add(new(5,0,0,0,0));_overflow=true;}
                if(_wake.CurrentCount==0)_wake.Release();
            }
        }
        catch{Cancel();}
    }
    private List<UiEvent> Drain()
    {
        lock(_eventGate)
        {
            _draining.Clear();
            (_events,_draining)=(_draining,_events);
            return _draining;
        }
    }
    private DisplayIntent BuildIntent()
    {
        var local=MacUi.VideoDisplay(_view);
        var size=_policy==ResolutionPolicy.FollowViewport?MacUi.VideoSize(_view):new PixelSize((int)local.Width,(int)local.Height);
        if(_policy==ResolutionPolicy.FollowViewport)size=new(size.Width&~1,size.Height&~1);
        var request=new DisplayRequest(_policy,size,
            (int)local.RefreshMillihz,_manualDpi is { } manual?checked((int)manual):_dpi?(int)Math.Round(local.Dpi*100.0/96.0):0,_super);
        var intent=DesktopProtocol.ToIntent(request);
        intent.DynamicFollow=_policy is ResolutionPolicy.FollowControllerDisplay or ResolutionPolicy.FollowViewport;intent.FollowDpi=intent.DynamicFollow&&_dpi&&_manualDpi is null;
        DesktopProtocol.ValidateIntent(intent);return intent;
    }
    private DesktopAnswer CreateAnswer(DesktopOffer offer,IPAddress local,IPAddress remote,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info=new MacMediaInfo{Width=offer.Width,Height=offer.Height,Fps=offer.Fps,Bitrate=offer.Bitrate,Audio=offer.AudioGranted?1u:0u,Codec=(uint)offer.Codec};
        var media=MacMedia.View(_view,local,remote,info);
        try
        {
            if(offer.AudioGranted)media.SetMuted(_muted);
            media.SetRemoteDescription(offer.Sdp);
            var answer=new DesktopAnswer{Sdp=media.LocalDescription()};
            ct.ThrowIfCancellationRequested();
            var size=MacUi.VideoSize(_view);
            if(size.Valid){
                var frame=new PixelSize((int)offer.Width,(int)offer.Height);
                var transform=new ViewportTransform(frame,frame,size,offer.Display.X,offer.Display.Y,_mode,_zoom,_pan);
                media.SetViewport(MediaViewport.Create(transform,frame,size));
            }
            _media=media;_dirty=true;return answer;
        }
        catch{media.Dispose();throw;}
    }
    public async Task RunAsync()
    {
        var ct=_stop.Token;
        try
        {
            if(!MacMedia.Available)throw new InvalidOperationException("本机原生媒体组件未就绪。");
            _view=MacUi.OpenVideo(_session.PeerName+" · NRemote",_callback);
            if(_view==0)throw new InvalidOperationException("无法创建 Metal 远控窗口。");
            if(_policy!=ResolutionPolicy.FollowRemote){_request.DisplayIntent=BuildIntent();_lastAttempt=_request.DisplayIntent.Clone();}
            _offer=await _session.StartDesktopAsync(_request,(offer,local,remote,token)=>
                Task.FromResult(CreateAnswer(offer,local,remote,token)),ct);
            if(!_offer.Accepted)throw new InvalidOperationException("被控端拒绝桌面："+_offer.Reason);
            if(_media is null)throw new InvalidOperationException("媒体接收端未创建。");
            MacUi.VideoScale(_view,_offer,false);
            _lastStats=Stopwatch.GetTimestamp();
            MacUi.VideoCursor(_view,null,_offer.SeparateCursor);
            long maintenance=0;
            while(!ct.IsCancellationRequested)
            {
                // Input always runs first. Frequent pointer events do not
                // multiply native status reads or opportunistic cursor RPCs.
                await ApplyEventsAsync(Drain(),ct);
                UpdateViewport();
                var now=Stopwatch.GetTimestamp();
                if(maintenance!=0&&Stopwatch.GetElapsedTime(maintenance,now)<TimeSpan.FromMilliseconds(16))
                {
                    await _wake.WaitAsync(TimeSpan.FromMilliseconds(16)-Stopwatch.GetElapsedTime(maintenance,now),ct);
                    continue;
                }
                maintenance=now;
                var stats=(_media??throw new IOException("Media receiver unavailable.")).Stats();
                if(stats.Failed)throw new IOException($"媒体连接已中止：{stats.Error}。");
                if(stats.Open&&stats.Processed>0&&!_readyReported){_readyReported=true;Interlocked.Exchange(ref _readyAt,Stopwatch.GetTimestamp());_ready?.Invoke();}
                if(stats.Open&&stats.Processed>0&&!_inputReady&&_offer.InputGranted)
                {
                    _inputReady=true;MacUi.VideoInput(_view,1);
                }
                bool clipboardReady=stats.Open&&stats.Processed>0&&_offer.ClipboardGranted;
                if(clipboardReady!=_clipboardReady)
                {
                    _clipboardReady=clipboardReady;MacUi.VideoClipboard(_view,clipboardReady?1u:0u);
                }
                var audio=_offer.AudioGranted?_media.AudioStats():default;
                bool audioReady=stats.Open&&audio.Available;
                if(audioReady!=_audioReady){_audioReady=audioReady;MacUi.VideoAudio(_view,audioReady?1u:0u,_muted?1u:0u);}
                bool scaleReady=stats.Open&&stats.Processed>0&&_offer.ScaleGranted;
                if(scaleReady!=_scaleReady){_scaleReady=scaleReady;MacUi.VideoScale(_view,_offer,scaleReady);}
                // Control RPCs run independently of the input loop. Only
                // harvest completed work here; never wait for cursor/clipboard
                // traffic before sending the next keyboard or mouse batch.
                if(_cursorTask is {IsCompleted:true} cursorTask)
                {
                    _cursorTask=null;
                    var cursor=await cursorTask;
                    if(cursor is not null&&cursor.Generation==_offer.Generation)
                    {
                        MacUi.VideoCursor(_view,cursor,true);_cursorShape=cursor.Shape;
                    }
                }
                if(_clipboardTask is {IsCompleted:true} clipboardTask)
                {
                    _clipboardTask=null;await clipboardTask;
                }
                var cursorAge=_lastCursor==0?TimeSpan.MaxValue:Stopwatch.GetElapsedTime(_lastCursor);
                if(_cursorTask is null&&_offer.SeparateCursor&&_inputReady&&cursorAge>=TimeSpan.FromMilliseconds(40))
                {
                    _lastCursor=Stopwatch.GetTimestamp();
                    _cursorTask=_session.ReadCursorAsync(_cursorShape);
                }
                if(_followPending&&!_manualScale&&_offer.DynamicFollow&&stats.Open&&stats.Processed>0&&
                    Stopwatch.GetElapsedTime(_lastLayout)>TimeSpan.FromMilliseconds(850)&&
                    (_lastFollow==0||Stopwatch.GetElapsedTime(_lastFollow)>TimeSpan.FromSeconds(2.5)))
                {
                    _followPending=false;
                    await FollowAsync(ct);
                    stats=(_media??throw new IOException("Media receiver unavailable.")).Stats();
                }
                if(Stopwatch.GetElapsedTime(_lastStats)>=TimeSpan.FromMilliseconds(500))
                {
                    var elapsed=Stopwatch.GetElapsedTime(_lastStats).TotalSeconds;
                    var fps=(stats.Processed-_previousFrames)/elapsed;
                    var mbps=(stats.Bytes-_previousBytes)*8/elapsed/1_000_000;
                    _previousFrames=stats.Processed;_previousBytes=stats.Bytes;_lastStats=Stopwatch.GetTimestamp();
                    var timing=_media!.Timing();
                    var pipeline=timing.ArrivalToPresent.Count==0?"":$" · 接收至呈现 {timing.ArrivalToPresent.MeanMs:0.0}ms";
                    if(_lastInputAckMs>0)pipeline+=$" · 输入确认 {_lastInputAckMs:0.0}ms";
                    MacUi.VideoStatus(_view,stats.Open?$"{(_offer.InputGranted?"键鼠已授权":"仅观看")} · {_offer.Width}×{_offer.Height} · {VideoQuality.Label(_offer.Codec)}{(_offer.SeparateCursor?" · 即时光标":"")} · {fps:0.0} FPS · {mbps:0.0} Mbps · 丢弃 {stats.Dropped} 帧"+pipeline+_notice+_clipboardNotice+audio.Status:"正在建立加密媒体通道...");
                }
                // Input wakes this loop immediately; only background maintenance
                // uses the 16 ms deadline. Preserve serialized TLS ordering.
                await _wake.WaitAsync(TimeSpan.FromMilliseconds(16),ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(ex is IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException)
                Interlocked.Exchange(ref _retryableFailure,1);
            MacUi.Status("远程桌面结束："+ex.Message);
        }
        finally
        {
            _inputReady=false;
            if(_view!=0){MacUi.VideoCursor(_view,null,false);MacUi.VideoInput(_view,0);MacUi.VideoClipboard(_view,0);MacUi.VideoAudio(_view,0,0);}
            // Join the bounded control RPCs before destroying their owner.
            // Closing only the viewer must not cancel a partial TLS message.
            try{if(_cursorTask is not null)await _cursorTask;}catch{}
            try{if(_clipboardTask is not null)await _clipboardTask;}catch{}
            _cursorTask=null;_clipboardTask=null;
            try{await _session.StopDesktopAsync();}catch(Exception){}
            _media?.Dispose();_media=null;
            if(_view!=0){MacUi.CloseVideo(_view);_view=0;}
        }
    }
    private void UpdateViewport()
    {
        if(!_dirty||_media is null||_offer is not {Accepted:true})return;
        var size=MacUi.VideoSize(_view);
        if(!size.Valid)return;
        _dirty=false;
        var frame=new PixelSize((int)_offer.Width,(int)_offer.Height);
        var transform=new ViewportTransform(frame,frame,size,_offer.Display.X,_offer.Display.Y,_mode,_zoom,_pan);
        _media.SetViewport(MediaViewport.Create(transform,frame,size));
    }
    private async Task ApplyEventsAsync(List<UiEvent> events,CancellationToken ct)
    {
        if(events.Count==0)return;
        var batch=new InputBatch();
        foreach(var e in events)
        {
            if(e.Kind==13)
            {
                if(_scaleReady&&_offer?.ScaleGranted==true&&e.Code==_offer.Generation&&e.Value>=0&&e.Value<_offer.Display.Scales.Count)
                {
                    if(batch.Events.Count>0)await SendInputAsync(batch,ct);
                    await FollowAsync(ct,_offer.Display.Scales[e.Value].Clone());
                    return; // Do not send prior-generation queued events.
                }
                continue;
            }
            if(e.Kind==12)
            {
                if(_audioReady&&_media is not null){_muted=e.Value!=0;_media.SetMuted(_muted);}
                continue;
            }
            if(e.Kind==11)
            {
                if(batch.Events.Count>0){await SendInputAsync(batch,ct);batch=new();}
                if(_clipboardReady&&_clipboardTask is null)_clipboardTask=TransferClipboardAsync(e.Value!=0,CancellationToken.None);
                continue;
            }
            if(e.Kind==7){_dirty=true;_followPending=true;_lastLayout=Stopwatch.GetTimestamp();continue;}
            if(e.Kind==8&&e.Value is >=0 and <=4){_mode=(ViewScaleMode)e.Value;_pan=default;_dirty=true;continue;}
            if(e.Kind==9){_zoom=Math.Clamp(e.Value/100.0,.25,4);_pan=default;_dirty=true;continue;}
            if(e.Kind==10){_pan=new(_pan.X+e.X,_pan.Y+e.Y);_dirty=true;continue;}
            if(!_inputReady)continue;
            if(e.Kind==5){batch.Events.Clear();batch.Events.Add(new InputEvent{Kind=InputKind.InputReleaseAll});}
            else if(e.Kind==4&&e.Code is >0 and <256)
                batch.Events.Add(new InputEvent{Kind=InputKind.InputKey,Code=e.Code&127,Extended=(e.Code&128)!=0,Down=e.Value!=0});
            else if(e.Kind is >=1 and <=3)
            {
                InputEvent? action=e.Kind switch
                {
                    2=>new InputEvent{Kind=InputKind.InputButton,Code=e.Code,Down=e.Value!=0},
                    3 when e.Value!=0=>new InputEvent{Kind=InputKind.InputWheel,Wheel=Math.Clamp(e.Value,-1200,1200)},
                    _=>null
                };
                if(_offer is {Accepted:true} && e.Raster.FrameWidth==_offer.Width && e.Raster.FrameHeight==_offer.Height)
                    e.Raster.AppendPointer(batch,e.X,e.Y,new((int)e.Raster.Width,(int)e.Raster.Height),_offer.Display,action);
                else if(action is {Kind:InputKind.InputButton,Down:false})batch.Events.Add(action);
            }
            if(batch.Events.Count>=DesktopProtocol.MaxInputEvents-1)
            {await SendInputAsync(batch,ct);batch=new();}
        }
        bool overflow;
        lock(_eventGate){overflow=_overflow;_overflow=false;}
        if(overflow&&_inputReady)
        {
            batch.Events.Clear();batch.Events.Add(new InputEvent{Kind=InputKind.InputReleaseAll});
            _inputReady=false;MacUi.VideoInput(_view,0);throw new IOException("输入队列过载，已停止桌面以释放输入状态。");
        }
        if(batch.Events.Count>0)await SendInputAsync(batch,ct);
    }
    private async Task SendInputAsync(InputBatch batch,CancellationToken ct)
    {
        var start=Stopwatch.GetTimestamp();
        await _session.SendInputAsync(batch,ct);
        _lastInputAckMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    private async Task TransferClipboardAsync(bool send,CancellationToken ct)
    {
        try
        {
            string? outgoing=send?await _clipboard.ReadTextAsync(ct):null;
            if(send&&string.IsNullOrEmpty(outgoing)){_clipboardNotice=" · 本机没有纯文本";return;}
            var result=await _session.ExchangeClipboardAsync(outgoing,ct);
            if(!result.Accepted){_clipboardNotice=" · 剪贴板操作未完成";return;}
            if(!send)await _clipboard.WriteTextAsync(result.Text!,ct);
            _clipboardNotice=send?" · 文本已发送":" · 文本已接收";
        }
        catch(Exception ex) when(ex is InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _clipboardNotice=" · 剪贴板不可用或文本超过限制";
        }
    }
    private async Task FollowAsync(CancellationToken ct,SystemScale? scale=null)
    {
        bool manual=scale is not null;
        _lastFollow=Stopwatch.GetTimestamp();
        DisplayIntent intent;
        try
        {
            if(scale is not null)
            {
                if(_offer?.ScaleGranted!=true||!_offer.Display.Scales.Contains(scale))return;
                intent=new(){Mode=scale.Mode.Clone(),DpiPercent=scale.DpiPercent};
            }
            else
            {
                if(_manualScale||_offer?.DynamicFollow!=true)return;
                intent=BuildIntent();
            }
        }
        catch(Exception ex){_notice=" · 显示配置暂不可用："+ex.Message;_followPending=!manual;return;}
        if(!manual&&intent.Equals(_lastAttempt))return;
        if(!manual)_lastAttempt=intent;
        if(_offer!.Width==intent.Mode.Width&&_offer.Height==intent.Mode.Height&&
            Math.Abs((long)_offer.Display.Current.RefreshMillihz-intent.Mode.RefreshMillihz)<=1000&&
            (intent.DpiPercent==0||Math.Round(_offer.Display.DpiX*100.0/96.0)==intent.DpiPercent))return;
        _inputReady=false;MacUi.VideoCursor(_view,null,false);MacUi.VideoInput(_view,0);
        _clipboardReady=false;MacUi.VideoClipboard(_view,0);
        _audioReady=false;MacUi.VideoAudio(_view,0,_muted?1u:0u);
        _scaleReady=false;MacUi.VideoScale(_view,_offer,false);
        lock(_eventGate)_events.Clear();
        if(_offer.InputGranted)
        {
            var release=new InputBatch();release.Events.Add(new InputEvent{Kind=InputKind.InputReleaseAll});
            await _session.SendInputAsync(release,ct);
        }
        if(_cursorTask is { } cursorTask){_cursorTask=null;await cursorTask;}
        if(_clipboardTask is { } clipboardTask){_clipboardTask=null;await clipboardTask;}
        MacUi.VideoStatus(_view,manual?"正在调整被控系统缩放...":$"正在跟随 {intent.Mode.Width}×{intent.Mode.Height}...");
        var resized=await _session.ResizeDesktopAsync(intent.Mode,intent.DpiPercent,(offer,local,remote,token)=>
        {
            _media?.Dispose();_media=null;
            return Task.FromResult(CreateAnswer(offer,local,remote,token));
        },ct,systemScale:manual);
        if(!resized.Accepted){_cursorShape=0;_lastCursor=0;_notice=" · 显示调整被拒绝："+resized.Reason;_dirty=true;_followPending=true;return;}
        if(manual)
        {
            if(resized.Display.ScaleUsesModes)_manualScale=true;
            else{_manualDpi=scale!.DpiPercent;_lastAttempt=null;}
        }
        _offer=resized;_cursorShape=0;_lastCursor=0;_lastInputAckMs=0;MacUi.VideoCursor(_view,null,_offer.SeparateCursor);_dirty=true;_followPending=true;_lastLayout=Stopwatch.GetTimestamp();_pan=default;_previousFrames=_previousBytes=0;_lastStats=Stopwatch.GetTimestamp();
        _notice=resized.DynamicFollow?(_manualScale?" · 自动显示跟随已暂停":_manualDpi is not null?" · 手动系统比例，分辨率仍跟随":""):"";
        MacUi.VideoScale(_view,_offer,false);
        lock(_eventGate)_events.Clear();
    }
    public void Dispose(){Cancel();_stop.Dispose();_wake.Dispose();GC.KeepAlive(_callback);}
}
