#pragma once
#include "../Codec/VideoBitstream.h"
#include <array>
#include <chrono>
#include <span>
#include <utility>

namespace nr {
struct VideoRtpPacket {
    uint16_t sequence=0;
    uint32_t timestamp=0,ssrc=0;
    bool marker=false;
    std::span<const uint8_t> payload;
};

// Read only the negotiated RTP payload. DTLS/SRTP and RTCP remain the
// responsibility of libdatachannel. CSRC, extension and padding lengths
// are checked before accessing any payload bytes.
inline bool ParseVideoRtp(std::span<const uint8_t> bytes,uint8_t payloadType,VideoRtpPacket& out){
    if(bytes.size()<12||bytes.size()>2048||(bytes[0]>>6)!=2||(bytes[1]&127)!=payloadType)return false;
    size_t offset=12+size_t(bytes[0]&15)*4;
    if(offset>bytes.size())return false;
    if(bytes[0]&16){
        if(bytes.size()-offset<4)return false;
        const size_t extension=4+(size_t(bytes[offset+2])*256+bytes[offset+3])*4;
        if(extension>bytes.size()-offset)return false;
        offset+=extension;
    }
    const size_t padding=bytes[0]&32?bytes.back():0;
    if((bytes[0]&32)&&!padding)return false;
    if(padding>=bytes.size()-offset)return false;
    auto read32=[&](size_t at){
        return (uint32_t(bytes[at])<<24)|(uint32_t(bytes[at+1])<<16)|(uint32_t(bytes[at+2])<<8)|bytes[at+3];
    };
    out={uint16_t(uint16_t(bytes[2])*256+bytes[3]),read32(4),read32(8),
        bool(bytes[1]&128),bytes.subspan(offset,bytes.size()-offset-padding)};
    return true;
}

// Fast path appends ordered fragments directly to Annex-B. A fixed small
// reorder window allocates payload storage only for packets arriving ahead
// of a gap. No per-packet tree nodes, unbounded jitter buffer or partial
// access units. A damaged dependency chain triggers random-access recovery.
class VideoRtpAssembly final {
public:
    using Clock=std::chrono::steady_clock;
    // Match the sender's retransmit history and SRTP replay window. A
    // large keyframe burst must not evict a repair while its NACK is in
    // flight. The 25ms age limit still bounds latency independently.
    static constexpr size_t ReorderWindow=1024;
    explicit VideoRtpAssembly(VideoCodec codec):codec_(codec){}
    struct MissingRange{uint16_t pid=0,blp=0;};
    struct Feedback{
        uint32_t ssrc=0;
        std::array<MissingRange,4> ranges{};
        size_t count=0;
    };
    Feedback Missing(Clock::time_point now){
        using namespace std::chrono_literals;
        Feedback result;result.ssrc=ssrc_;
        if(!pending_||(nack_sent_&&now-last_nack_<4ms))return result;
        unsigned furthest=0;
        for(const auto& slot:reorder_)if(slot.used)
            furthest=std::max(furthest,unsigned(uint16_t(slot.sequence-next_)));
        unsigned base=0;
        for(unsigned i=0;i<furthest;++i){
            const auto seq=uint16_t(next_+i);
            const auto& slot=reorder_[seq%ReorderWindow];
            if(slot.used&&slot.sequence==seq)continue;
            if(!result.count||i-base>16){
                if(result.count==result.ranges.size())break;
                base=i;result.ranges[result.count++]={seq,0};
            }else result.ranges[result.count-1].blp|=uint16_t(1u<<(i-base-1));
        }
        if(result.count){nack_sent_=true;last_nack_=now;}
        return result;
    }

    template<class Loss>
    void Expire(Clock::time_point now,Loss&& loss){
        using namespace std::chrono_literals;
        if((pending_&&now-gap_>=25ms)||(active_&&now-started_>=250ms)){
            uint32_t last=stamp_;
            unsigned furthest=0;
            bool ahead=false;
            for(auto& slot:reorder_){
                if(slot.used){
                    auto distance=uint16_t(slot.sequence-next_);
                    if(!ahead||distance>furthest){furthest=distance;last=slot.timestamp;ahead=true;}
                    slot.used=false;slot.payload.clear();
                }
            }
            if(ahead)next_=uint16_t(next_+furthest+1);
            pending_=0;
            Discard(last,loss);
        }
    }

    template<class Frame,class Loss>
    void Push(const VideoRtpPacket& packet,Clock::time_point now,Frame&& frame,Loss&& loss){
        Expire(now,loss);
        if(!initialized_){initialized_=true;next_=packet.sequence;ssrc_=packet.ssrc;}
        if(packet.ssrc!=ssrc_||packet.payload.empty()||packet.payload.size()>2048)return;
        const auto distance=uint16_t(packet.sequence-next_);
        if(distance>=0x8000)return; // Duplicate or late, including sequence wrap.
        if(distance>=ReorderWindow){
            ClearPending();
            next_=uint16_t(packet.sequence+1);
            Discard(packet.timestamp,loss);
            return;
        }
        if(distance){
            auto& slot=reorder_[packet.sequence%ReorderWindow];
            if(slot.used)return;
            slot.sequence=packet.sequence;slot.timestamp=packet.timestamp;slot.marker=packet.marker;
            slot.payload.assign(packet.payload.begin(),packet.payload.end());slot.used=true;
            if(!pending_++)gap_=now;
            return;
        }
        Consume(packet,now,frame,loss);
        ++next_;
        while(pending_){
            auto& slot=reorder_[next_%ReorderWindow];
            if(!slot.used||slot.sequence!=next_)break;
            const VideoRtpPacket buffered{slot.sequence,slot.timestamp,ssrc_,slot.marker,slot.payload};
            Consume(buffered,now,frame,loss);
            slot.used=false;slot.payload.clear();--pending_;++next_;
        }
        // The deadline is for the oldest unresolved gap, never extended by
        // trickling additional packets into the reorder buffer.
    }

private:
    struct Buffered {
        uint16_t sequence=0;
        uint32_t timestamp=0;
        bool used=false,marker=false;
        std::vector<uint8_t> payload;
    };
    void ClearPending(){
        for(auto& slot:reorder_){slot.used=false;slot.payload.clear();}
        pending_=0;
    }
    template<class Loss>
    void Discard(uint32_t stamp,Loss& loss){
        const bool first=!discarded_||stamp_!=stamp;
        stamp_=stamp;known_stamp_=true;discarded_=true;active_=fragment_=false;
        bytes_.clear();
        if(first)loss();
    }
    bool Append(std::span<const uint8_t> payload){
        if(payload.size()>MaxAccessUnit-bytes_.size())return false;
        const auto* p=reinterpret_cast<const std::byte*>(payload.data());
        bytes_.insert(bytes_.end(),p,p+payload.size());
        return true;
    }
    bool Nal(std::span<const uint8_t> payload){
        const auto type=NalType(codec_,payload.data(),payload.size());
        return type>=0&&(IsHevc(codec_)?type<48:(type>0&&type<24))&&
            AppendNal(bytes_,payload.data(),payload.size());
    }
    bool Payload(std::span<const uint8_t> payload){
        const bool hevc=IsHevc(codec_);
        const auto header=hevc?2u:1u;
        if(payload.size()<header)return false;
        const auto type=NalType(codec_,payload.data(),payload.size());
        if(type<0)return false;
        if(type==(hevc?49:28)){
            if(payload.size()<=header+1)return false;
            const uint8_t flags=payload[header];
            const bool start=flags&128,end=flags&64;
            const int original=flags&(hevc?63:31);
            if((start&&end)||(!hevc&&(flags&32))||
               (hevc?original>=48:original==0||original>=24))return false;
            const uint8_t first=hevc?uint8_t((payload[0]&0x81)|(original<<1)):
                uint8_t((payload[0]&0xe0)|original);
            const uint8_t second=hevc?payload[1]:0;
            if(start){
                if(fragment_)return false;
                const uint8_t reconstructed[]{first,second};
                if(!AppendNal(bytes_,reconstructed,header))return false;
                fragment_=true;fragment_header_=uint16_t(first)*256+second;
            }else if(!fragment_||fragment_header_!=uint16_t(first)*256+second)return false;
            if(!Append(payload.subspan(header+1)))return false;
            if(end)fragment_=false;
            return true;
        }
        if(fragment_)return false;
        if(type==(hevc?48:24)){
            // Aggregation packet without DONL (not negotiated).
            auto rest=payload.subspan(header);
            if(rest.empty())return false;
            while(!rest.empty()){
                if(rest.size()<2)return false;
                const auto length=size_t(rest[0])*256+rest[1];
                rest=rest.subspan(2);
                if(length<header||length>rest.size()||!Nal(rest.first(length)))return false;
                rest=rest.subspan(length);
            }
            return true;
        }
        return Nal(payload);
    }
    template<class Frame,class Loss>
    void Consume(const VideoRtpPacket& p,Clock::time_point now,Frame& frame,Loss& loss){
        if(known_stamp_&&p.timestamp!=stamp_){
            if(uint32_t(p.timestamp-stamp_)>=0x80000000u)return; // Stale timestamp.
            if(active_)Discard(stamp_,loss); // Missing marker; never decode a partial picture.
            discarded_=false;
        }
        if(discarded_&&p.timestamp==stamp_)return;
        if(!active_){
            active_=true;known_stamp_=true;stamp_=p.timestamp;started_=now;
            bytes_.reserve(reserve_);
        }
        if(!Payload(p.payload)||(p.marker&&fragment_)){Discard(p.timestamp,loss);return;}
        if(p.marker){
            active_=false;
            reserve_=std::clamp(bytes_.size(),size_t(2048),size_t(256*1024));
            frame(std::move(bytes_),stamp_);
            bytes_.clear();
        }
    }
    VideoCodec codec_;
    std::array<Buffered,ReorderWindow> reorder_{};
    size_t pending_=0,reserve_=2048;
    uint16_t next_=0,fragment_header_=0;
    uint32_t ssrc_=0,stamp_=0;
    bool initialized_=false,known_stamp_=false,discarded_=false,active_=false,fragment_=false;
    Clock::time_point started_{},gap_{},last_nack_{};
    bool nack_sent_=false;
    VideoBytes bytes_;
};
}
