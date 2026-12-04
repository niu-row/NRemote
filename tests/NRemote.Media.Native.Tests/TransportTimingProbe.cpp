#include "../../src/NRemote.Media/Timing/RtpTimeline.h"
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
    std::puts("PASS multi-wrap RTP timeline and bounded keyframe feedback.");
}
