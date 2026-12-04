#include "../../src/NRemote.Media/Transport/RtcPeer.h"
#include <rtc/rtp.hpp>
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <stdexcept>
#include <thread>
using namespace std::chrono_literals;

namespace {
void Check(bool value,const char* message){if(!value)throw std::runtime_error(message);}
class DropOnce final:public rtc::MediaHandler{
public:
    std::atomic<bool> armed{false},dropped{false},requested{false};
    std::atomic<uint16_t> sequence{0};
    void outgoing(rtc::message_vector& messages,const rtc::message_callback&)override{
        if(messages.size()<4||!armed.exchange(false))return;
        // Omit a fragment early in a large burst, after the NACK responder
        // has retained it. Many subsequent packets can arrive before repair.
        auto at=messages.begin()+messages.size()/8;
        sequence=reinterpret_cast<const rtc::RtpHeader*>((*at)->data())->seqNumber();
        dropped=true;messages.erase(at);
    }
    void incoming(rtc::message_vector& messages,const rtc::message_callback&)override{
        if(!dropped)return;
        for(const auto& m:messages){
            if(m->type!=rtc::Message::Control||m->size()<sizeof(rtc::RtcpNack))continue;
            auto nack=reinterpret_cast<const rtc::RtcpNack*>(m->data());
            if(nack->header.header.payloadType()!=205||nack->header.header.reportCount()!=1||
                nack->header.header.length()<3||nack->header.header.lengthInBytes()>m->size())continue;
            for(unsigned i=0;i<(nack->header.header.length()-2u);++i){
                auto part=nack->parts[i];
                for(auto seq:part.getSequenceNumbers())if(seq==sequence)requested=true;
            }
        }
    }
};
nr::VideoBytes Picture(nr::VideoCodec codec,bool keyframe,size_t size){
    nr::VideoBytes result;
    auto nal=[&](std::initializer_list<uint8_t> header,size_t n){
        result.insert(result.end(),{std::byte{0},std::byte{0},std::byte{0},std::byte{1}});
        for(auto byte:header)result.push_back(std::byte{byte});
        for(size_t i=0;i<n;++i)result.push_back(std::byte{uint8_t(1+(i%251))});
    };
    if(nr::IsHevc(codec)){
        if(keyframe){nal({64,1},16);nal({66,1},24);nal({68,1},16);}
        if(keyframe)nal({38,1},size);else nal({2,1},size);
    }else{
        if(keyframe){nal({0x67},16);nal({0x68},16);}
        if(keyframe)nal({0x65},size);else nal({0x61},size);
    }
    return result;
}
void Verify(const char* address,nr::VideoCodec codec){
    constexpr uint8_t payload=102;
    constexpr uint32_t ssrc=0x10203041;
    rtc::Configuration config;
    config.bindAddress=address;config.iceServers.clear();config.enableIceTcp=false;
    config.disableAutoNegotiation=true;config.forceMediaTransport=true;
    config.portRangeBegin=51200;config.portRangeEnd=51399;config.mtu=1200;
    auto sender=std::make_shared<rtc::PeerConnection>(config);
    auto receiver=nr::RtcPeer::Create(false,address,address,false,codec);
    rtc::Description::Video video("video",rtc::Description::Direction::SendOnly);
    if(nr::IsHevc(codec))video.addH265Codec(payload,"profile-id=1;tier-flag=0;level-id=186");
    else video.addH264Codec(payload,"profile-level-id=4d0034;packetization-mode=1;level-asymmetry-allowed=1");
    video.addSSRC(ssrc,"probe","probe","video");
    auto track=sender->addTrack(video);
    auto rtp=std::make_shared<rtc::RtpPacketizationConfig>(ssrc,"probe",payload,90000);
    std::shared_ptr<rtc::RtpPacketizer> packetizer;
    if(nr::IsHevc(codec))packetizer=std::make_shared<rtc::H265RtpPacketizer>(rtc::NalUnit::Separator::StartSequence,rtp,1100);
    else packetizer=std::make_shared<rtc::H264RtpPacketizer>(rtc::NalUnit::Separator::StartSequence,rtp,1100);
    auto drop=std::make_shared<DropOnce>();
    packetizer->addToChain(std::make_shared<rtc::RtcpSrReporter>(rtp));
    packetizer->addToChain(std::make_shared<rtc::RtcpNackResponder>(1024));
    packetizer->addToChain(drop);track->setMediaHandler(packetizer);
    sender->setLocalDescription(rtc::Description::Type::Offer);
    auto deadline=std::chrono::steady_clock::now()+5s;
    while(sender->gatheringState()!=rtc::PeerConnection::GatheringState::Complete){
        Check(std::chrono::steady_clock::now()<deadline,"ICE gather timeout");
        std::this_thread::sleep_for(5ms);
    }
    receiver->SetRemoteDescription(std::string(*sender->localDescription()));
    sender->setRemoteDescription(rtc::Description(receiver->LocalDescription(5s),rtc::Description::Type::Answer));
    deadline=std::chrono::steady_clock::now()+8s;
    while(!track->isOpen()||!receiver->IsOpen()){
        Check(std::chrono::steady_clock::now()<deadline,"Secure track timeout");
        std::this_thread::sleep_for(5ms);
    }
    uint64_t bytes=0;
    double maximum=0,total=0,repair=0;
    constexpr unsigned frames=120;
    // 60fps sustained synthetic payload; no display, codec or input access.
    auto due=std::chrono::steady_clock::now();
    for(unsigned i=0;i<frames;++i){
        std::this_thread::sleep_until(due);due+=std::chrono::microseconds(16667);
        auto expected=Picture(codec,i==0,i==0?96*1024:i==60?256*1024:48*1024);
        if(i==60)drop->armed=true;
        auto start=std::chrono::steady_clock::now();
        track->sendFrame(expected,rtc::FrameInfo(std::chrono::duration<double>(double(i)/60)));
        nr::EncodedAccessUnit actual;
        Check(receiver->Receive(actual,250ms),"Video frame missing");
        Check(actual.annex_b==expected,"Received incomplete or modified access unit");
        auto ms=std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-start).count();
        maximum=std::max(maximum,ms);total+=ms;bytes+=expected.size();
        if(i==60)repair=ms;
    }
    Check(drop->dropped&&drop->requested&&receiver->Drops()==0,"NACK repair or loss accounting failed");
    std::printf("PASS %s encrypted synthetic RTP: %u/%u complete frames, %llu bytes, mean %.2f ms, max %.2f ms, repaired frame %.2f ms, zero drops.\n",
        nr::IsHevc(codec)?"HEVC":"H264",frames,frames,static_cast<unsigned long long>(bytes),total/frames,maximum,repair);
    receiver->Close();track->close();sender->close();
}
}
int main(int argc,char** argv){
    if(argc!=2){std::fprintf(stderr,"Usage: NRemote.VideoTransportProbe LOCAL_IPV4\n");return 2;}
    try{Verify(argv[1],nr::VideoCodec::H264Main);Verify(argv[1],nr::VideoCodec::HevcMain);return 0;}
    catch(const std::exception& e){std::fprintf(stderr,"FAIL %s\n",e.what());return 1;}
}
