using NRemote.Mac;
using NRemote.Mac.App;

if(!OperatingSystem.IsMacOSVersionAtLeast(13))
{
    Console.Error.WriteLine("NRemote for macOS requires macOS 13 or later.");return 1;
}
if(args is ["--display-guard"])return MacDisplayGuardHost.Run(false);
if(args is ["--recover-display"])return MacDisplayGuardHost.Run(true);
if(args is ["--display-preflight"])
{
    try
    {
        var display=MacPlatform.Displays().Single();
        var description=MacPlatform.Describe(display);
        var alternate=description.Modes.FirstOrDefault(x=>x.Width!=display.Width||x.Height!=display.Height)
            ??throw new InvalidOperationException("No alternate restorable mode.");
        var plan=MacDisplayGuardProtocol.Prepare(display,alternate,false);
        var reply=MacDisplayGuardClient.DryRun(plan);
        // Validate one native layout that changes logical size and, when
        // offered, one that preserves the backing pixels but changes DPI.
        var alternatives=description.Scales.Where(s=>!NRemote.Core.SystemScaling.IsCurrent(description,s)).ToArray();
        var layout=alternatives.FirstOrDefault(s=>!s.Mode.Equals(description.Current));
        var samePixels=alternatives.FirstOrDefault(s=>s.Mode.Equals(description.Current));
        foreach(var scale in new[]{layout,samePixels}.OfType<NRemote.Protocol.SystemScale>())
        {
            var scalePlan=MacDisplayGuardProtocol.Prepare(display,scale.Mode,true,scale.DpiPercent);
            var scaleReply=MacDisplayGuardClient.DryRun(scalePlan);
            if(!scaleReply.Ok||scalePlan.Target.LogicalWidth!=scale.LogicalWidth||scalePlan.Target.LogicalHeight!=scale.LogicalHeight)
                throw new InvalidOperationException("Native scaling preflight failed: "+scaleReply.Message);
            Console.WriteLine($"PASS native system scale preflight: logical {scale.LogicalWidth}x{scale.LogicalHeight}, backing {scale.Mode.Width}x{scale.Mode.Height}, {scale.DpiPercent}%; no display change.");
        }
        Console.WriteLine($"Advertised native scale choices: {description.Scales.Count}");
        var current=MacPlatform.Displays().Single();
        if(!reply.Ok||current.Width!=display.Width||current.Height!=display.Height||
            current.LogicalWidth!=display.LogicalWidth||current.LogicalHeight!=display.LogicalHeight||
            !MacDisplayGuardProtocol.Prepare(current,current.Current,false).Before.Same(plan.Before)||
            MacDisplayGuardProtocol.RecoveryPending)throw new InvalidOperationException("Display dry run failed: "+reply.Message);
        Console.WriteLine($"PASS Quartz mode {plan.Before.Width}x{plan.Before.Height} (ID {plan.Before.ModeId}) -> {plan.Target.Width}x{plan.Target.Height} (ID {plan.Target.ModeId}), independent guard validated; no display change.");
        return 0;
    }
    catch(Exception ex){Console.Error.WriteLine(ex.Message);return 1;}
}
if(args is ["--inspect"])
{
    Console.WriteLine($"Media backend available: {MacMedia.Available}; permissions: {MacPlatform.Permissions}");
    foreach(var d in MacPlatform.Displays())
        Console.WriteLine($"{d.WireId} {d.Name}: {d.Width}x{d.Height}, {d.RefreshMillihz/1000.0:0.##} Hz, scale={d.Dpi/96.0:0.##}, logical={d.LogicalWidth}x{d.LogicalHeight}, modes={MacPlatform.Describe(d).Modes.Count}");
    return 0;
}
try
{
    using var app=new NRemoteApplication();
    return app.Run();
}
catch(Exception ex){Console.Error.WriteLine(ex.Message);return 1;}
