#include "RtcPeer.h"
#include "../Codec/VideoBitstream.h"
#include <stdexcept>
#include <algorithm>
#include <cstring>
#include <random>
#include <rtc/rtp.hpp>

using namespace std::chrono_literals;

namespace nr {
namespace {
constexpr uint8_t Payload = 102, AudioPayload=111;
constexpr size_t MaxSdp = 64 * 1024;
constexpr size_t MaxFrame = MaxAccessUnit;
constexpr size_t MaxQueueBytes = 24 * 1024 * 1024;
constexpr size_t MaxQueueFrames = 6;
constexpr auto MaxQueueAge = 100ms;
constexpr auto H264Profile = "profile-level-id=4d0034;packetization-mode=1;level-asymmetry-allowed=1";

class VideoPacketHandler final:public rtc::MediaHandler{
public:
    using Callback=std::function<void(rtc::message_vector&,const rtc::message_callback&)>;
    explicit VideoPacketHandler(Callback callback):callback_(std::move(callback)){}
    void incoming(rtc::message_vector& messages,const rtc::message_callback& send) override{
        callback_(messages,send);
        messages.clear();
    }
private:
    Callback callback_;
};
const char* HevcProfile(VideoCodec codec) noexcept {
    switch(codec){
        case VideoCodec::Hevc444: return "profile-id=4;tier-flag=0;level-id=186";
        case VideoCodec::HevcHdr10: return "profile-id=2;tier-flag=0;level-id=186";
        default: return "profile-id=1;tier-flag=0;level-id=186";
    }
}

bool IsIpv4(const std::string& address) {
    if (address.empty() || address.size() > 15) return false;
    unsigned parts=0, value=0, digits=0;
    for (char ch : address) {
        if (ch == '.') {
            if (!digits || value > 255 || ++parts > 3) return false;
            digits=value=0;
        } else if (ch >= '0' && ch <= '9') {
            value=value*10+static_cast<unsigned>(ch-'0');
            if (++digits > 3) return false;
        } else return false;
    }
    return parts==3 && digits && value<=255;
}
}

RtcPeer::RtcPeer(bool sender, std::string local, std::string remote,bool audio,VideoCodec codec) :
    sender_(sender),audio_(audio),codec_(codec), local_address_(std::move(local)), remote_address_(std::move(remote)),assembly_(codec) {
    if(!ValidCodec(codec_))throw std::invalid_argument("Unsupported video codec.");
    if (!IsIpv4(local_address_) || !IsIpv4(remote_address_))
        throw std::invalid_argument("Media requires the authenticated IPv4 endpoints.");
}

std::shared_ptr<RtcPeer> RtcPeer::Create(bool sender, const std::string& local, const std::string& remote,bool audio,VideoCodec codec) {
    auto peer=std::shared_ptr<RtcPeer>(new RtcPeer(sender,local,remote,audio,codec));
    peer->Initialize();
    return peer;
}

void RtcPeer::Initialize() {
    rtc::Configuration config;
    config.bindAddress = local_address_;
    config.iceServers.clear();
    config.enableIceTcp = false;
    config.disableAutoNegotiation = true;
    config.disableFingerprintVerification = false;
    config.forceMediaTransport = true;
    config.portRangeBegin = 51200;
    config.portRangeEnd = 51399;
    config.mtu = 1200;
    pc_ = std::make_shared<rtc::PeerConnection>(config);
    auto weak=weak_from_this();
    pc_->onGatheringStateChange([weak](rtc::PeerConnection::GatheringState) {
        if(auto self=weak.lock())self->cv_.notify_all();
    });
    pc_->onStateChange([weak](rtc::PeerConnection::State state) {
        if(auto self=weak.lock()){
            if(state==rtc::PeerConnection::State::Failed || state==rtc::PeerConnection::State::Closed)
                self->failed_.store(true);
            self->cv_.notify_all();
        }
    });
    if(sender_) {
        rtc::Description::Video video("video",rtc::Description::Direction::SendOnly);
        if(IsHevc(codec_))video.addH265Codec(Payload,HevcProfile(codec_));
        else video.addH264Codec(Payload,H264Profile);
        std::random_device random;
        const uint32_t ssrc=static_cast<uint32_t>(random())|1u;
        video.addSSRC(ssrc,"nremote-video","desktop","video");
        auto track=pc_->addTrack(video);
        auto config_rtp=std::make_shared<rtc::RtpPacketizationConfig>(ssrc,"nremote-video",Payload,90000u);
        std::shared_ptr<rtc::RtpPacketizer> packetizer;
        if(IsHevc(codec_))
            packetizer=std::make_shared<rtc::H265RtpPacketizer>(rtc::NalUnit::Separator::StartSequence,config_rtp,1100);
        else packetizer=std::make_shared<rtc::H264RtpPacketizer>(rtc::NalUnit::Separator::StartSequence,config_rtp,1100);
        packetizer->addToChain(std::make_shared<rtc::RtcpSrReporter>(config_rtp));
        packetizer->addToChain(std::make_shared<rtc::RtcpNackResponder>(1024));
        packetizer->addToChain(std::make_shared<rtc::PliHandler>([weak] {
            if(auto self=weak.lock())self->keyframe_requested_.store(true);
        }));
        track->setMediaHandler(packetizer);
        { std::lock_guard lock(mutex_); track_=track; }
        track->onOpen([weak] { if(auto self=weak.lock())self->cv_.notify_all(); });
        if(audio_){
            rtc::Description::Audio audio("audio",rtc::Description::Direction::SendOnly);
            audio.addOpusCodec(AudioPayload,"stereo=1;sprop-stereo=1;maxaveragebitrate=96000");
            uint32_t audio_ssrc=static_cast<uint32_t>(random())|1u;
            if(audio_ssrc==ssrc)audio_ssrc^=2;
            audio.addSSRC(audio_ssrc,"nremote-audio","desktop","audio");
            auto audio_track=pc_->addTrack(audio);
            auto rtp=std::make_shared<rtc::RtpPacketizationConfig>(audio_ssrc,"nremote-audio",AudioPayload,AudioRate);
            auto handler=std::make_shared<rtc::OpusRtpPacketizer>(rtp);
            handler->addToChain(std::make_shared<rtc::RtcpSrReporter>(rtp));
            audio_track->setMediaHandler(handler);
            std::lock_guard lock(mutex_);audio_track_=audio_track;
        }
    } else {
        pc_->onTrack([weak](std::shared_ptr<rtc::Track> track) {
            if(auto self=weak.lock()) {
                try { self->AttachReceiver(track); }
                catch (...) { self->failed_.store(true); self->cv_.notify_all(); }
            }
        });
    }
}

void RtcPeer::AttachReceiver(const std::shared_ptr<rtc::Track>& track) {
    if(closed_ || (track->mid()!="video" && (!audio_||track->mid()!="audio"))) { track->close(); return; }
    auto weak=weak_from_this();
    if(track->mid()=="audio"){
        auto receiving=std::make_shared<rtc::OpusRtpDepacketizer>();
        receiving->addToChain(std::make_shared<rtc::RtcpReceivingSession>());
        track->setMediaHandler(receiving);
        track->onFrame([weak](rtc::binary bytes,rtc::FrameInfo info){
            if(auto self=weak.lock()){
                if(self->closed_||self->sender_||info.payloadType!=AudioPayload||bytes.empty()||bytes.size()>MaxAudioPacket){++self->audio_drops_;return;}
                try{
                    AudioPacket packet;packet.timestamp=info.timestamp;
                    packet.bytes.resize(bytes.size());std::memcpy(packet.bytes.data(),bytes.data(),bytes.size());
                    std::lock_guard lock(self->mutex_);
                    if(self->closed_)return;
                    if(self->audio_queue_.size()>=12){self->audio_queue_.pop_front();++self->audio_drops_;}
                    self->audio_queue_.push_back(std::move(packet));
                }catch(...){++self->audio_drops_;}
            }
        });
        std::lock_guard lock(mutex_);
        if(closed_)return;
        if(audio_track_&&audio_track_!=track){failed_=true;return;}
        audio_track_=track;return;
    }
    // Incoming handlers run from tail to head, so RTCP still receives the
    // original RTP headers before bounded video assembly consumes them.
    auto receiving=std::make_shared<VideoPacketHandler>(
        [weak](rtc::message_vector& messages,const rtc::message_callback& send){
            if(auto self=weak.lock()){
                try{self->OnVideoPackets(messages,send);}
                catch(...){self->failed_=true;self->cv_.notify_all();}
            }
        });
    receiving->addToChain(std::make_shared<rtc::RtcpReceivingSession>());
    track->setMediaHandler(receiving);
    track->onOpen([weak] { if(auto self=weak.lock())self->cv_.notify_all(); });
    std::lock_guard lock(mutex_);
    if(closed_)return;
    if(track_ && track_!=track) { failed_.store(true); return; }
    track_=track;
}

rtc::Description RtcPeer::RestrictedDescription(const std::string& sdp,rtc::Description::Type type,
    const std::string& address) {
    if(sdp.empty() || sdp.size()>MaxSdp)throw std::invalid_argument("Invalid SDP size.");
    rtc::Description description(sdp,type);
    if(description.mediaCount()!=(audio_?2:1))throw std::invalid_argument("Unexpected number of media tracks.");
    auto expected=type==rtc::Description::Type::Offer ? rtc::Description::Direction::SendOnly : rtc::Description::Direction::RecvOnly;
    bool video_seen=false,audio_seen=false;
    for(int i=0;i<description.mediaCount();++i){
        auto variant=description.media(i);
        auto media=std::get_if<rtc::Description::Media*>(&variant);
        if(!media||!*media||(*media)->direction()!=expected)throw std::invalid_argument("Unexpected media direction.");
        auto& m=**media;
        if(!video_seen&&m.type()=="video"&&m.mid()=="video"&&m.hasPayloadType(Payload)){
            auto rtp=m.rtpMap(Payload);
            if(!rtp||rtp->format!=(IsHevc(codec_)?"H265":"H264")||
                rtp->clockRate!=90000||m.payloadTypes().size()!=1)
                throw std::invalid_argument("Unexpected video codec.");
            if(IsHevc(codec_)&&std::find(rtp->fmtps.begin(),rtp->fmtps.end(),HevcProfile(codec_))==rtp->fmtps.end())
                throw std::invalid_argument("Unexpected HEVC profile.");
            video_seen=true;
        }else if(audio_&&!audio_seen&&m.type()=="audio"&&m.mid()=="audio"&&m.hasPayloadType(AudioPayload)){
            auto rtp=m.rtpMap(AudioPayload);
            if(!rtp||rtp->format!="opus"||rtp->clockRate!=AudioRate||rtp->encParams!="2"||m.payloadTypes().size()!=1)
                throw std::invalid_argument("Unexpected audio codec.");
            audio_seen=true;
        }else throw std::invalid_argument("Unexpected media format or track.");
    }
    if(!video_seen||audio_seen!=audio_)throw std::invalid_argument("Unexpected audio authorization.");
    auto all=description.extractCandidates();
    size_t permitted=0;
    for(auto& candidate:all) {
        if(candidate.type()!=rtc::Candidate::Type::Host || candidate.transportType()!=rtc::Candidate::TransportType::Udp ||
            !candidate.resolve(rtc::Candidate::ResolveMode::Simple) || candidate.family()!=rtc::Candidate::Family::Ipv4 ||
            candidate.address()!=std::optional<std::string>(address) || !candidate.port() ||
            *candidate.port()<51200 || *candidate.port()>51399)continue;
        description.addCandidate(std::move(candidate));
        if(++permitted>8)throw std::invalid_argument("Too many media candidates.");
    }
    if(!permitted)throw std::invalid_argument("No ICE host candidate matches the authenticated endpoint.");
    description.endCandidates();
    return description;
}

std::string RtcPeer::LocalDescription(std::chrono::milliseconds timeout) {
    if(closed_ || failed_)throw std::runtime_error("Media peer closed.");
    if(!sender_ && !remote_set_)throw std::logic_error("Offer must be received first.");
    if(!local_started_) {
        pc_->setLocalDescription(sender_?rtc::Description::Type::Offer:rtc::Description::Type::Answer);
        local_started_=true;
    }
    const auto until=std::chrono::steady_clock::now()+timeout;
    std::unique_lock lock(mutex_);
    while(pc_->gatheringState()!=rtc::PeerConnection::GatheringState::Complete && !failed_ && !closed_) {
        if(cv_.wait_until(lock,until)==std::cv_status::timeout)break;
    }
    lock.unlock();
    if(closed_ || failed_ || pc_->gatheringState()!=rtc::PeerConnection::GatheringState::Complete)
        throw std::runtime_error("ICE gathering timed out.");
    auto description=pc_->localDescription();
    if(!description)throw std::runtime_error("Local SDP unavailable.");
    auto type=sender_?rtc::Description::Type::Offer:rtc::Description::Type::Answer;
    return std::string(RestrictedDescription(std::string(*description),type,local_address_));
}

void RtcPeer::SetRemoteDescription(const std::string& sdp) {
    if(closed_ || failed_ || remote_set_)throw std::logic_error("Invalid media signaling state.");
    auto type=sender_?rtc::Description::Type::Answer:rtc::Description::Type::Offer;
    pc_->setRemoteDescription(RestrictedDescription(sdp,type,remote_address_));
    remote_set_=true;
}

std::shared_ptr<rtc::Track> RtcPeer::Track() const {
    std::lock_guard lock(mutex_);return track_;
}

bool RtcPeer::IsOpen() const {
    if(closed_ || failed_ || pc_->state()!=rtc::PeerConnection::State::Connected)return false;
    auto track=Track();return track && track->isOpen();
}

bool RtcPeer::Failed() const {return failed_ || closed_;}
bool RtcPeer::AudioOpen()const{
    if(!audio_||closed_||failed_||pc_->state()!=rtc::PeerConnection::State::Connected)return false;
    std::shared_ptr<rtc::Track> track;
    {std::lock_guard lock(mutex_);track=audio_track_;}
    return track&&track->isOpen();
}
bool RtcPeer::SendAudio(const uint8_t* data,size_t size,uint64_t samples){
    if(!sender_||!data||!size||size>MaxAudioPacket||!AudioOpen())return false;
    std::shared_ptr<rtc::Track> track;
    {std::lock_guard lock(mutex_);track=audio_track_;}
    if(!track)return false;
    rtc::FrameInfo info(std::chrono::duration<double>(double(samples)/AudioRate));
    track->sendFrame(reinterpret_cast<const rtc::byte*>(data),size,info);return true;
}
bool RtcPeer::ReceiveAudio(AudioPacket& packet){
    std::lock_guard lock(mutex_);
    if(audio_queue_.empty()||closed_)return false;
    packet=std::move(audio_queue_.front());audio_queue_.pop_front();return true;
}

bool RtcPeer::Send(EncodedAccessUnit&& packet) {
    if(!sender_ || !IsOpen())return false;
    if(packet.annex_b.empty() || packet.annex_b.size()>MaxFrame) {
        ++drops_;keyframe_requested_.store(true);return false;
    }
    auto track=Track();
    rtc::FrameInfo info(std::chrono::duration<double>(static_cast<double>(packet.pts_100ns)/10000000.0));
    info.isKeyFrame=packet.keyframe;
    const auto size=packet.annex_b.size();
    track->sendFrame(std::move(packet.annex_b),info);
    ++frames_;bytes_+=size;
    return true;
}

void RtcPeer::LoseVideoChain(){
    std::lock_guard lock(mutex_);
    drops_+=1+frames_queue_.size();
    frames_queue_.clear();queued_bytes_=0;waiting_for_idr_=true;
}
void RtcPeer::OnVideoPackets(rtc::message_vector& messages,const rtc::message_callback& send){
    if(closed_||sender_||failed_)return;
    bool lost=false;
    VideoRtpAssembly::Feedback feedback;
    {
        std::lock_guard lock(assembly_mutex_);
        const auto now=VideoRtpAssembly::Clock::now();
        for(const auto& message:messages){
            if(message->type!=rtc::Message::Binary)continue;
            VideoRtpPacket packet;
            if(!ParseVideoRtp({reinterpret_cast<const uint8_t*>(message->data()),message->size()},Payload,packet))continue;
            assembly_.Push(packet,now,
                [this](VideoBytes frame,uint32_t timestamp){OnFrame(std::move(frame),timestamp);},
                [&]{LoseVideoChain();lost=true;});
        }
        feedback=assembly_.Missing(now);
    }
    // Ask for at most four compact PID/BLP fields. Out-of-order packets
    // within the short window can be repaired without a full IDR.
    if(feedback.count){
        try{
            auto message=rtc::make_message(rtc::RtcpNack::Size(static_cast<unsigned>(feedback.count)),rtc::Message::Control);
            auto nack=reinterpret_cast<rtc::RtcpNack*>(message->data());
            nack->preparePacket(feedback.ssrc,static_cast<unsigned>(feedback.count));
            for(size_t i=0;i<feedback.count;++i){
                nack->parts[i].setPid(feedback.ranges[i].pid);
                nack->parts[i].setBlp(feedback.ranges[i].blp);
            }
            send(std::move(message));
        }catch(...){}
    }
    if(lost)RequestKeyframe();
}
void RtcPeer::OnFrame(VideoBytes data,uint32_t timestamp) {
    if(closed_ || sender_ || data.empty() || data.size()>MaxFrame) { ++drops_;return; }
    EncodedAccessUnit packet;
    packet.received_at=std::chrono::steady_clock::now();
    const auto size=data.size();
    packet.annex_b=std::move(data);
    const auto coded=InspectAccessUnit(codec_,packet.annex_b);
    packet.keyframe=coded.keyframe;
    bool request=false;
    {
        std::lock_guard lock(mutex_);
        if(closed_)return;
        packet.pts_100ns=timeline_.To100ns(timestamp);
        if(frames_queue_.size()>=MaxQueueFrames || queued_bytes_+size>MaxQueueBytes ||
            (!frames_queue_.empty()&&std::chrono::steady_clock::now()-frames_queue_.front().received_at>MaxQueueAge)) {
            drops_+=frames_queue_.size();frames_queue_.clear();queued_bytes_=0;waiting_for_idr_=true;
            request=true;
        }
        if(waiting_for_idr_ && (!packet.keyframe || !coded.parameter_sets)) {
            ++drops_;request=true;
        } else {
            waiting_for_idr_=false;
            queued_bytes_+=size;
            frames_queue_.push_back(std::move(packet));
            ++frames_;bytes_+=size;
            if(receive_wake_)receive_wake_();
        }
    }
    cv_.notify_all();
    if(request)RequestKeyframe();
}

void RtcPeer::SetReceiveWake(std::function<void()> wake){
    std::lock_guard lock(mutex_);
    receive_wake_=std::move(wake);
    if(receive_wake_&&!frames_queue_.empty())receive_wake_();
}
bool RtcPeer::Receive(EncodedAccessUnit& packet,std::chrono::milliseconds timeout) {
    // Also expire a final missing fragment when no more network packets
    // arrive. Never acquire the assembly gate while holding mutex_.
    bool lost=false;
    {
        std::lock_guard lock(assembly_mutex_);
        assembly_.Expire(VideoRtpAssembly::Clock::now(),[&]{LoseVideoChain();lost=true;});
    }
    if(lost)RequestKeyframe();
    std::unique_lock lock(mutex_);
    cv_.wait_for(lock,timeout,[&]{return !frames_queue_.empty() || closed_ || failed_;});
    if(closed_||failed_)return false;
    if(frames_queue_.empty()){
        bool recover=waiting_for_idr_;
        lock.unlock();
        if(recover)RequestKeyframe();
        return false;
    }
    if(std::chrono::steady_clock::now()-frames_queue_.front().received_at>MaxQueueAge){
        // Never jump across compressed reference frames. Discard the stale
        // dependency chain and wait for a fresh random-access unit.
        drops_+=frames_queue_.size();frames_queue_.clear();queued_bytes_=0;waiting_for_idr_=true;
        lock.unlock();RequestKeyframe();return false;
    }
    packet=std::move(frames_queue_.front());
    queued_bytes_-=packet.annex_b.size();frames_queue_.pop_front();
    return true;
}

void RtcPeer::RequestKeyframe() {
    if(sender_||closed_||failed_)return;
    auto track=Track();
    if(!track||!track->isOpen())return;
    {
        std::lock_guard lock(mutex_);
        if(closed_||!keyframe_feedback_.Admit(KeyframeFeedback::Clock::now()))return;
    }
    try { track->requestKeyframe(); } catch (...) { }
}

void RtcPeer::ResetReceive() {
    {
        std::lock_guard lock(mutex_);
        drops_+=frames_queue_.size();frames_queue_.clear();queued_bytes_=0;waiting_for_idr_=true;
    }
    RequestKeyframe();
}

void RtcPeer::Close() noexcept {
    if(closed_.exchange(true))return;
    std::shared_ptr<rtc::Track> video,audio;
    {
        std::lock_guard lock(mutex_);
        video=std::move(track_);audio=std::move(audio_track_);
        frames_queue_.clear();queued_bytes_=0;audio_queue_.clear();
        if(receive_wake_)receive_wake_();
    }
    cv_.notify_all();
    // A failure in one track must not prevent the other track or transport
    // from being closed.
    if(video)try{video->resetCallbacks();video->close();}catch(...){}
    if(audio)try{audio->resetCallbacks();audio->close();}catch(...){}
    if(pc_)try{pc_->resetCallbacks();pc_->close();}catch(...){}
}
RtcPeer::~RtcPeer(){Close();}
}
