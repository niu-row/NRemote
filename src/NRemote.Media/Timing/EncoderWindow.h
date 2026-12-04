#pragma once
#include <array>
#include <chrono>
#include <cstdint>
#include <cstddef>

namespace nr {
class EncoderWindow final {
public:
    using Clock=std::chrono::steady_clock;
    static constexpr size_t Limit=3;
    bool Full() const noexcept {return count_==Limit;}
    bool Empty() const noexcept {return count_==0;}
    bool Stalled(Clock::time_point now) const noexcept {
        return !Empty()&&now-pending_[0].accepted>=std::chrono::seconds(2);
    }
    void Accept(int64_t pts,Clock::time_point now) noexcept {
        if(!Full())pending_[count_++]={pts,now};
    }
    void CompleteThrough(int64_t pts) noexcept {
        size_t done=0;
        while(done<count_&&pending_[done].pts<=pts)++done;
        for(size_t i=done;i<count_;++i)pending_[i-done]=pending_[i];
        count_-=done;
    }
private:
    struct Entry{int64_t pts=0;Clock::time_point accepted{};};
    std::array<Entry,Limit> pending_{};
    size_t count_=0;
};
}
