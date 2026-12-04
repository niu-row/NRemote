#pragma once
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <mutex>

namespace nr {
// A generation-counted notification shared by capture and encoder
// callbacks. The worker snapshots the generation before inspecting work;
// arrivals between inspection and waiting cannot be lost.
class MediaWake final {
public:
    using Clock=std::chrono::steady_clock;
    void Notify(){
        {
            std::lock_guard lock(mutex_);
            ++epoch_;
        }
        ready_.notify_one();
    }
    uint64_t Epoch(){
        std::lock_guard lock(mutex_);return epoch_;
    }
    void Wait(uint64_t observed,Clock::duration delay){
        std::unique_lock lock(mutex_);
        ready_.wait_for(lock,delay,[&]{return epoch_!=observed;});
    }
private:
    std::mutex mutex_;
    std::condition_variable ready_;
    uint64_t epoch_=0;
};
}
