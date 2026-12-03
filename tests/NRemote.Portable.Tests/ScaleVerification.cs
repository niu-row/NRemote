using NRemote.Core;
using NRemote.Protocol;

internal static class ScaleVerification
{
    private static void Check(bool ok,string message){if(!ok)throw new InvalidOperationException(message);}
    private static void Reject(Action action)
    {
        try{action();}catch(InvalidDataException){return;}
        throw new InvalidOperationException("Invalid scale change accepted.");
    }
    private static SystemScale Option(uint w,uint h,uint dpi) => new()
    {
        Mode=new(){Width=w,Height=h,RefreshMillihz=60000},DpiPercent=dpi,
        LogicalWidth=(uint)Math.Round(w*100.0/dpi),LogicalHeight=(uint)Math.Round(h*100.0/dpi)
    };
    private static Display Display(bool quartz)
    {
        var current=Option(2880,1800,200);
        var d=new Display{Id="display",Name="Test display",Current=current.Mode.Clone(),DpiX=192,DpiY=192,
            ScaleUsesModes=quartz,CanChangeMode=true,CanChangeDpi=!quartz};
        d.Scales.Add(current);
        d.Scales.Add(quartz?Option(2560,1600,200):Option(2880,1800,150));
        return d;
    }
    public static void Run()
    {
        foreach(bool quartz in new[]{false,true})
        {
            var d=Display(quartz);
            var approved=new DesktopStart{DisplayId=d.Id,Fps=60,Bitrate=30000000,RequestScale=true};
            var active=new DesktopOffer{Accepted=true,Display=d,Width=d.Current.Width,Height=d.Current.Height,
                Fps=60,Bitrate=30000000,Sdp="v=0\r\n",ConfigurationApplied=true,ScaleGranted=true,Generation=1};
            DesktopProtocol.Validate(approved);
            DesktopProtocol.Validate(active,approved);
            var choice=d.Scales[1];
            var resize=new DesktopResize{Mode=choice.Mode.Clone(),DpiPercent=choice.DpiPercent,Generation=1,SystemScale=true};
            var next=DesktopProtocol.ResizeRequest(approved,active,resize);
            Check(!next.DisplayIntent.DynamicFollow&&next.DisplayIntent.Mode.Equals(choice.Mode),"Scale change granted resolution follow.");
            var offer=active.Clone();offer.Generation=2;offer.Width=choice.Mode.Width;offer.Height=choice.Mode.Height;
            offer.Display.Current=choice.Mode.Clone();
            offer.Display.DpiX=offer.Display.DpiY=(uint)(choice.DpiPercent*96/100);
            DesktopProtocol.ValidateResizeOffer(offer,next,active);
            Check(SystemScaling.IsCurrent(offer.Display,choice),"Current scale label mismatches negotiated layout.");
            var wrong=resize.Clone();wrong.Generation=0;
            Reject(()=>DesktopProtocol.ResizeRequest(approved,active,wrong));
            wrong=resize.Clone();wrong.Mode.RefreshMillihz=120000;
            Reject(()=>DesktopProtocol.ResizeRequest(approved,active,wrong));
            wrong=resize.Clone();wrong.DpiPercent=125;
            Reject(()=>DesktopProtocol.ResizeRequest(approved,active,wrong));
            wrong=resize.Clone();wrong.SystemScale=false;
            Reject(()=>DesktopProtocol.ResizeRequest(approved,active,wrong));
            var denied=approved.Clone();denied.RequestScale=false;
            Reject(()=>DesktopProtocol.ResizeRequest(denied,active,resize));
            var wrongOffer=offer.Clone();wrongOffer.InputGranted=true;
            Reject(()=>DesktopProtocol.ValidateResizeOffer(wrongOffer,next,active));
            wrongOffer=offer.Clone();wrongOffer.ScaleGranted=false;
            Reject(()=>DesktopProtocol.ValidateResizeOffer(wrongOffer,next,active));
            wrongOffer=offer.Clone();wrongOffer.Display.Id="other";
            Reject(()=>DesktopProtocol.ValidateResizeOffer(wrongOffer,next,active));
            if(!quartz)
            {
                var malformed=active.Clone();
                malformed.Display.Scales.Add(Option(2560,1600,150));
                Reject(()=>DesktopProtocol.Validate(malformed,approved));
                wrong=resize.Clone();wrong.Mode=Option(2560,1600,150).Mode;
                Reject(()=>DesktopProtocol.ResizeRequest(approved,malformed,wrong));
            }
        }
        Console.WriteLine("PASS system scale authorization, native mode selection, fixed Windows pixels, stale generation and permission-scope rejection.");
    }
}
