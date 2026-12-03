#if !WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using NRemote.Core;
using NRemote.Mac;
using NRemote.Protocol;

internal sealed class MacProbeSession(IHostDesktopSession inner) : IHostDesktopSession
{
    private nint _window;
    private int _step;
    public DesktopOffer Offer=>inner.Offer;
    public bool IsHealthy=>inner.IsHealthy;
    public Task ApplyAnswerAsync(DesktopAnswer answer,CancellationToken ct)=>inner.ApplyAnswerAsync(answer,ct);
    public Task<DesktopOffer> ResizeAsync(DesktopResize request,CancellationToken ct)=>
        throw new InvalidOperationException("No display writes are permitted during Mac input verification.");
    public void HandleInput(InputBatch batch)
    {
        if(_step>=InputProbeScript.Count||!batch.Events.SequenceEqual(InputProbeScript.Batch(_step,Offer.Display).Events))
            throw new InvalidOperationException("Unexpected input in Mac probe.");
        if(_window==0)
        {
            var d=MacPlatform.Displays().Single(x=>x.WireId==Offer.Display.Id);
            if(!MacPlatform.Permissions.HasFlag(MacPermissions.Accessibility))
                throw new IOException("Mac probe lacks input permission.");
            var status=Open(d.Id,d.X,d.Y,d.Width,d.Height,out _window);
            if(status!=0){Console.Error.WriteLine($"Mac probe window preflight rejected ({status}).");throw new IOException("Mac probe preflight rejected.");}
        }
        var until=Stopwatch.StartNew();
        int preflight;
        while((preflight=Before(_window,_step))!=0)
        {
            // Allow the newly shown window to become key. Never send events
            // until it is frontmost, uncovered and the target is verified.
            if(_step!=0||until.Elapsed>TimeSpan.FromSeconds(2))
                {Console.Error.WriteLine($"Mac probe step {_step} preflight rejected ({preflight}).");throw new IOException("Mac probe lost its verified target; input aborted.");}
            Thread.Sleep(20);
        }
        inner.HandleInput(batch);
        WaitFor(_step);
        Console.WriteLine($"PASS Mac input step {_step}.");
        if(++_step==5)Console.WriteLine("PASS actual Mac pointer, click, wheel, F13 and explicit key release.");
    }
    private void WaitFor(int step)
    {
        var start=Stopwatch.StartNew();
        while(true)
        {
            var state=After(_window,step);
            if(state==1)return;
            if(state<0||start.Elapsed>TimeSpan.FromSeconds(2))
                throw new IOException($"Mac probe event {step} not observed in the isolated window ({state}).");
            Thread.Sleep(10);
        }
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            await inner.DisposeAsync();
            if(_step==InputProbeScript.Count)
            {
                WaitFor(6);
                Console.WriteLine("PASS actual Mac held F13 released on desktop stop.");
            }
        }
        finally{if(_window!=0){Close(_window);_window=0;}}
    }
    private const string Library="libNRemote.Mac.InputProbe.dylib";
    [DllImport(Library,EntryPoint="nr_probe_open")]private static extern int Open(uint display,int x,int y,uint width,uint height,out nint window);
    [DllImport(Library,EntryPoint="nr_probe_before")]private static extern int Before(nint window,int step);
    [DllImport(Library,EntryPoint="nr_probe_after")]private static extern int After(nint window,int step);
    [DllImport(Library,EntryPoint="nr_probe_close")]private static extern void Close(nint window);
}
#endif
