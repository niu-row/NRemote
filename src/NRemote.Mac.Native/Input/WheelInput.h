#pragma once
#import <AppKit/AppKit.h>
#include <algorithm>
#include <cmath>
#include <cstdint>

namespace nr::mac {
// Traditional wheel input: use AppKit's native line delta, not the precise
// point delta multiplied by a locally chosen sensitivity. Only complete
// Windows wheel detents are emitted; the receiver/target application owns
// scrolling distance and behavior.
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
        // Do not carry a partial detent in the old direction into a reversal.
        if(remainder_*lines<0)remainder_=0;
        double total=std::clamp(remainder_+lines,-10.0,10.0);
        // The native fixed-point line delta may sum to just below an integer.
        // Correct only tiny representation errors at complete detent edges.
        const double nearest=std::round(total);
        if(nearest!=0&&std::abs(total-nearest)<1.0/1024)total=nearest;
        const auto detents=static_cast<int32_t>(std::trunc(total));
        remainder_=total-detents;
        return detents*120;
    }
private:
    double remainder_=0;
    bool precise_=false;
};
}
