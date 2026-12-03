#pragma once
#include <array>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <vector>
#include <opus.h>

namespace nr {
class RtcPeer;
inline constexpr uint32_t AudioRate=48000, AudioChannels=2, AudioFrames=960, AudioSamples=AudioFrames*AudioChannels;
inline constexpr size_t MaxAudioPacket=1275;
using AudioBlock=std::array<float,AudioSamples>;
struct AudioPacket { uint32_t timestamp=0; std::vector<uint8_t> bytes; };
struct AudioCounters {
    std::atomic<uint64_t> packets{0}, concealed{0}, dropped{0};
    std::atomic<int32_t> error{0};
    std::atomic<int64_t> last_packet{0};
    void Packet() noexcept {
        ++packets;
        last_packet=std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now().time_since_epoch()).count();
    }
    bool Recent()const noexcept{
        const auto last=last_packet.load();
        const auto now=std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now().time_since_epoch()).count();
        return packets.load()!=0&&now-last<1500;
    }
};

// Low-latency bounded PCM FIFO. Capture callbacks never access a network or
// codec object. Overrun discards oldest complete stereo frames.
class AudioFifo {
public:
    void Push(const float* data,size_t frames);
    void Pop(AudioBlock& out);
    void Clear();
private:
    static constexpr size_t Capacity=AudioSamples*8;
    std::array<float,Capacity> samples_{};
    size_t start_=0,count_=0;
    std::mutex mutex_;
};

class AudioSender {
public:
    AudioSender();
    ~AudioSender();
    AudioSender(const AudioSender&)=delete;
    void Tick(RtcPeer& peer,AudioFifo& fifo,AudioCounters& counters);
private:
    OpusEncoder* encoder_=nullptr;
    std::chrono::steady_clock::time_point due_{};
    uint64_t frame_=0;
};

// Playout advances by RTP clock, never by packet arrival order. A short
// initial jitter buffer is followed by fixed 20 ms frames and Opus PLC.
// Large discontinuities rebuffer rather than building seconds of latency.
class AudioReceiver {
public:
    AudioReceiver();
    ~AudioReceiver();
    AudioReceiver(const AudioReceiver&)=delete;
    void Fill(RtcPeer& peer,AudioBlock& pcm,AudioCounters& counters,bool muted);
private:
    void Reset();
    OpusDecoder* decoder_=nullptr;
    std::deque<AudioPacket> queue_;
    uint32_t next_=0;
    unsigned misses_=0;
    bool started_=false;
};
}
