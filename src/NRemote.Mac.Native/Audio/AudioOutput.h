#pragma once
#include "../../NRemote.Media/Audio/AudioStream.h"

namespace nr::mac {
bool AudioOutputAvailable() noexcept;
void AudioOutputWorker(RtcPeer& peer,std::atomic<bool>& stop,std::atomic<bool>& muted,AudioCounters& counters) noexcept;
}
