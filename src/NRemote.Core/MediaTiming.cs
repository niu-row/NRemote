using System.Runtime.InteropServices;

namespace NRemote.Core;

[StructLayout(LayoutKind.Sequential)]
public struct TimingSample
{
    public ulong Count, TotalUs, MaxUs, P95UpperUs;
    public readonly double MeanMs => Count == 0 ? 0 : (double)TotalUs / Count / 1000;
    public readonly double P95UpperMs => P95UpperUs / 1000.0;
    public readonly string Summary => Count == 0 ? "n/a" :
        $"{MeanMs:0.00}ms mean, p95 <= {P95UpperMs:0.00}ms, max {MaxUs / 1000.0:0.00}ms (n={Count})";
}

[StructLayout(LayoutKind.Sequential)]
public struct MediaTiming
{
    public TimingSample Capture, Encode, Send, ReceiveQueue, Decode, DisplayQueue, Present, ArrivalToPresent;
    public TimingSample DrawableWait, RenderWork, CallbackDelay;
    public ulong Superseded;
    public readonly string SenderSummary =>
        $"source-read={Capture.Summary}; source-to-coded={Encode.Summary}; send-call={Send.Summary}";
    public readonly string RendererSummary =>
        $"drawable-wait={DrawableWait.Summary}; CPU/GPU-work={RenderWork.Summary}; presentation-callback-delay={CallbackDelay.Summary}";
    public readonly string ReceiverSummary =>
        $"arrival-queue={ReceiveQueue.Summary}; decode={Decode.Summary}; decoded-queue={DisplayQueue.Summary}; " +
        $"presentation={Present.Summary}; arrival-to-presentation={ArrivalToPresent.Summary}; superseded-decoded={Superseded}";
}
