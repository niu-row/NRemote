#pragma once
#include <rtc/rtc.hpp>
#include <rtc/h264rtppacketizer.hpp>
#include <rtc/h265rtppacketizer.hpp>
#include <rtc/rtcpsrreporter.hpp>
#include <rtc/rtcpreceivingsession.hpp>
#include <rtc/rtcpnackresponder.hpp>
#include <rtc/plihandler.hpp>
#include "../Codec/VideoTypes.h"
#include "../Audio/AudioStream.h"
#include "../Timing/RtpTimeline.h"
#include "VideoRtpAssembly.h"
#include <rtc/rtppacketizer.hpp>
#include <rtc/rtpdepacketizer.hpp>
#include <atomic>
#include <deque>
#include <mutex>
#include <condition_variable>
#include <chrono>
#include <memory>
#include <string>

namespace nr {
// A negotiated one-way video track and optional authorized audio track.
// The caller exchanges complete SDP only inside the already approved TLS session.
class RtcPeer final : public std::enable_shared_from_this<RtcPeer> {
public:
    static std::shared_ptr<RtcPeer> Create(bool sender, const std::string& local_address,
        const std::string& remote_address, bool audio=false, VideoCodec codec=VideoCodec::H264Main);
    ~RtcPeer();
    std::string LocalDescription(std::chrono::milliseconds timeout);
    void SetRemoteDescription(const std::string& sdp);
    bool IsOpen() const;
    bool Failed() const;
    bool AudioOpen() const;
    bool SendAudio(const uint8_t* data,size_t size,uint64_t samples);
    bool ReceiveAudio(AudioPacket& packet);
    uint64_t AudioDrops()const noexcept{return audio_drops_.load();}
    bool Send(EncodedAccessUnit&& packet);
    bool Receive(EncodedAccessUnit& packet, std::chrono::milliseconds timeout);
    // The notifier only signals a native event; it must not call back into RtcPeer.
    void SetReceiveWake(std::function<void()> wake);
    bool TakeKeyframeRequest() noexcept { return keyframe_requested_.exchange(false); }
    void RequestKeyframe();
    void ResetReceive();
    void Close() noexcept;
    uint64_t Frames() const noexcept { return frames_.load(); }
    uint64_t Bytes() const noexcept { return bytes_.load(); }
    uint64_t Drops() const noexcept { return drops_.load(); }

private:
    RtcPeer(bool sender, std::string local, std::string remote,bool audio,VideoCodec codec);
    void Initialize();
    void AttachReceiver(const std::shared_ptr<rtc::Track>& track);
    void OnFrame(VideoBytes data,uint32_t timestamp);
    void OnVideoPackets(rtc::message_vector& messages,const rtc::message_callback& send);
    void LoseVideoChain();
    rtc::Description RestrictedDescription(const std::string& sdp, rtc::Description::Type type,
        const std::string& address);
    std::shared_ptr<rtc::Track> Track() const;

    bool sender_,audio_;
    VideoCodec codec_;
    std::string local_address_, remote_address_;
    std::shared_ptr<rtc::PeerConnection> pc_;
    mutable std::mutex mutex_;
    std::condition_variable cv_;
    std::shared_ptr<rtc::Track> track_,audio_track_;
    std::deque<AudioPacket> audio_queue_;
    std::atomic<uint64_t> audio_drops_{0};
    std::deque<EncodedAccessUnit> frames_queue_;
    std::function<void()> receive_wake_;
    size_t queued_bytes_ = 0;
    bool waiting_for_idr_ = true;
    bool remote_set_ = false;
    bool local_started_ = false;
    RtpTimeline timeline_;
    std::mutex assembly_mutex_;
    VideoRtpAssembly assembly_;
    KeyframeFeedback keyframe_feedback_;
    std::atomic<bool> keyframe_requested_{true}, closed_{false}, failed_{false};
    std::atomic<uint64_t> frames_{0}, bytes_{0}, drops_{0};
};
}
