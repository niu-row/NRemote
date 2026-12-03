#import <AudioToolbox/AudioToolbox.h>
#import <CoreAudio/CoreAudio.h>
#include "AudioOutput.h"
#include "../../NRemote.Media/Transport/RtcPeer.h"
#include <array>
#include <cstring>
#include <thread>
#include <stdexcept>

using namespace std::chrono_literals;
namespace nr::mac {
namespace {
AudioStreamBasicDescription Format(){
    AudioStreamBasicDescription f{};
    f.mSampleRate=AudioRate;f.mFormatID=kAudioFormatLinearPCM;
    f.mFormatFlags=kAudioFormatFlagIsFloat|kAudioFormatFlagIsPacked|kAudioFormatFlagsNativeEndian;
    f.mBytesPerPacket=AudioChannels*4;f.mFramesPerPacket=1;
    f.mBytesPerFrame=AudioChannels*4;f.mChannelsPerFrame=AudioChannels;f.mBitsPerChannel=32;
    return f;
}
struct Output {
    RtcPeer& peer;
    std::atomic<bool>& stop;
    std::atomic<bool>& muted;
    AudioCounters& counters;
    AudioReceiver receiver;
    AudioQueueRef queue=nullptr;
    bool lastMute=true;
    ~Output(){if(queue){AudioQueueStop(queue,true);AudioQueueDispose(queue,true);}}
    static void Callback(void* context,AudioQueueRef queue,AudioQueueBufferRef buffer) noexcept{
        auto& self=*static_cast<Output*>(context);
        if(self.stop||self.counters.error||self.peer.Failed())return;
        try{
            AudioBlock pcm{};
            self.receiver.Fill(self.peer,pcm,self.counters,self.muted.load());
            if(self.muted)pcm.fill(0);
            memcpy(buffer->mAudioData,pcm.data(),sizeof(pcm));buffer->mAudioDataByteSize=sizeof(pcm);
            auto error=AudioQueueEnqueueBuffer(queue,buffer,0,nullptr);
            if(error)self.counters.error=error;
        }catch(...){self.counters.error=-52;}
    }
    void Run(){
        auto f=Format();
        auto error=AudioQueueNewOutput(&f,Callback,this,nullptr,nullptr,0,&queue);
        if(error){counters.error=error;return;}
        while(!stop&&!peer.Failed()&&!peer.AudioOpen())std::this_thread::sleep_for(5ms);
        if(stop||peer.Failed())return;
        for(int i=0;i<2;++i){
            AudioQueueBufferRef buffer=nullptr;
            error=AudioQueueAllocateBuffer(queue,sizeof(AudioBlock),&buffer);
            if(error){counters.error=error;return;}
            memset(buffer->mAudioData,0,sizeof(AudioBlock));buffer->mAudioDataByteSize=sizeof(AudioBlock);
            error=AudioQueueEnqueueBuffer(queue,buffer,0,nullptr);if(error){counters.error=error;return;}
        }
        lastMute=muted.load();
        error=AudioQueueSetParameter(queue,kAudioQueueParam_Volume,lastMute?0.f:1.f);
        if(!error)error=AudioQueueStart(queue,nullptr);
        if(error){counters.error=error;return;}
        while(!stop&&!peer.Failed()&&!counters.error){
            bool m=muted.load()||!peer.AudioOpen();
            if(m!=lastMute){
                error=AudioQueueSetParameter(queue,kAudioQueueParam_Volume,m?0.f:1.f);
                if(error){counters.error=error;return;}lastMute=m;
            }
            std::this_thread::sleep_for(5ms);
        }
    }
};
}
bool AudioOutputAvailable() noexcept{
    AudioObjectPropertyAddress address{kAudioHardwarePropertyDefaultOutputDevice,kAudioObjectPropertyScopeGlobal,kAudioObjectPropertyElementMain};
    AudioDeviceID device=kAudioObjectUnknown;UInt32 length=sizeof(device);
    return AudioObjectGetPropertyData(kAudioObjectSystemObject,&address,0,nullptr,&length,&device)==noErr&&device!=kAudioObjectUnknown;
}
void AudioOutputWorker(RtcPeer& peer,std::atomic<bool>& stop,std::atomic<bool>& muted,AudioCounters& counters) noexcept{
    @autoreleasepool {
        try{Output output{peer,stop,muted,counters};output.Run();}
        catch(...){counters.error=-51;}
    }
}
}
