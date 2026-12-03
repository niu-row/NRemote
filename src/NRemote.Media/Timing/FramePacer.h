#pragma once
#include <chrono>
#include <cstdint>

namespace nr {
// Preserve the requested frame phase. Skip missed deadlines rather than
// accumulating scheduler error or submitting a burst of stale frames.
class FramePacer final {
public:
    using Clock=std::chrono::steady_clock;
    FramePacer(uint32_t fps,Clock::time_point start):
        period_(std::chrono::nanoseconds(1000000000ll/fps)),next_(start){}
    bool Take(Clock::time_point now) noexcept {
        if(now<next_)return false;
        next_+=period_*((now-next_)/period_+1);
        return true;
    }
private:
    Clock::duration period_;
    Clock::time_point next_;
};
}
