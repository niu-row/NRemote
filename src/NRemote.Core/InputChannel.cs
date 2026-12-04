using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

// An exclusive, reliable input lane bound to the parent control session.
// The desktop gate protects native input and cursor access against disposal
// and generation changes, but is never held during network I/O.
internal sealed class InputChannelScope : IAsyncDisposable
{
    internal const int TokenBytes=32, MaxFrameBytes=4096;
    private readonly object _gate=new();
    private readonly string _peer;
    private readonly IPAddress _local,_remote;
    private readonly TrustStore _trust;
    private readonly long _revision;
    private readonly CancellationTokenSource _stop;
    private readonly Action _abortControl;
    private IHostDesktopSession? _desktop;
    private TaskCompletionSource? _done;
    private bool _closed,_failed;

    public InputChannelScope(string peer,IPAddress local,IPAddress remote,TrustStore trust,
        CancellationToken ct,Action abortControl,long revision)
    {
        _peer=peer;_local=local;_remote=remote;_trust=trust;_abortControl=abortControl;_revision=revision;
        _stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
    }
    public ByteString Token {get;}=ByteString.CopyFrom(RandomNumberGenerator.GetBytes(TokenBytes));
    public bool Failed {get{lock(_gate)return _failed;}}

    public void Attach(IHostDesktopSession desktop)
    {
        lock(_gate)
        {
            if(_closed||_failed||_stop.IsCancellationRequested)throw new IOException("Input channel ended.");
            _desktop=desktop.Offer.InputGranted?desktop:null;
        }
    }

    public void Detach(bool release)
    {
        lock(_gate)
        {
            var desktop=_desktop;_desktop=null;
            if(release&&desktop is not null&&desktop.IsHealthy)Release(desktop);
        }
    }

    private static void Release(IHostDesktopSession desktop)
    {
        var batch=new InputBatch{Generation=desktop.Offer.Generation};
        batch.Events.Add(new InputEvent{Kind=InputKind.InputReleaseAll});
        desktop.HandleInput(batch);
    }

    private IHostDesktopSession Authorized(uint generation)
    {
        _stop.Token.ThrowIfCancellationRequested();
        if(_closed||_failed||_desktop is not { } desktop||!desktop.Offer.InputGranted||
            generation!=desktop.Offer.Generation||!_trust.Contains(_peer)||_trust.Revision(_peer)!=_revision)
            throw new AuthenticationException("Input is not authorized for this media generation.");
        return desktop;
    }

    public CursorState ReadCursor(CursorQuery query)
    {
        lock(_gate)
        {
            var desktop=Authorized(query.Generation);
            if(!desktop.Offer.SeparateCursor)throw new AuthenticationException("Separate cursor is not authorized.");
            var cursor=desktop.ReadCursor(query.KnownShape);
            DesktopProtocol.ValidateCursor(cursor,desktop.Offer,query.KnownShape);
            return cursor;
        }
    }

    public async Task HandleAsync(TcpClient tcp,SslStream ssl,string identity,InputOpen open,CancellationToken stop)
    {
        TaskCompletionSource? done=null;
        CancellationTokenSource? linked=null;
        lock(_gate)
        {
            if(!_closed&&!_failed&&_done is null&&!_stop.IsCancellationRequested&&_desktop is not null&&
                identity.Equals(_peer,StringComparison.OrdinalIgnoreCase)&&_trust.Contains(_peer)&&_trust.Revision(_peer)==_revision&&
                ((IPEndPoint)tcp.Client.LocalEndPoint!).Address.Equals(_local)&&
                ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.Equals(_remote)&&
                open.Token.Length==TokenBytes&&CryptographicOperations.FixedTimeEquals(open.Token.Span,Token.Span))
            {
                linked=CancellationTokenSource.CreateLinkedTokenSource(stop,_stop.Token);
                done=_done=new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if(done is null)
        {
            await SecureHandshake.WriteDecisionAsync(ssl,false,stop).ConfigureAwait(false);
            return;
        }
        using(linked!)
        {
            var ct=linked!.Token;
            try
            {
                await SecureHandshake.WriteDecisionAsync(ssl,true,ct).ConfigureAwait(false);
                while(!ct.IsCancellationRequested)
                {
                    var request=await FrameCodec.ReadAsync(ssl,ct,MaxFrameBytes).ConfigureAwait(false);
                    if(request.PayloadCase!=Envelope.PayloadOneofCase.InputBatch)
                        throw new InvalidDataException("Unexpected input channel message.");
                    var batch=request.InputBatch;
                    DesktopProtocol.Validate(batch);
                    lock(_gate)Authorized(batch.Generation).HandleInput(batch);
                    await SecureHandshake.WriteDecisionAsync(ssl,true,ct).ConfigureAwait(false);
                }
            }
            catch(Exception ex) when(FileTransferWire.ExpectedFailure(ex)){}
            finally
            {
                bool abort=false;
                try
                {
                    lock(_gate)
                    {
                        // No second attachment with this token. A broken lane
                        // releases the lease's input immediately; the parent
                        // detects failure at its next request and tears down.
                        if(!_closed&&!_stop.IsCancellationRequested)
                        {
                            _failed=true;
                            if(_desktop is { } desktop)
                            {
                                try{Release(desktop);}
                                catch{abort=true;}
                            }
                        }
                    }
                    if(abort)_abortControl();
                }
                finally{done.TrySetResult();}
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock(_gate){_closed=true;_desktop=null;pending=_done?.Task;}
        try{await _stop.CancelAsync().ConfigureAwait(false);}
        finally
        {
            try{if(pending is not null)await pending.ConfigureAwait(false);}
            finally{_stop.Dispose();}
        }
    }
}

// A different gate and TCP/TLS stream from ordinary control requests.
// A transition holds the input gate across desktop start/resize/stop.
// The epoch prevents a queued event from being relabeled for new media.
internal sealed class InputChannelClient(
    DeviceIdentity identity,string peer,IPAddress local,IPEndPoint endpoint,ByteString token,
    CancellationToken parent,Action abortControl)
{
    private readonly SemaphoreSlim _gate=new(1,1);
    private TcpClient? _tcp;
    private SslStream? _ssl;
    private long _stamp;
    private int _aborted;
    private void EnsureOpen()=>ObjectDisposedException.ThrowIf(Volatile.Read(ref _aborted)!=0,this);

    public async Task<Transition> EnterTransitionAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            var previous=Volatile.Read(ref _stamp);
            // Advance the epoch even for a rejected resize. Old queued
            // operations must not be replayed across the transition.
            var epoch=unchecked((previous&~0xffffffffL)+(1L<<32));
            Volatile.Write(ref _stamp,epoch);
            return new(this,epoch,unchecked((uint)previous));
        }
        catch{_gate.Release();throw;}
    }

    public sealed class Transition(InputChannelClient owner,long epoch,uint generation):IDisposable
    {
        private uint _generation=generation;
        public async Task ActivateAsync(uint next,CancellationToken ct)
        {
            if(next!=0)await owner.OpenAsync(ct).ConfigureAwait(false);
            _generation=next;
        }
        public void Dispose()
        {
            Volatile.Write(ref owner._stamp,epoch|_generation);
            owner._gate.Release();
        }
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        EnsureOpen();
        if(_ssl is not null)return;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct,parent);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var tcp=new TcpClient(new IPEndPoint(local,0)){NoDelay=true};
        Volatile.Write(ref _tcp,tcp);
        EnsureOpen();
        await tcp.ConnectAsync(endpoint.Address,endpoint.Port,deadline.Token).ConfigureAwait(false);
        _ssl=await SecureHandshake.AuthenticateClientAsync(tcp,identity,peer,deadline.Token).ConfigureAwait(false);
        await FrameCodec.WriteAsync(_ssl,new Envelope{InputOpen=new InputOpen{Token=token}},deadline.Token).ConfigureAwait(false);
        if(!await SecureHandshake.ReadDecisionAsync(_ssl,deadline.Token).ConfigureAwait(false))
            throw new AuthenticationException("Dedicated input channel rejected.");
    }

    public async Task SendAsync(InputBatch batch,CancellationToken ct)
    {
        var stamp=Volatile.Read(ref _stamp);
        var generation=unchecked((uint)stamp);
        if(generation==0)throw new InvalidOperationException("Remote input is not authorized.");
        if(batch.Generation!=0&&batch.Generation!=generation)throw new InvalidDataException("Stale input generation.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct,parent);
        await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            if(stamp!=Volatile.Read(ref _stamp)||_ssl is null)
                throw new InvalidOperationException("Stale input generation.");
            var outgoing=batch.Clone();outgoing.Generation=generation;
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                await FrameCodec.WriteAsync(_ssl,new Envelope{InputBatch=outgoing},deadline.Token).ConfigureAwait(false);
                if(!await SecureHandshake.ReadDecisionAsync(_ssl,deadline.Token).ConfigureAwait(false))
                    throw new AuthenticationException("Remote input rejected.");
            }
            catch{Abort();abortControl();throw;}
        }
        finally{_gate.Release();}
    }

    public void Abort()
    {
        Interlocked.Exchange(ref _aborted,1);
        Volatile.Read(ref _tcp)?.Dispose();
    }

    public async Task CloseAsync()
    {
        Abort();
        await _gate.WaitAsync().ConfigureAwait(false);
        try{if(_ssl is not null)await _ssl.DisposeAsync().ConfigureAwait(false);}
        finally{_tcp?.Dispose();_gate.Release();}
    }
}
