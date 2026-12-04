#include "../../src/NRemote.Media/Timing/RtpTimeline.h"
#include "../../src/NRemote.Media/Timing/FramePacer.h"
#include "../../src/NRemote.Media/Timing/EncoderWindow.h"
#include "../../src/NRemote.Media/Codec/VideoBitstream.h"
#include "../../src/NRemote.Media/Transport/VideoRtpAssembly.h"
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
static bool VerifyVideoAssembly(){
    using namespace nr;
    const auto start=VideoRtpAssembly::Clock::time_point{};
    VideoRtpAssembly assembly(VideoCodec::H264Main);
    std::vector<VideoBytes> frames;
    unsigned losses=0;
    auto emit=[&](VideoBytes bytes,uint32_t){frames.push_back(std::move(bytes));};
    auto loss=[&]{++losses;};
    const uint8_t first[]={0x7c,0x85,0x11,0x22};
    const uint8_t middle[]={0x7c,0x05,0x33};
    const uint8_t end[]={0x7c,0x45,0x44};
    auto push=[&](uint16_t seq,uint32_t ts,bool marker,std::span<const uint8_t> payload,auto now){
        assembly.Push({seq,ts,17,marker,payload},now,emit,loss);
    };
    // Marker can arrive first. The missing middle fragment is requested
    // and the complete FU is emitted immediately after repair, across wrap.
    push(65534,100,false,first,start);
    push(0,100,true,end,start+1ms);
    auto feedback=assembly.Missing(start+1ms);
    if(feedback.count!=1||feedback.ranges[0].pid!=65535||feedback.ranges[0].blp||!frames.empty()||losses)return false;
    if(assembly.Missing(start+2ms).count)return false;
    push(65535,100,false,middle,start+3ms);
    const uint8_t expected[]={0,0,0,1,0x65,0x11,0x22,0x33,0x44};
    if(frames.size()!=1||frames[0].size()!=sizeof(expected)||std::memcmp(frames[0].data(),expected,sizeof(expected))||losses)return false;
    push(0,100,true,end,start+4ms);
    if(frames.size()!=1||losses)return false;
    // Incomplete reference picture never escapes the assembler.
    push(1,200,false,first,start+5ms);
    push(3,200,true,end,start+6ms);
    assembly.Expire(start+32ms,loss);
    if(frames.size()!=1||losses!=1)return false;
    push(2,200,false,middle,start+33ms);
    const uint8_t single[]={0x61,0x55};
    push(4,300,true,single,start+34ms);
    if(frames.size()!=2||losses!=1)return false;
    push(5,400,false,first,start+35ms);
    push(6,500,true,single,start+36ms);
    if(frames.size()!=3||losses!=2)return false;
    // A marker on an unterminated FU must discard that timestamp.
    push(7,600,true,first,start+37ms);
    if(frames.size()!=3||losses!=3)return false;
    push(8,600,true,single,start+38ms);
    if(frames.size()!=3)return false;
    // HEVC AP and FU use complete two-byte NAL headers.
    VideoRtpAssembly hevc(VideoCodec::HevcMain);
    const uint8_t ap[]={96,1,0,3,64,1,9,0,3,66,1,8};
    const uint8_t hstart[]={98,1,0x93,7,6};
    const uint8_t hend[]={98,1,0x53,5};
    hevc.Push({1,0xfffffff0u,18,false,ap},start,emit,loss);
    hevc.Push({2,0xfffffff0u,18,false,hstart},start,emit,loss);
    hevc.Push({3,0xfffffff0u,18,true,hend},start,emit,loss);
    if(frames.size()!=4||!InspectAccessUnit(VideoCodec::HevcMain,frames.back()).keyframe||losses!=3)return false;
    const uint8_t hsingle[]={2,1,4};
    hevc.Push({4,20,18,true,hsingle},start+1ms,emit,loss);
    if(frames.size()!=5||losses!=3)return false;
    // Explicit packet bound and a missing-frame deadline without a successor.
    hevc.Push({5,40,18,false,hstart},start+2ms,emit,loss);
    hevc.Push({uint16_t(6+VideoRtpAssembly::ReorderWindow),40,18,true,hend},start+3ms,emit,loss);
    if(losses!=4||frames.size()!=5)return false;
    hevc.Push({uint16_t(7+VideoRtpAssembly::ReorderWindow),60,18,false,hstart},start+4ms,emit,loss);
    hevc.Expire(start+255ms,loss);
    if(losses!=5||frames.size()!=5)return false;
    // RTP CSRC, extension and padding parsing is length-checked.
    const uint8_t packet[]={0xb1,0xe6,0xff,0xff,0,0,0,1,0,0,0,17,0,0,0,9,0xbe,0xde,0,1,0,0,0,0,0x61,0x55,0,2};
    VideoRtpPacket parsed;
    if(!ParseVideoRtp(packet,102,parsed)||parsed.sequence!=65535||!parsed.marker||parsed.payload.size()!=2||parsed.payload[0]!=0x61)return false;
    if(ParseVideoRtp(std::span(packet).first(19),102,parsed)||ParseVideoRtp(packet,103,parsed))return false;
    return true;
}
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
    if(!VerifyVideoAssembly())return 14;
    std::puts("PASS RTP timestamp/sequence wrap, bounded reordering and NACK, strict complete access units, cadence and encoder windows.");
}
