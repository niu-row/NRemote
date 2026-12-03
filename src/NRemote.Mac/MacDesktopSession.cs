using System.Diagnostics;
using System.Net;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Mac;

public sealed class MacDesktopSession : IHostDesktopSession
{
    private MacMedia? _media;
    private MacInput? _input;
    private readonly MacDisplayGuardClient? _guard;
    private readonly DesktopStart _approved;
    private readonly IPAddress _local, _remote;
    private bool _answered,_disposed;
    private long _lastResize;
    public DesktopOffer Offer {get;private set;}
    public bool IsHealthy => !_disposed && _media is not null && !_media.Stats().Failed &&
        (_guard?.Healthy??true) && MacPlatform.Permissions.HasFlag(MacPermissions.ScreenRecording) &&
        (_input is null || MacPlatform.Permissions.HasFlag(MacPermissions.Accessibility));

    private MacDesktopSession(MacMedia media,MacInput? input,DesktopOffer offer,MacDisplayGuardClient? guard,
        DesktopStart approved,IPAddress local,IPAddress remote)
    {
        _media=media;_input=input;Offer=offer;_guard=guard;
        _approved=approved.Clone();_local=local;_remote=remote;
    }

    private static MacDisplay ReadLeasedDisplay(MacDisplayGuardClient guard)
    {
        var state=guard.State;
        var display=MacPlatform.Displays().SingleOrDefault(d=>d.Id==state.Id);
        if(display.Width!=state.Width||display.Height!=state.Height||display.LogicalWidth!=state.LogicalWidth||
            display.LogicalHeight!=state.LogicalHeight||display.RefreshMillihz!=state.RefreshMillihz||
            display.X!=0||display.Y!=0||display.Primary==0)
            throw new InvalidOperationException("The leased macOS display is not available for capture.");
        return display;
    }

    private static (MacMedia Media,MacInput? Input,DesktopOffer Offer) OpenMedia(MacDisplay display,DesktopStart request,
        IPAddress local,IPAddress remote,bool configured,bool dynamic,uint generation,CancellationToken ct)
    {
        MacMedia? media=null;MacInput? input=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var info=new MacMediaInfo{Width=display.Width,Height=display.Height,
                Fps=Math.Min(request.Fps,Math.Max(1,display.RefreshMillihz/1000)),Bitrate=request.Bitrate,Audio=request.RequestAudio?1u:0u,Codec=(uint)request.Codec};
            media=MacMedia.Host(display,local,remote,info);
            if(request.RequestInput)input=new MacInput(display);
            var offer=new DesktopOffer{Accepted=true,Codec=request.Codec,Display=MacPlatform.Describe(display,configured),Width=info.Width,Height=info.Height,
                Fps=info.Fps,Bitrate=info.Bitrate,InputGranted=request.RequestInput,ClipboardGranted=request.RequestClipboard,AudioGranted=request.RequestAudio,
                Sdp=media.LocalDescription(),Generation=generation,ConfigurationApplied=configured,DynamicFollow=dynamic,ScaleGranted=request.RequestScale};
            DesktopProtocol.Validate(offer,request);ct.ThrowIfCancellationRequested();
            var result=(media,input,offer);media=null;input=null;return result;
        }
        finally{try{input?.Dispose();}finally{media?.Dispose();}}
    }

    public static async Task<IHostDesktopSession?> StartAsync(DesktopStart request,ConnectionApproval peer,
        IPAddress local,IPAddress remote,DesktopApprovalHandler approve,CancellationToken ct)
    {
        DesktopProtocol.Validate(request);
        if(!MacMedia.Available||!MacPlatform.Permissions.HasFlag(MacPermissions.ScreenRecording))
            throw new InvalidOperationException("Screen Recording permission or macOS media backend unavailable.");
        if(request.RequestAudio&&!MacMedia.AudioAvailable(true))throw new InvalidOperationException("System audio capture unavailable.");
        if(request.DisplayIntent is {DpiPercent:>0} || request.DisplayIntent?.Policy==DisplayResolutionPolicy.ResolutionVirtualExtension)
            throw new InvalidOperationException("macOS independent DPI and virtual display changes are not supported.");
        if(request.RequestInput&&!MacPlatform.Permissions.HasFlag(MacPermissions.Accessibility))
            throw new InvalidOperationException("Accessibility permission is required for remote input.");
        var display=MacPlatform.Displays().SingleOrDefault(d=>d.WireId==request.DisplayId);
        if(display.Width==0)throw new InvalidOperationException("Display is no longer active.");
        var protocol=MacPlatform.Describe(display);
        if(!MacMedia.EncodeAvailable(display,request.Codec))
            throw new InvalidOperationException("Requested hardware video profile unavailable.");
        if(request.RequestScale&&protocol.Scales.Count<2)throw new InvalidOperationException("Restorable native macOS scale modes unavailable.");
        var desired=DesktopProtocol.ToDisplayRequest(request,protocol);
        bool dynamic=request.DisplayIntent?.DynamicFollow==true;
        var plan=DisplayPlanner.Plan(protocol,desired,false,dynamic);
        if(plan.Action==DisplayAction.Unsupported)throw new InvalidOperationException(plan.Reason);
        MacDisplayLeaseSpec? spec=null;
        if(desired.Policy!=ResolutionPolicy.FollowRemote||request.RequestScale)
        {
            if(!protocol.CanChangeMode)throw new InvalidOperationException("Restorable macOS display changes are unavailable for this topology.");
            spec=MacDisplayGuardProtocol.Prepare(display,plan.Mode??throw new InvalidOperationException("Missing target mode."),dynamic||request.RequestScale);
        }
        if(!await approve(new(peer,protocol,request.RequestInput,request.Fps,request.Bitrate,plan,dynamic,false,request.RequestClipboard,request.RequestAudio,request.Codec,request.RequestScale),ct)
            .WaitAsync(ct).ConfigureAwait(false))return null;
        return await Task.Run(()=>
        {
            MacDisplayGuardClient? guard=null;
            try
            {
                ct.ThrowIfCancellationRequested();
                var actual=MacPlatform.Displays().SingleOrDefault(d=>d.Id==display.Id);
                if(actual.Width!=display.Width||actual.Height!=display.Height||actual.X!=display.X||actual.Y!=display.Y||
                    actual.LogicalWidth!=display.LogicalWidth||actual.LogicalHeight!=display.LogicalHeight||
                    actual.RefreshMillihz!=display.RefreshMillihz)
                    throw new InvalidOperationException("Display changed after approval.");
                if(spec is not null){guard=MacDisplayGuardClient.Open(spec,ct);actual=ReadLeasedDisplay(guard);}
                var (media,input,offer)=OpenMedia(actual,request,local,remote,guard is not null,dynamic,1,ct);
                var session=new MacDesktopSession(media,input,offer,guard,request,local,remote);
                guard=null;return (IHostDesktopSession)session;
            }
            finally{guard?.Dispose();}
        },ct).ConfigureAwait(false);
    }
    public Task ApplyAnswerAsync(DesktopAnswer answer,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(_answered||_media is null||answer.Generation!=Offer.Generation)throw new InvalidOperationException("Invalid media answer.");
        _media.SetRemoteDescription(answer.Sdp);_answered=true;return Task.CompletedTask;
    }
    public void HandleInput(InputBatch batch)
    {
        if(!_answered||_input is null||_media is null||!_media.Stats().Open||batch.Generation!=Offer.Generation)
            throw new InvalidOperationException("Remote input not ready or authorized.");
        _input.Send(batch);
    }
    public Task<DesktopOffer> ResizeAsync(DesktopResize request,CancellationToken ct)
    {
        var previous=Offer;
        var next=DesktopProtocol.ResizeRequest(_approved,previous,request);
        return Task.Run(()=>
        {
            ct.ThrowIfCancellationRequested();
            var guard=_guard??throw new InvalidOperationException("No macOS display lease.");
            if(!_answered||_media is null||!_media.Stats().Open)
                return new DesktopOffer{Accepted=false,Reason="Current media is not ready."};
            if(!request.SystemScale&&request.DpiPercent!=0)return new DesktopOffer{Accepted=false,Reason="Independent macOS DPI changes are unavailable."};
            if(_lastResize!=0&&Stopwatch.GetElapsedTime(_lastResize)<TimeSpan.FromSeconds(2))
                return new DesktopOffer{Accepted=false,Reason="Display changes are rate limited."};
            _lastResize=Stopwatch.GetTimestamp();
            var validation=guard.Resize(request.Mode,true,request.SystemScale?request.DpiPercent:0);
            if(!validation.Ok)return new DesktopOffer{Accepted=false,Reason=validation.Message};
            ct.ThrowIfCancellationRequested();
            // Stop capture and release input before mutating the display. Any
            // failure after this point closes the session and restores the lease.
            _answered=false;CloseMedia();
            var applied=guard.Resize(request.Mode,false,request.SystemScale?request.DpiPercent:0);
            if(!applied.Ok)throw new IOException("Display changed during resize: "+applied.Message);
            var actual=ReadLeasedDisplay(guard);
            var (media,input,offer)=OpenMedia(actual,next,_local,_remote,true,previous.DynamicFollow,checked(previous.Generation+1),ct);
            _media=media;_input=input;
            DesktopProtocol.ValidateResizeOffer(offer,next,previous);
            Offer=offer;return offer;
        },ct);
    }
    private void CloseMedia()
    {
        var input=_input;_input=null;var media=_media;_media=null;
        try{input?.Dispose();}finally{media?.Dispose();}
    }
    public async ValueTask DisposeAsync()
    {
        if(_disposed)return;_disposed=true;
        await Task.Run(()=>{try{CloseMedia();}finally{_guard?.Dispose();}}).ConfigureAwait(false);
    }
}
