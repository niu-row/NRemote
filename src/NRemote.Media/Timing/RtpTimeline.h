#pragma once
#include <algorithm>
#include <chrono>
#include <cstdint>

namespace nr {
class RtpTimeline {
public:
    constexpr int64_t To100ns(uint32_t stamp) noexcept {
        if(!initialized_){initialized_=true;latest_=stamp;return 0;}
        const auto modular=uint32_t(stamp-latest_);
        const int64_t delta=modular<=0x7fffffffu?int64_t(modular):int64_t(modular)-0x100000000ll;
        const int64_t at=ticks_+delta;
        if(delta>0){ticks_=at;latest_=stamp;}
        const int64_t value=std::max(int64_t(0),at);
        return (value/90000)*10000000+(value%90000)*10000000/90000;
    }
private:
    bool initialized_=false;
    uint32_t latest_=0;
    int64_t ticks_=0;
};

// Rate-limit feedback even when many dependent frames are dropped. Once
// recovery is pending the receive worker retries at this cadence, including
// when no video packets arrive. Only successful admission advances the clock.
class KeyframeFeedback {
public:
    using Clock=std::chrono::steady_clock;
    bool Admit(Clock::time_point now) noexcept {
        if(requested_&&now-last_<std::chrono::milliseconds(250))return false;
        requested_=true;last_=now;return true;
    }
private:
    bool requested_=false;
    Clock::time_point last_{};
};
}
