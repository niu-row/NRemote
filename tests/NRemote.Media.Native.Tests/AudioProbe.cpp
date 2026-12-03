#include "../../src/NRemote.Media/Transport/RtcPeer.h"
#include "../../src/NRemote.Media/Audio/AudioStream.h"
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <stdexcept>
#include <thread>
using namespace std::chrono_literals;

int main(int argc,char** argv){
    if(argc!=2){std::fprintf(stderr,"Usage: NRemote.AudioProbe LOCAL_IPV4\n");return 2;}
    try{
        auto sender=nr::RtcPeer::Create(true,argv[1],argv[1],true);
        auto receiver=nr::RtcPeer::Create(false,argv[1],argv[1],true);
        auto offer=sender->LocalDescription(5s);
        auto unauthorized=nr::RtcPeer::Create(false,argv[1],argv[1],false);
        bool rejected=false;
        try{unauthorized->SetRemoteDescription(offer);}catch(const std::invalid_argument&){rejected=true;}
        if(!rejected)throw std::runtime_error("Unexpected audio track accepted without authorization");
        unauthorized->Close();
        receiver->SetRemoteDescription(offer);sender->SetRemoteDescription(receiver->LocalDescription(5s));
        auto deadline=std::chrono::steady_clock::now()+10s;
        while(!sender->AudioOpen()||!receiver->AudioOpen()){
            if(sender->Failed()||receiver->Failed()||std::chrono::steady_clock::now()>deadline)
                throw std::runtime_error("DTLS-SRTP audio track not open");
            std::this_thread::sleep_for(5ms);
        }
        nr::AudioSender encoder;nr::AudioReceiver decoder;nr::AudioFifo fifo;
        nr::AudioCounters sent,received;nr::AudioBlock source{},decoded{};
        uint64_t sample=0,nonzero=0,muted=0;double energy=0,difference=0;
        auto start=std::chrono::steady_clock::now(),next=start;
        for(int i=0;i<110;++i){
            std::this_thread::sleep_until(next);next+=20ms;
            for(size_t f=0;f<nr::AudioFrames;++f,++sample){
                source[f*2]=float(0.25*std::sin(6.283185307179586*440.0*double(sample)/nr::AudioRate));
                source[f*2+1]=float(0.17*std::sin(6.283185307179586*880.0*double(sample)/nr::AudioRate));
            }
            fifo.Push(source.data(),nr::AudioFrames);
            if(i<65||i>69)encoder.Tick(*sender,fifo,sent); // Deliberate short gap.
            bool mute=i>=45&&i<60;
            decoder.Fill(*receiver,decoded,received,mute);
            if(mute){
                if(std::any_of(decoded.begin(),decoded.end(),[](float v){return v!=0.0f;}))
                    throw std::runtime_error("Muted audio is not silent");
                ++muted;
            }else if(i>8&&i<40){
                for(size_t f=0;f<nr::AudioFrames;++f){
                    double l=decoded[2*f],r=decoded[2*f+1];
                    energy+=l*l+r*r;difference+=(l-r)*(l-r);++nonzero;
                }
            }
        }
        if(nonzero==0||energy/nonzero<0.01||difference/nonzero<0.01||muted!=15||
            received.packets<80||received.concealed==0)
            throw std::runtime_error("Stereo signal, muted playback or packet-loss concealment failed");
        std::printf("PASS synthetic stereo Opus / DTLS-SRTP: %llu packets, %llu PLC, stereo RMS %.3f, muted blocks %llu; unexpected audio SDP rejected.\n",
            static_cast<unsigned long long>(received.packets.load()),static_cast<unsigned long long>(received.concealed.load()),
            std::sqrt(energy/(2.0*nonzero)),static_cast<unsigned long long>(muted));
        return 0;
    }catch(const std::exception& ex){std::fprintf(stderr,"FAIL: %s\n",ex.what());return 1;}
}
