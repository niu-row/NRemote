using NRemote.Protocol;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using NRemote.Core;
using NRemote.Mac;

namespace NRemote.Mac.App;

internal sealed class NRemoteApplication : IDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trust;
    private readonly ApplicationPreferences _preferences;
    private readonly CancellationTokenSource _lifetime=new();
    private readonly SemaphoreSlim _operations=new(1,1);
    private readonly object _connectGate=new();
    private CancellationTokenSource? _connectAttempt;
    private readonly ConcurrentDictionary<long,TaskCompletionSource<int>> _approvals=new();
    private long _approvalId;
    private int _closing,_suspended;
    private readonly object _powerGate=new();
    private long _powerEpoch;
    private HostServer? _host;
    private DiscoveryService? _discovery;
    private Task? _discoverMonitor;
    private ControlSession? _control;
    private CancellationTokenSource? _controllerStop;
    private Task? _heartbeat;
    private ControllerPreset? _activePreset;
    private CancellationTokenSource? _reconnectStop;
    private int _resumeBudget;
    private RemoteViewer? _viewer;
    private Task? _viewerTask;
    private string? _hostPeer;
    private readonly MacFileInteraction _hostFiles=new(0);
    private readonly MacFileInteraction _controllerFiles=new(1);
    private readonly object _fileGate=new();
    private CancellationTokenSource? _fileStop;
    private Task? _fileTask;

    public NRemoteApplication(bool interactive)
    {
        var directory=MacPlatform.DataDirectory;
        _trust=new TrustStore(directory);
        _preferences=new ApplicationPreferences(directory);
        _identity=DeviceIdentity.LoadOrCreate(new KeychainIdentityStore(interactive,requireExisting:_trust.Snapshot().Length!=0));
    }

    internal void OnUi(int kind,nint text,long a,long b)
    {
        try
        {
            if(kind==8)
            {
                if(_approvals.TryRemove(a,out var completion))completion.TrySetResult(checked((int)b));
                return;
            }
            if(kind==14){MacFileInteraction.Complete(a,b!=0?Marshal.PtrToStringUTF8(text):null);return;}
            if(kind==15)
            {
                if(a==0)_host?.CancelFileTransfer();
                else lock(_fileGate)_fileStop?.Cancel();
                return;
            }
            if(kind==7)
            {
                if(Interlocked.Exchange(ref _closing,1)!=0)return;
                _lifetime.Cancel();
                CancelConnectAttempt();
                _controllerStop?.Cancel();
                _viewer?.Cancel();
                _=Task.Run(ShutdownAsync);return;
            }
            if(Volatile.Read(ref _closing)!=0)return;
            if(kind is 19 or 20){PowerChanged(kind==19);return;}
            string value=Marshal.PtrToStringUTF8(text)??"";
            if(kind==5){CancelConnectAttempt();_controllerStop?.Cancel();_viewer?.Cancel();}
            if(kind==4)
            {
                CancellationTokenSource attempt;
                lock(_connectGate)
                {
                    if(_connectAttempt is not null)return;
                    attempt=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    _connectAttempt=attempt;
                }
                _=Task.Run(()=>CommandAsync(kind,value,a,attempt));
                return;
            }
            _=Task.Run(()=>CommandAsync(kind,value,a));
        }
        catch(Exception ex){MacUi.Status(ex.Message);}
    }

    private void CancelConnectAttempt()
    {
        lock(_connectGate){_connectAttempt?.Cancel();_reconnectStop?.Cancel();}
    }

    private async Task CommandAsync(int kind,string value,long a,CancellationTokenSource? attempt=null)
    {
        await _operations.WaitAsync();
        try
        {
            if(_lifetime.IsCancellationRequested)return;
            attempt?.Token.ThrowIfCancellationRequested();
            if(Volatile.Read(ref _suspended)!=0&&kind is not (1 or 5 or 17))
                throw new InvalidOperationException("系统休眠恢复中，请稍后连接。");
            switch(kind)
            {
                case 1:
                    MacUi.Local(_identity.Name,string.Join(" · ",LanNetwork.Interfaces().Select(x=>x.Address.ToString()).Distinct()));
                    try
                    {
                        _discovery=new DiscoveryService(_identity,()=>_host?.CanAcceptConnections==true);
                        MacUi.Status(MacMedia.Available?"局域网发现已启动。主控与被控均可使用。":"局域网发现已启动。原生媒体组件未就绪。");
                    }
                    catch(System.Net.Sockets.SocketException ex){MacUi.Status("发现端口无法使用，仍可通过 IP 连接："+ex.Message);}
                    _discoverMonitor=MonitorDiscoveryAsync(_lifetime.Token);
                    if(MacDisplayGuardProtocol.RecoveryPending)
                        MacUi.Status("存在待恢复的显示记录，请在“本机显示与引擎”页恢复。");
                    else if(_preferences.HostEnabled&&Volatile.Read(ref _suspended)==0)StartHost();
                    break;
                case 2:if(a!=0)StartHost();else await StopHostAsync();break;
                case 3:if(_discovery is not null)await _discovery.ScanAsync(_lifetime.Token);break;
                case 4:await ConnectAsync(value,attempt!.Token);break;
                case 5:await StopControllerAsync();MacUi.Status("已断开主控连接。");break;
                case 6:StartViewer(value);break;
                case 9:await RevokeTrustAsync(value);break;
                case 10:MacUi.Engine();break;
                case 12:await RecoverDisplayAsync();break;
                case 13:StartFileTransfer(a!=0);break;
                case 16:await ManageAccessAsync(value);break;
                case 17:_host?.DisconnectCurrent();break;
            }
        }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested||attempt?.IsCancellationRequested==true||_controllerStop?.IsCancellationRequested==true)
        {
            if(kind==4&&!_lifetime.IsCancellationRequested)MacUi.Status("连接已取消。");
        }
        catch(Exception ex){MacUi.Status(ex.Message);}
        finally
        {
            if(attempt is not null)
            {
                lock(_connectGate)
                {
                    if(ReferenceEquals(_connectAttempt,attempt))_connectAttempt=null;
                    attempt.Dispose();
                }
                MacUi.Connecting(0);
            }
            _operations.Release();
        }
    }

    private async Task<int> ChooseAsync(Action<long> show,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id=Interlocked.Increment(ref _approvalId);
        var completion=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _approvals[id]=completion;
        using var registration=ct.Register(()=>
        {
            if(_approvals.TryRemove(id,out var pending))pending.TrySetCanceled(ct);
            MacUi.CancelApproval(id);
        });
        show(id);
        try{return await completion.Task.WaitAsync(ct);}
        finally{_approvals.TryRemove(id,out _);}
    }
    private async Task<bool> ApprovalAsync(string title,string message,string allow,CancellationToken ct)=>
        await ChooseAsync(id=>MacUi.Approve(id,title,message,allow,0),ct)==1;

    private async Task<ApprovalChoice> AccessApprovalAsync(string title,string message,CancellationToken ct)=>
        (ApprovalChoice)await ChooseAsync(id=>MacUi.Approve(id,title,message,"仅本次允许",1),ct);

    private async Task ManageAccessAsync(string id)
    {
        var device=_trust.Snapshot().FirstOrDefault(d=>d.Id.Equals(id,StringComparison.OrdinalIgnoreCase));
        if(device is null)return;
        var options=JsonSerializer.Serialize(DeviceAuthorization.Options.Select(x=>new {
            bit=(uint)x.Access,label=x.Label,enabled=(device.Access&x.Access)!=0
        }));
        var choice=await ChooseAsync(key=>MacUi.EditAccess(key,device.Name,options),_lifetime.Token);
        if(choice==0)return;
        var access=(DeviceAccess)(choice-1);
        if(DeviceAuthorization.Normalize(access)!=access)
            throw new InvalidOperationException("请同时允许连接及观看桌面；自动 DPI 跟随需要分辨率跟随。");
        _trust.SetAccess(id,access);
        MacUi.Trusted(_trust.Snapshot());
        MacUi.Status("设备长期授权已更新。");
    }

    private async Task RevokeTrustAsync(string id)
    {
        var selected=_trust.Snapshot().FirstOrDefault(d=>d.Id.Equals(id,StringComparison.OrdinalIgnoreCase));
        if(selected is null)return;
        if(!await ApprovalAsync("撤销设备信任",$"撤销 {selected.Name} 的配对记录？将终止该设备当前被控连接，后续需要重新配对。\n\n证书指纹：{selected.Id}","撤销信任",_lifetime.Token))return;
        _trust.Revoke(selected.Id);
        _preferences.ForgetPreset(selected.Id);
        if(_control?.PeerId.Equals(selected.Id,StringComparison.OrdinalIgnoreCase)==true)
            await StopControllerAsync();
        MacUi.Trusted(_trust.Snapshot());
        if(_discovery is not null)MacUi.Devices(_discovery.Snapshot(),_trust.Contains);
        MacUi.Status("已撤销所选设备信任。");
    }
    private static string PairingMessage(ConnectionApproval request)=>
        $"{request.PeerName} · {request.Address}\n\n配对码：{request.VerificationCode}\n"+
        (request.KnownDevice?"已配对设备。":"首次连接：请通过可信渠道与另一台电脑核对完整配对码。")+
        $"\n\n证书指纹：{request.PeerId}";

    private async Task<bool> ApproveOutgoingAsync(ConnectionApproval request,CancellationToken ct)=>
        _trust.Contains(request.PeerId)||await ApprovalAsync("核对设备配对码",PairingMessage(request),"确认配对并连接",ct);

    private async Task<bool> ApproveIncomingAsync(ConnectionApproval request,CancellationToken ct)
    {
        var revision=_trust.Revision(request.PeerId);
        if(_trust.Allows(request.PeerId,DeviceAccess.Connect))return true;
        if(request.Resuming)return false;
        var choice=await AccessApprovalAsync("批准安全连接",PairingMessage(request)+
            "\n\n仅本次允许不会创建长期授权，开启桌面仍需确认。"+DeviceAuthorization.PersistentDesktopNotice+"",ct);
        ct.ThrowIfCancellationRequested();
        return choice==ApprovalChoice.Once||choice==ApprovalChoice.Always&&
            _trust.Grant(request.PeerId,request.PeerName,DeviceAuthorization.All,revision);
    }

    private async Task<bool> ApproveDesktopAsync(DesktopPermissionRequest request,CancellationToken ct)
    {
        var required=DeviceAuthorization.Required(request);
        var revision=_trust.Revision(request.Peer.PeerId);
        if(_trust.Allows(request.Peer.PeerId,required))return true;
        if(request.Peer.Resuming)return false;
        var message=$"{request.Peer.PeerName} · {request.Peer.Address}\n"+
            $"共享 {request.Display.Name}，{request.Display.Current.Width}×{request.Display.Current.Height}\n{VideoQuality.Label(request.Codec)} · {VideoQuality.PixelFormat(request.Codec)}\n"+
            (request.RequestInput?"允许观看并操作键盘、鼠标。":"仅允许观看，不允许键鼠操作。")+
            (request.RequestClipboard?"\n允许对端手动读取、写入本机纯文本剪贴板（可能包含敏感内容）。":"\n不允许访问本机剪贴板。")+
            (request.RequestAudio?"\n同时共享系统声音（其他应用也可能被听到，不采集麦克风）。":"\n不共享系统声音。");
        if(request.Configuration is {Action:DisplayAction.ChangePhysicalMode,Mode:{ } mode})
            message+=$"\n临时切换真实显示模式：{mode.Width}×{mode.Height} / {mode.RefreshMillihz/1000.0:0.##} Hz；保持当前 Retina 缩放。";
        if(request.DynamicFollow)message+="\n同时授权会话内跟随尺寸调整；断开后由独立进程恢复原始模式，本地修改优先。";
        else if(request.Configuration?.Action==DisplayAction.ChangePhysicalMode)message+="\n断开后由独立进程恢复原始显示模式。";
        if(request.RequestScale)message+="\n允许会话内切换同一显示器的原生逻辑桌面（HiDPI），采集像素可能随之改变；断开后恢复原始模式，本地修改优先。";
        var choice=await AccessApprovalAsync("批准远程桌面",message+
            "\n本次尚未长期授权："+DeviceAuthorization.Describe(required&~_trust.Access(request.Peer.PeerId))+"\n"+DeviceAuthorization.PersistentDesktopNotice+"",ct);
        ct.ThrowIfCancellationRequested();
        return choice==ApprovalChoice.Once||choice==ApprovalChoice.Always&&
            _trust.Grant(request.Peer.PeerId,request.Peer.PeerName,DeviceAuthorization.AllDesktop,revision);
    }

    private async Task RecoverDisplayAsync()
    {
        if(!MacDisplayGuardProtocol.RecoveryPending){MacUi.Engine();return;}
        if(!await ApprovalAsync("恢复显示配置","结束当前被控会话并尝试恢复 NRemote 记录的原始显示模式。不会覆盖本地手动修改。","恢复",_lifetime.Token))return;
        await StopHostAsync();
        var result=await MacDisplayGuardClient.RecoverAsync();
        MacUi.Status(result.Ok?"显示恢复完成。":"显示恢复未完成："+result.Message);MacUi.Engine();
    }

    private void StartHost()
    {
        if(_host is not null)return;
        if(MacDisplayGuardProtocol.RecoveryPending)throw new InvalidOperationException("请先恢复显示配置。");
        var host=new HostServer(_identity,_trust,ApproveIncomingAsync,MacPlatform.Capabilities,
            desktopFactory:(request,peer,local,remote,ct)=>MacDesktopSession.StartAsync(request,peer,local,remote,ApproveDesktopAsync,ct), clipboard:new MacTextClipboard(), files:_hostFiles,
            allowFileRequests:peer=>!_trust.Allows(peer.PeerId,DeviceAccess.Connect)||_trust.Allows(peer.PeerId,DeviceAccess.FileRequests));
        host.StateChanged+=state=>
        {
            _hostPeer=state.PeerId;
            MacUi.Host(host.IsRunning?1:0,state.Status switch
            {
                "Listening"=>"等待局域网连接","AwaitingApproval"=>"等待授权",
                "Suspended"=>"系统休眠 · 暂停连接",
                "Connected"=>"已连接 · "+state.PeerName,"Viewing"=>"正在共享 · "+state.PeerName,
                "Controlling"=>"正在被控 · "+state.PeerName,"ListenerFailed"=>"被控监听失败",
                "DisplayRecoveryRequired"=>"需要本机恢复显示 · 请恢复后重新启用被控服务",
                _=>state.Status
            });
        };
        try
        {
            lock(_powerGate)
            {
                if(Volatile.Read(ref _suspended)!=0)throw new InvalidOperationException("系统休眠恢复中。");
                host.Start();_host=host;
            }
        }
        catch{_ = host.DisposeAsync();throw;}
        _preferences.SetHostEnabled(true);
        if(!MacPlatform.Permissions.HasFlag(MacPermissions.ScreenRecording))
            MacUi.Status("被控服务已启用；需在系统设置中授权屏幕录制后才能共享桌面。");
    }
    private async Task StopHostAsync(bool persist=true)
    {
        HostServer? host;
        lock(_powerGate){host=_host;_host=null;}
        if(host is not null)await host.DisposeAsync();
        if(persist)_preferences.SetHostEnabled(false);
        _hostPeer=null;
        MacUi.Host(0,"被控服务未启用");
    }
    private void PowerChanged(bool suspended)
    {
        long epoch;
        lock(_powerGate)
        {
            epoch=++_powerEpoch;
            if(suspended)
            {
                Volatile.Write(ref _suspended,1);
                _host?.SetSuspended(true);
            }
        }
        if(suspended)
        {
            CancelConnectAttempt();
            try{_controllerStop?.Cancel();}catch(ObjectDisposedException){}
            try{_viewer?.Cancel();}catch(ObjectDisposedException){}
        }
        _=Task.Run(()=>HandlePowerAsync(suspended,epoch));
    }

    private async Task HandlePowerAsync(bool suspended,long epoch)
    {
        try{await _operations.WaitAsync(_lifetime.Token);}
        catch(OperationCanceledException){return;}
        catch(ObjectDisposedException){return;}
        try
        {
            if(_lifetime.IsCancellationRequested)return;
            lock(_powerGate)if(epoch!=_powerEpoch)return;
            if(Volatile.Read(ref _suspended)!=0)await StopControllerAsync();
            if(suspended)return;
            lock(_powerGate)
            {
                if(epoch!=_powerEpoch)return;
                Volatile.Write(ref _suspended,0);
                _host?.SetSuspended(false);
            }
            if(_host is {IsRunning:false})await StopHostAsync(false);
            if(_host is null&&_preferences.HostEnabled&&!MacDisplayGuardProtocol.RecoveryPending&&Volatile.Read(ref _suspended)==0)
                StartHost();
            MacUi.Local(_identity.Name,string.Join(" · ",LanNetwork.Interfaces().Select(x=>x.Address.ToString()).Distinct()));
            if(_discovery is not null)await _discovery.ScanAsync(_lifetime.Token);
            MacUi.Status(MacDisplayGuardProtocol.RecoveryPending?"显示恢复待处理，请先恢复原显示配置。":"系统已唤醒，局域网发现已刷新；可重新连接。");
        }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested){}
        catch(Exception ex){if(!_lifetime.IsCancellationRequested)MacUi.Status("休眠恢复失败："+ex.Message);}
        finally{_operations.Release();}
    }

    private async Task MonitorDiscoveryAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                MacUi.Trusted(_trust.Snapshot());
                MacUi.Devices(_discovery?.Snapshot()??[],_trust.Contains);
            }
            while(await timer.WaitForNextTickAsync(ct));
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
    }

    private async Task ConnectAsync(string json,CancellationToken attempt)
    {
        if(_control is not null)return;
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        if(!IPAddress.TryParse(root.GetProperty("address").GetString(),out var address)||!LanNetwork.IsOnLink(address))
            throw new InvalidOperationException("请输入同一直连局域网的 IPv4 地址。");
        string? expected=root.GetProperty("id").GetString();
        if(string.IsNullOrWhiteSpace(expected))expected=null;
        bool quick=root.TryGetProperty("quick",out var q)&&q.GetBoolean();
        int port=root.GetProperty("port").GetInt32();
        if(port!=LanNetwork.ControlPort)throw new InvalidOperationException("无效控制端口。");
        _controllerStop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token,attempt);
        try
        {
            MacUi.Status("正在建立安全连接...");
            _resumeBudget=4;
            _control=await SessionClient.ConnectAsync(_identity,_trust,address,port,expected,ApproveOutgoingAsync,_controllerStop.Token);
            MacUi.Peer(_control,_preferences.Preset(_control.PeerId),quick);
            _heartbeat=HeartbeatAsync(_control,_controllerStop.Token);
        }
        catch
        {
            _controllerStop.Dispose();_controllerStop=null;throw;
        }
    }
    private async Task HeartbeatAsync(ControlSession control,CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                var latency=await control.PingAsync(ct);
                MacUi.Status($"{control.Encryption} · 控制往返 {latency.TotalMilliseconds:0.0} ms");
            }while(await timer.WaitForNextTickAsync(ct));
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            MacUi.Status("连接中断："+ex.Message);
            _=Task.Run(()=>HandleConnectionLossAsync(control));
        }
    }
    private async Task HandleConnectionLossAsync(ControlSession failed)
    {
        await _operations.WaitAsync();
        try
        {
            if(!ReferenceEquals(_control,failed))return;
            if(_viewer?.Stable==true)_resumeBudget=4;
            bool retry=Volatile.Read(ref _suspended)==0 && _resumeBudget>0 && _controllerStop?.IsCancellationRequested==false && failed.CanResume &&
                _trust.Contains(failed.PeerId) && _viewer is {UserClosed:false} &&
                (_viewerTask is {IsCompleted:false}||_viewer.RetryableFailure) && _activePreset is not null;
            var preset=_activePreset;
            using var reconnect=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            lock(_connectGate)_reconnectStop=reconnect;
            try
            {
                // A normal explicit Close invalidates the capability; a lost
                // transport instead aborts without sending a graceful Close.
                await StopControllerAsync(abort:retry);
                if(!retry)return;
                MacUi.Connecting(1);
                var ct=reconnect.Token;
                var address=IPAddress.Parse(failed.PeerAddress);
                for(int attempt=0;_resumeBudget>0;attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    _resumeBudget--;
                    MacUi.Status($"网络中断，正在安全重连（剩余 {_resumeBudget} 次）...");
                    await Task.Delay(TimeSpan.FromSeconds(attempt==0?1:attempt==1?2:4),ct);
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    try
                    {
                        var discovered=_discovery?.Snapshot().FirstOrDefault(d=>d.Id.Equals(failed.PeerId,StringComparison.OrdinalIgnoreCase));
                        if(discovered is not null)address=discovered.Address;
                        var session=await SessionClient.ResumeAsync(_identity,_trust,failed,address,LanNetwork.ControlPort,deadline.Token);
                        if(ct.IsCancellationRequested){await session.DisposeAsync();ct.ThrowIfCancellationRequested();}
                        _controllerStop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                        _control=session;
                        MacUi.Peer(session,preset,true,true);
                        _heartbeat=HeartbeatAsync(session,_controllerStop.Token);
                        return;
                    }
                    catch(System.Security.Authentication.AuthenticationException){break;}
                    catch(Exception ex) when(!ct.IsCancellationRequested&&ex is (IOException or System.Net.Sockets.SocketException or OperationCanceledException or TimeoutException)){}
                }
                MacUi.Status("自动重连未成功；请手动连接。");
            }
            catch(OperationCanceledException) when(reconnect.IsCancellationRequested){MacUi.Status("已取消重连。");}
            finally
            {
                lock(_connectGate)if(ReferenceEquals(_reconnectStop,reconnect))_reconnectStop=null;
                MacUi.Connecting(0);
            }
        }
        finally{_operations.Release();}
    }

    private void StartViewer(string json)
    {
        if(_control is null||_controllerStop is null)return;
        if(_viewerTask is {IsCompleted:false})throw new InvalidOperationException("已有远程桌面会话。");
        _viewer?.Dispose();
        using var doc=JsonDocument.Parse(json);
        var r=doc.RootElement;
        var session=_control;
        var preset=new ControllerPreset(r.GetProperty("display").GetString()!,r.GetProperty("fps").GetUInt32(),
            r.GetProperty("bitrate").GetUInt32(),r.GetProperty("codec").GetInt32(),r.GetProperty("input").GetBoolean(),
            r.GetProperty("clipboard").GetBoolean(),r.GetProperty("audio").GetBoolean(),r.GetProperty("policy").GetInt32(),
            r.GetProperty("dpi").GetBoolean(),r.GetProperty("scale").GetBoolean(),r.GetProperty("superScreen").GetBoolean());
        var viewer=new RemoteViewer(session,preset.DisplayId,preset.Fps,preset.Bitrate,preset.Input,(ResolutionPolicy)preset.Policy,
            preset.Dpi,preset.SuperScreen,_controllerStop.Token,preset.Clipboard,preset.Audio,(VideoCodec)preset.Codec,preset.Scale,
            ready:()=>{try{_preferences.RememberPreset(session.PeerId,preset);}catch(Exception ex){MacUi.Status("保存连接设置失败："+ex.Message);}});
        _activePreset=preset;
        _viewer=viewer;MacUi.Viewer(1);
        _viewerTask=Task.Run(async()=>
        {
            try{await viewer.RunAsync();}
            finally
            {
                MacUi.Viewer(0);
                if(viewer.RetryableFailure&&!viewer.UserClosed&&!_lifetime.IsCancellationRequested)
                    _=Task.Run(()=>HandleConnectionLossAsync(session));
            }
        });
    }
    private void StartFileTransfer(bool sending)
    {
        var session=_control;
        if(session?.FilesAvailable!=true||_controllerStop is null)
        {
            _controllerFiles.Report(new("",!sending,0,0,FileTransferPhase.Declined));return;
        }
        lock(_fileGate)
        {
            if(_fileStop is not null)return;
            var operation=CancellationTokenSource.CreateLinkedTokenSource(_controllerStop.Token);
            _fileStop=operation;
            _fileTask=Task.Run(()=>RunFileTransferAsync(session,sending,operation));
        }
    }
    private void ReportFileProgress(FileTransferProgress progress)
    {
        if(progress.Active)_controllerFiles.Report(progress);
    }
    private async Task RunFileTransferAsync(ControlSession session,bool sending,CancellationTokenSource operation)
    {
        var ct=operation.Token;
        string name="";long size=0;
        var phase=FileTransferPhase.Declined;
        _controllerFiles.Report(new("",!sending,0,0,FileTransferPhase.Waiting));
        try
        {
            FileTransferResult result;
            if(sending)
            {
                var path=await _controllerFiles.ChoosePathAsync(new(session.PeerName,session.PeerAddress,false,null),ct);
                if(path is null)return;
                result=await session.SendFileAsync(path,ReportFileProgress,ct);
            }
            else result=await session.ReceiveFileAsync(_controllerFiles.ChoosePathAsync,ReportFileProgress,ct);
            name=result.FileName;size=result.Bytes;phase=result.Accepted?FileTransferPhase.Completed:FileTransferPhase.Declined;
        }
        catch(OperationCanceledException){phase=FileTransferPhase.Cancelled;}
        catch(Exception){phase=FileTransferPhase.Failed;}
        finally
        {
            lock(_fileGate)
            {
                if(ReferenceEquals(_fileStop,operation))_fileStop=null;
                operation.Dispose();
            }
            _controllerFiles.Report(new(name,!sending,phase==FileTransferPhase.Completed?size:0,size,phase));
        }
    }
    private async Task StopControllerAsync(bool abort=false)
    {
        try
        {
            try{_controllerStop?.Cancel();}
            finally{_viewer?.Cancel();}
            try
            {
                if(abort&&_control is { } lost)await lost.AbortAsync();
            }
            finally
            {
                try{if(_fileTask is not null)await _fileTask;}
                finally
                {
                    _fileTask=null;
                    try{if(_viewerTask is not null)await _viewerTask;}
                    finally
                    {
                        _viewer?.Dispose();_viewer=null;_viewerTask=null;
                        if(_heartbeat is not null)await _heartbeat;
                    }
                }
            }
        }
        finally
        {
            _heartbeat=null;
            try{if(_control is { } control)await control.DisposeAsync();}
            finally
            {
                _control=null;_activePreset=null;
                _controllerStop?.Dispose();_controllerStop=null;
                MacUi.Peer(null);
            }
        }
    }
    private async Task ShutdownAsync()
    {
        await _operations.WaitAsync();
        try
        {
            try{await StopControllerAsync();}finally{await StopHostAsync(false);}
            if(_discoverMonitor is not null)await _discoverMonitor;
            if(_discovery is not null)await _discovery.DisposeAsync();
        }
        catch(Exception ex){Console.Error.WriteLine(ex.Message);}
        finally{_operations.Release();MacUi.Quit();}
    }
    public void Dispose()
    {
        _identity.Dispose();_lifetime.Dispose();_operations.Dispose();
    }
}
