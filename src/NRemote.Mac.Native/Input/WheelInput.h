#pragma once
#import <AppKit/AppKit.h>
#include <algorithm>
#include <cmath>
#include <cstdint>

namespace nr::mac {
// Use the device's native scroll delta. Precision devices report points,
// while ordinary mice report wheel steps. Do not scale the line equivalent
// of a precision event or hold partial wheel detents in the viewer.
class WheelInput final {
public:
    void Reset() noexcept { horizontal_=false; }

    int32_t Consume(NSEvent* event) noexcept {
        const auto phase=event.phase;
        if(event.momentumPhase!=NSEventPhaseNone||
            (phase&(NSEventPhaseEnded|NSEventPhaseCancelled|NSEventPhaseMayBegin))){
            Reset();return 0;
        }
        if(phase&NSEventPhaseBegan)Reset();
        const double dx=event.scrollingDeltaX,dy=event.scrollingDeltaY;
        if(!std::isfinite(dx)||!std::isfinite(dy)){Reset();return 0;}
        const double x=std::ceil(dx);
        const double y=dy<0?std::floor(dy):std::ceil(dy);
        // Resolve the dominant direction using the rounded deltas; retain
        // the last direction on ties. The current protocol is vertical-only.
        if(std::abs(x)>std::abs(y))horizontal_=true;
        else if(std::abs(y)>std::abs(x))horizontal_=false;
        if(horizontal_)return 0;
        const double unit=event.hasPreciseScrollingDeltas?2.0:120.0;
        return static_cast<int32_t>(std::clamp(y*unit,-1200.0,1200.0));
    }
private:
    bool horizontal_=false;
};
}
