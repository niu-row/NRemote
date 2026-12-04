#include "../../src/NRemote.Media/Timing/RtpTimeline.h"
#include "../../src/NRemote.Media/Timing/FramePacer.h"
#include "../../src/NRemote.Media/Timing/EncoderWindow.h"
#include "../../src/NRemote.Media/Codec/VideoBitstream.h"
#include <cstdio>
using namespace std::chrono_literals;
constexpr bool VerifyTimeline(){
    nr::RtpTimeline time;
    if(time.To100ns(0xffff0000u)!=0)return false;
    if(time.To100ns(0xffff0000u+90000u)!=10000000)return false;
    if(time.To100ns(0xffff0000u+45000u)!=5000000)return false;
    if(time.To100ns(0xffff0000u+180000u)!=20000000)return false;
    // Advance through several complete RTP cycles in steps below half
    // the timestamp range, preserving a continuous extended epoch.
    nr::RtpTimeline long_session;
    long_session.To100ns(0);
    uint64_t ticks=0;
    for(int i=0;i<100;++i){
        ticks+=900000000;
        if(long_session.To100ns(uint32_t(ticks))!=int64_t(ticks/90000)*10000000)return false;
    }
    return true;
}
static_assert(VerifyTimeline());
int main(){
    nr::KeyframeFeedback feedback;
    auto start=nr::KeyframeFeedback::Clock::time_point{};
    if(!feedback.Admit(start)||feedback.Admit(start+249ms)||!feedback.Admit(start+250ms)||
        feedback.Admit(start+300ms)||!feedback.Admit(start+500ms))return 1;
    nr::FramePacer pacer(60,start);
    if(!pacer.Ready(start)||!pacer.RepeatDue(start))return 2;
    pacer.Submitted(start);
    if(pacer.Ready(start+10ms)||!pacer.Ready(start+17ms)||pacer.RepeatDue(start+99ms))return 3;
    // No submission happened during the idle interval. The next changed
    // frame can immediately use the outstanding slot.
    if(!pacer.Ready(start+83ms)||!pacer.RepeatDue(start+100ms))return 4;
    pacer.Submitted(start+100ms);
    if(pacer.Ready(start+101ms)||!pacer.Ready(start+117ms))return 5;
    // A backpressure rejection likewise does not advance the schedule.
    if(!pacer.Ready(start+120ms))return 6;
    pacer.Submitted(start+120ms);
    if(pacer.Ready(start+125ms))return 7;
    nr::VideoBytes mixed={std::byte{0},std::byte{0},std::byte{0},std::byte{1},std::byte{0x67},std::byte{0x11},std::byte{0},std::byte{0},std::byte{3},std::byte{1},std::byte{0},std::byte{0},std::byte{1},std::byte{0x68},std::byte{0x22},std::byte{0},std::byte{0},std::byte{0},std::byte{1},std::byte{0x65},std::byte{0x33}};
    auto h264=nr::InspectAccessUnit(nr::VideoCodec::H264Main,mixed);
    if(!h264.keyframe||!h264.parameter_sets||!h264.picture)return 8;
    unsigned visited=0;
    nr::VisitNals(mixed,[&](const uint8_t*,size_t n){if(n)++visited;});
    if(visited!=3)return 9;
    nr::VideoBytes hevc={std::byte{0},std::byte{0},std::byte{1},std::byte{64},std::byte{1},std::byte{0},std::byte{0},std::byte{0},std::byte{1},std::byte{66},std::byte{1},std::byte{0},std::byte{0},std::byte{1},std::byte{68},std::byte{1},std::byte{0},std::byte{0},std::byte{1},std::byte{38},std::byte{1}};
    auto h265=nr::InspectAccessUnit(nr::VideoCodec::HevcMain,hevc);
    if(!h265.keyframe||!h265.parameter_sets||!h265.picture)return 10;
    nr::EncoderWindow window;
    window.Accept(0,start);window.Accept(1,start+1ms);window.Accept(2,start+2ms);
    if(!window.Full()||window.Stalled(start+1s)||!window.Stalled(start+2s))return 11;
    window.CompleteThrough(1);if(window.Full()||window.Empty())return 12;
    window.CompleteThrough(2);if(!window.Empty())return 13;
    std::puts("PASS multi-wrap RTP timeline, bounded keyframe feedback, freshness-first frame pacing, bounded encoder window and NAL inspection.");
}
