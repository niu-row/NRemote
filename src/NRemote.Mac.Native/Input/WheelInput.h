#pragma once
#import <AppKit/AppKit.h>
#include <algorithm>
#include <cmath>
#include <cstdint>

namespace nr::mac {
// High-resolution Windows wheel input: use AppKit's native line delta,
// with 120 units per detent. Send fractional detents immediately; Windows
// and the target application decide when/how far to scroll. No momentum
// synthesis or sensitivity multiplier is applied.
class WheelInput final {
public:
    void Reset() noexcept { remainder_=0; precise_=false; }

    int32_t Consume(NSEvent* event) noexcept {
        const auto phase=event.phase;
        if(event.momentumPhase!=NSEventPhaseNone||
            (phase&(NSEventPhaseEnded|NSEventPhaseCancelled|NSEventPhaseMayBegin))){
            Reset();return 0;
        }
        const bool precise=event.hasPreciseScrollingDeltas;
        if(precise!=precise_||(phase&NSEventPhaseBegan))remainder_=0;
        precise_=precise;
        // deltaY exposes AppKit's line-based equivalent even for precision
        // devices; scrollingDeltaY for these devices is measured in points.
        const double lines=precise?event.deltaY:event.scrollingDeltaY;
        if(!std::isfinite(lines)){Reset();return 0;}
        if(lines==0)return 0;
        // The Windows protocol permits nonzero deltas smaller than 120.
        // Quantize only to an integer wire unit, preserving the tiny
        // rounding error; never hold a whole partial detent in the viewer.
        const double total=std::clamp(lines*120.0+remainder_,-1200.0,1200.0);
        const auto units=static_cast<int32_t>(std::round(total));
        remainder_=total-units;
        return units;
    }
private:
    double remainder_=0;
    bool precise_=false;
};
}
