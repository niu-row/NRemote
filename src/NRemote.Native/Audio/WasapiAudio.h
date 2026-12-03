#pragma once
#include "../../NRemote.Media/Audio/AudioStream.h"
#include <atomic>
#include <future>

namespace nr::win {
bool AudioAvailable(bool capture) noexcept;
// Initialize on an independent MTA and report initialization before SDP.
void AudioWorker(RtcPeer& peer,bool capture,std::atomic<bool>& stop,std::atomic<bool>& muted,
    AudioCounters& counters,std::promise<int32_t> init) noexcept;
}
