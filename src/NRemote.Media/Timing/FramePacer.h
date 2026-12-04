#pragma once
#include <chrono>
#include <cstdint>

namespace nr {
// Fresh desktop frames have priority. Maintain the negotiated maximum
// cadence and send an occasional repeat while the desktop is unchanged
// (decoder/layer keepalive, viewport changes and recovery).
class FramePacer final {
public:
    using Clock=std::chrono::steady_clock;
    FramePacer(uint32_t fps,Clock::time_point start):
        period_(std::chrono::nanoseconds(1000000000ll/fps)),next_(start){}
    bool Ready(Clock::time_point now) const noexcept {return now>=next_;}
    Clock::duration UntilReady(Clock::time_point now)const noexcept{
        return now<next_?next_-now:Clock::duration::zero();
    }
    bool RepeatDue(Clock::time_point now) const noexcept {
        return !submitted_||now-last_>=std::chrono::milliseconds(100);
    }
    void Submitted(Clock::time_point now) noexcept {
        last_=now;submitted_=true;
        // Maintain phase for small scheduling jitter; resynchronize after
        // a missed frame period. Never issue a catch-up burst.
        next_=now-next_>=period_/2?now+period_:next_+period_;
    }
private:
    Clock::duration period_;
    Clock::time_point next_,last_{};
    bool submitted_=false;
};
}
