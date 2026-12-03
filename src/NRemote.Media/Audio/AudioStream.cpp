#include "AudioStream.h"
#include "../Transport/RtcPeer.h"
#include <algorithm>
#include <cmath>
#include <stdexcept>

using namespace std::chrono_literals;
namespace nr {
void AudioFifo::Push(const float* data,size_t frames){
    if(!frames)return;
    std::lock_guard lock(mutex_);
    const auto keep=std::min(frames,Capacity/AudioChannels);
    if(data)data+=(frames-keep)*AudioChannels;
    auto n=keep*AudioChannels;
    if(count_+n>Capacity){auto drop=count_+n-Capacity;start_=(start_+drop)%Capacity;count_-=drop;}
    for(size_t i=0;i<n;++i){
        auto value=data?data[i]:0.0f;
        samples_[(start_+count_+i)%Capacity]=std::isfinite(value)?std::clamp(value,-1.0f,1.0f):0.0f;
    }
    count_+=n;
}
void AudioFifo::Pop(AudioBlock& out){
    std::lock_guard lock(mutex_);
    auto n=std::min(count_,out.size());
    for(size_t i=0;i<n;++i)out[i]=samples_[(start_+i)%Capacity];
    std::fill(out.begin()+n,out.end(),0.0f);
    start_=(start_+n)%Capacity;count_-=n;
}
void AudioFifo::Clear(){std::lock_guard lock(mutex_);start_=count_=0;}

AudioSender::AudioSender(){
    int error=0;encoder_=opus_encoder_create(AudioRate,AudioChannels,OPUS_APPLICATION_AUDIO,&error);
    if(!encoder_||error!=OPUS_OK)throw std::runtime_error("Opus encoder initialization failed");
    if(opus_encoder_ctl(encoder_,OPUS_SET_BITRATE(96000))!=OPUS_OK||
        opus_encoder_ctl(encoder_,OPUS_SET_COMPLEXITY(5))!=OPUS_OK||
        opus_encoder_ctl(encoder_,OPUS_SET_SIGNAL(OPUS_SIGNAL_MUSIC))!=OPUS_OK){
        opus_encoder_destroy(encoder_);encoder_=nullptr;throw std::runtime_error("Opus configuration failed");
    }
}
AudioSender::~AudioSender(){if(encoder_)opus_encoder_destroy(encoder_);}
void AudioSender::Tick(RtcPeer& peer,AudioFifo& fifo,AudioCounters& counters){
    if(!peer.AudioOpen()){fifo.Clear();due_={};return;}
    auto now=std::chrono::steady_clock::now();
    if(due_==std::chrono::steady_clock::time_point{})due_=now;
    if(now<due_)return;
    if(now-due_>40ms){
        frame_+=static_cast<uint64_t>((now-due_)/20ms);
        due_=now;fifo.Clear();++counters.dropped;
    }
    AudioBlock pcm{};fifo.Pop(pcm);
    std::array<uint8_t,MaxAudioPacket> packet{};
    int n=opus_encode_float(encoder_,pcm.data(),AudioFrames,packet.data(),static_cast<opus_int32>(packet.size()));
    if(n<=0)throw std::runtime_error("Opus encode failed");
    if(peer.SendAudio(packet.data(),static_cast<size_t>(n),frame_*AudioFrames))counters.Packet();
    else ++counters.dropped;
    ++frame_;due_+=20ms;
}

AudioReceiver::AudioReceiver(){
    int error=0;decoder_=opus_decoder_create(AudioRate,AudioChannels,&error);
    if(!decoder_||error!=OPUS_OK)throw std::runtime_error("Opus decoder initialization failed");
}
AudioReceiver::~AudioReceiver(){if(decoder_)opus_decoder_destroy(decoder_);}
void AudioReceiver::Reset(){queue_.clear();started_=false;misses_=0;opus_decoder_ctl(decoder_,OPUS_RESET_STATE);}
void AudioReceiver::Fill(RtcPeer& peer,AudioBlock& pcm,AudioCounters& counters,bool muted){
    pcm.fill(0.0f);
    if(!peer.AudioOpen()){if(started_||!queue_.empty())Reset();return;}
    AudioPacket packet;
    // RTP timestamp subtraction is signed modulo 2^32; only a small
    // bounded window is compared, including across timestamp wrap.
    auto delta=[](uint32_t a,uint32_t b){return static_cast<int32_t>(a-b);};
    for(unsigned i=0;i<12&&peer.ReceiveAudio(packet);++i){
        if(opus_packet_get_nb_samples(packet.bytes.data(),static_cast<opus_int32>(packet.bytes.size()),AudioRate)!=AudioFrames){
            ++counters.dropped;continue;
        }
        if(started_&&delta(packet.timestamp,next_)<0){++counters.dropped;continue;}
        if(started_&&delta(packet.timestamp,next_)>int32_t(AudioFrames*12))Reset();
        if(!queue_.empty()&&std::abs(int64_t(delta(packet.timestamp,queue_.front().timestamp)))>int64_t(AudioFrames*12)){
            Reset();
        }
        auto at=std::find_if(queue_.begin(),queue_.end(),[&](auto& p){return delta(p.timestamp,packet.timestamp)>=0;});
        if(at!=queue_.end()&&at->timestamp==packet.timestamp){++counters.dropped;continue;}
        queue_.insert(at,std::move(packet));
        counters.Packet();
    }
    if(queue_.size()>8){
        counters.dropped+=queue_.size()-3;
        while(queue_.size()>3)queue_.pop_front();
        started_=false;misses_=0;opus_decoder_ctl(decoder_,OPUS_RESET_STATE);
    }
    if(!started_){
        if(queue_.size()<3)return;
        next_=queue_.front().timestamp;started_=true;
    }
    while(!queue_.empty()&&delta(queue_.front().timestamp,next_)<0){queue_.pop_front();++counters.dropped;}
    int n=0;
    if(!queue_.empty()&&queue_.front().timestamp==next_){
        auto item=std::move(queue_.front());queue_.pop_front();
        n=opus_decode_float(decoder_,item.bytes.data(),static_cast<opus_int32>(item.bytes.size()),pcm.data(),AudioFrames,0);
        misses_=0;
    }else{
        n=opus_decode_float(decoder_,nullptr,0,pcm.data(),AudioFrames,0);
        ++counters.concealed;
        if(++misses_>=5){started_=false;misses_=0;opus_decoder_ctl(decoder_,OPUS_RESET_STATE);}
    }
    next_+=AudioFrames;
    if(n!=AudioFrames){pcm.fill(0.0f);++counters.dropped;opus_decoder_ctl(decoder_,OPUS_RESET_STATE);}
    if(muted)pcm.fill(0.0f);
}
}
