#pragma once
#include "MediaTimingTypes.h"
#include <algorithm>
#include <array>
#include <chrono>
#include <mutex>
#include <cstdint>

namespace nr {
using MediaClock=std::chrono::steady_clock;
enum class MediaStage : unsigned { Capture,Encode,Send,ReceiveQueue,Decode,DisplayQueue,Present,ArrivalToPresent,DrawableWait,RenderWork,CallbackDelay,Count };

// Bounded lifetime histograms per media generation. The p95 is a bucket
// upper bound, never advertised as an exact percentile.
class MediaTiming final {
public:
    void Observe(MediaStage stage,MediaClock::time_point begin,MediaClock::time_point end=MediaClock::now()) {
        if(begin==MediaClock::time_point{}||end<begin)return;
        auto us=static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(end-begin).count());
        std::lock_guard lock(mutex_);
        auto& h=stages_[static_cast<unsigned>(stage)];
        ++h.count;h.total+=us;h.maximum=std::max(h.maximum,us);
        auto pos=std::lower_bound(bounds_.begin(),bounds_.end(),us);
        ++h.buckets[static_cast<size_t>(pos-bounds_.begin())];
    }
    void Superseded(){std::lock_guard lock(mutex_);++superseded_;}
    NrMediaTiming Snapshot() const {
        std::lock_guard lock(mutex_);
        return {Summary(stages_[0]),Summary(stages_[1]),Summary(stages_[2]),Summary(stages_[3]),
            Summary(stages_[4]),Summary(stages_[5]),Summary(stages_[6]),Summary(stages_[7]),Summary(stages_[8]),Summary(stages_[9]),Summary(stages_[10]),superseded_};
    }
private:
    static constexpr std::array<uint64_t,13> bounds_{250,500,1000,2000,4000,8000,12000,16000,24000,33000,50000,100000,250000};
    struct Histogram {
        uint64_t count=0,total=0,maximum=0;
        std::array<uint64_t,bounds_.size()+1> buckets{};
    };
    static NrTimingSample Summary(const Histogram& h) {
        if(!h.count)return {};
        uint64_t target=h.count-h.count/20,seen=0,p95=h.maximum;
        for(size_t i=0;i<h.buckets.size();++i){
            seen+=h.buckets[i];
            if(seen>=target){if(i<bounds_.size())p95=std::min(bounds_[i],h.maximum);break;}
        }
        return {h.count,h.total,h.maximum,p95};
    }
    mutable std::mutex mutex_;
    std::array<Histogram,static_cast<unsigned>(MediaStage::Count)> stages_{};
    uint64_t superseded_=0;
};

// Encoder output may be asynchronous and return out of submission order.
// Only match the exact PTS, never subtract clocks on different peers.
class EncodeTiming final {
public:
    void Accepted(int64_t pts,MediaClock::time_point begin) noexcept {
        pending_[next_]={pts,begin};next_=(next_+1)%pending_.size();
    }
    void Output(int64_t pts,MediaTiming& timing) {
        for(auto& item:pending_)if(item.begin!=MediaClock::time_point{}&&item.pts==pts){
            timing.Observe(MediaStage::Encode,item.begin);item.begin={};return;
        }
    }
private:
    struct Entry{int64_t pts=0;MediaClock::time_point begin{};};
    std::array<Entry,64> pending_{};
    size_t next_=0;
};
}
