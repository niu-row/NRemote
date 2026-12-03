#include "WasapiAudio.h"
#include "../../NRemote.Media/Transport/RtcPeer.h"
#include <Windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstring>
#include <thread>
#include <stdexcept>

using Microsoft::WRL::ComPtr;
using namespace std::chrono_literals;
namespace nr::win {
namespace {
struct Apartment {
    HRESULT result=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
    ~Apartment(){if(SUCCEEDED(result))CoUninitialize();}
    bool Valid()const{return SUCCEEDED(result)||result==RPC_E_CHANGED_MODE;}
};
struct Endpoint {
    ComPtr<IAudioClient> client;
    UINT32 capacity=0;
    HRESULT Open(bool capture) {
        ComPtr<IMMDeviceEnumerator> enumerator;ComPtr<IMMDevice> device;
        auto hr=CoCreateInstance(__uuidof(MMDeviceEnumerator),nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&enumerator));
        if(FAILED(hr))return hr;
        hr=enumerator->GetDefaultAudioEndpoint(eRender,eConsole,&device);
        if(FAILED(hr))return hr;
        hr=device->Activate(__uuidof(IAudioClient),CLSCTX_INPROC_SERVER,nullptr,reinterpret_cast<void**>(client.GetAddressOf()));
        if(FAILED(hr))return hr;
        WAVEFORMATEX format{};
        format.wFormatTag=WAVE_FORMAT_IEEE_FLOAT;format.nChannels=AudioChannels;
        format.nSamplesPerSec=AudioRate;format.wBitsPerSample=32;
        format.nBlockAlign=AudioChannels*4;format.nAvgBytesPerSec=AudioRate*format.nBlockAlign;
        // Shared-mode conversion is owned by the Windows audio engine.
        DWORD flags=AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM|AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        if(capture)flags|=AUDCLNT_STREAMFLAGS_LOOPBACK;
        hr=client->Initialize(AUDCLNT_SHAREMODE_SHARED,flags,600000,0,&format,nullptr);
        if(FAILED(hr))return hr;
        hr=client->GetBufferSize(&capacity);
        if(SUCCEEDED(hr)&&capacity<AudioFrames)hr=E_FAIL;
        return hr;
    }
    ~Endpoint(){if(client)client->Stop();}
};
}
bool AudioAvailable(bool capture) noexcept{
    try{Apartment com;if(!com.Valid())return false;Endpoint endpoint;return SUCCEEDED(endpoint.Open(capture));}
    catch(...){return false;}
}
void AudioWorker(RtcPeer& peer,bool capture,std::atomic<bool>& stop,std::atomic<bool>& muted,
    AudioCounters& counters,std::promise<int32_t> init) noexcept {
    bool ready=false;
    auto fail=[&](HRESULT hr){counters.error.store(hr);if(!ready){ready=true;init.set_value(hr);}};
    try{
        Apartment com;if(!com.Valid()){fail(com.result);return;}
        Endpoint endpoint;auto hr=endpoint.Open(capture);if(FAILED(hr)){fail(hr);return;}
        ComPtr<IAudioCaptureClient> input;ComPtr<IAudioRenderClient> output;
        if(capture)hr=endpoint.client->GetService(IID_PPV_ARGS(&input));
        else hr=endpoint.client->GetService(IID_PPV_ARGS(&output));
        if(FAILED(hr)){fail(hr);return;}
        std::unique_ptr<AudioSender> sender;
        std::unique_ptr<AudioReceiver> receiver;
        if(capture)sender=std::make_unique<AudioSender>();else receiver=std::make_unique<AudioReceiver>();
        AudioFifo fifo;
        ready=true;init.set_value(S_OK);
        // Do not start capture or playback until the approved audio track opens.
        while(!stop&&!peer.Failed()&&!peer.AudioOpen())std::this_thread::sleep_for(5ms);
        if(stop||peer.Failed())return;
        if(!capture){
            BYTE* data=nullptr;hr=output->GetBuffer(AudioFrames,&data);
            if(FAILED(hr)){fail(hr);return;}
            hr=output->ReleaseBuffer(AudioFrames,AUDCLNT_BUFFERFLAGS_SILENT);
            if(FAILED(hr)){fail(hr);return;}
        }
        hr=endpoint.client->Start();if(FAILED(hr)){fail(hr);return;}
        while(!stop&&!peer.Failed()){
            if(capture){
                UINT32 frames=0;
                for(unsigned i=0;i<32;++i){
                    hr=input->GetNextPacketSize(&frames);if(FAILED(hr)){fail(hr);return;}if(!frames)break;
                    BYTE* data=nullptr;DWORD flags=0;
                    hr=input->GetBuffer(&data,&frames,&flags,nullptr,nullptr);if(FAILED(hr)){fail(hr);return;}
                    if(flags&AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY){fifo.Clear();++counters.dropped;}
                    fifo.Push(flags&AUDCLNT_BUFFERFLAGS_SILENT?nullptr:reinterpret_cast<const float*>(data),frames);
                    hr=input->ReleaseBuffer(frames);if(FAILED(hr)){fail(hr);return;}
                }
                sender->Tick(peer,fifo,counters);
            }else{
                UINT32 padding=0;hr=endpoint.client->GetCurrentPadding(&padding);if(FAILED(hr)){fail(hr);return;}
                // Keep at most 20-40 ms queued at the output device.
                if(padding<=AudioFrames&&endpoint.capacity-padding>=AudioFrames){
                    AudioBlock pcm{};receiver->Fill(peer,pcm,counters,muted.load());
                    BYTE* data=nullptr;hr=output->GetBuffer(AudioFrames,&data);if(FAILED(hr)){fail(hr);return;}
                    bool silent=muted.load()||!peer.AudioOpen();
                    if(!silent)std::memcpy(data,pcm.data(),sizeof(pcm));
                    hr=output->ReleaseBuffer(AudioFrames,silent?AUDCLNT_BUFFERFLAGS_SILENT:0);
                    if(FAILED(hr)){fail(hr);return;}
                }
            }
            std::this_thread::sleep_for(2ms);
        }
    }catch(...){fail(E_FAIL);}
}
}
