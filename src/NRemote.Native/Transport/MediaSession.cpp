#include "../../NRemote.Media/Transport/RtcPeer.h"
#include "../../NRemote.Media/Codec/VideoBitstream.h"
#include "../../NRemote.Media/Timing/FramePacer.h"
#include "../../NRemote.Media/Timing/MediaTiming.h"
#include "../Capture/DesktopVideoSource.h"
#include "../Audio/WasapiAudio.h"
#include "../Codec/VideoDecoder.h"
#include "../Renderer/SwapChainOutput.h"
#include "../Interop/nremote_native.h"
#include <Windows.h>
#include <mferror.h>
#include <thread>
#include <future>
#include <chrono>
#include <algorithm>
#include <cstring>
#include <memory>
#include <new>

using namespace std::chrono_literals;
using Microsoft::WRL::ComPtr;
namespace {
struct Runtime {
    HRESULT com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
    HRESULT mf=FAILED(com)?com:MFStartup(MF_VERSION,MFSTARTUP_LITE);
    ~Runtime(){if(SUCCEEDED(mf))MFShutdown();if(SUCCEEDED(com))CoUninitialize();}
};
// A per-worker high-resolution wait avoids changing the system timer period.
class MediaWait final {
public:
    MediaWait():timer_(CreateWaitableTimerExW(nullptr,nullptr,CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
        TIMER_MODIFY_STATE|SYNCHRONIZE)){}
    ~MediaWait(){if(timer_)CloseHandle(timer_);}
    void Wait(HANDLE encoder,HANDLE capture,nr::MediaClock::duration delay) const noexcept {
        // Bound shutdown and error detection even at very low frame rates.
        delay=(std::min)(delay,nr::MediaClock::duration(20ms));
        if(delay<=nr::MediaClock::duration::zero())delay=1ms;
        HANDLE handles[3]{};
        DWORD count=0;
        if(encoder)handles[count++]=encoder;
        if(capture)handles[count++]=capture;
        using Tick=std::chrono::duration<int64_t,std::ratio<1,10000000>>;
        LARGE_INTEGER due{};due.QuadPart=-std::chrono::ceil<Tick>(delay).count();
        if(timer_&&SetWaitableTimer(timer_,&due,0,nullptr,nullptr,FALSE)){
            handles[count++]=timer_;
            if(WaitForMultipleObjects(count,handles,FALSE,40)<WAIT_OBJECT_0+count)return;
            --count;
        }
        // Older Windows versions without a high-resolution timer still
        // benefit from the same capture/encoder event notifications.
        if(count)WaitForMultipleObjects(count,handles,FALSE,
            static_cast<DWORD>(std::chrono::ceil<std::chrono::milliseconds>(delay).count()));
        else std::this_thread::sleep_for(delay);
    }
private:
    HANDLE timer_;
};
constexpr auto InvalidSdp=HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
constexpr auto ConnectionLost=HRESULT_FROM_WIN32(ERROR_CONNECTION_ABORTED);
}

struct NrMedia {
    std::shared_ptr<nr::RtcPeer> peer;
    std::thread worker,audio_worker;
    nr::AudioCounters audio_counters;
    std::atomic<bool> muted{false};
    std::atomic<bool> stop{false};
    std::atomic<HRESULT> error{S_OK};
    std::atomic<uint64_t> processed{0};
    nr::MediaTiming timing;
    std::atomic<uint32_t> failure_stage{0};
    std::atomic<HRESULT> last_error{S_OK};
    std::mutex view_mutex;
    NrViewport viewport{};
    NrMediaInfo info{};
    bool sender=false;

    ~NrMedia() {
        stop.store(true);
        if(audio_worker.joinable())audio_worker.join();
        if(worker.joinable())worker.join();
        if(peer)peer->Close();
    }
    bool Running() const {return !stop && !peer->Failed() && SUCCEEDED(error.load());}
};

namespace {
HRESULT await_peer(NrMedia& session) {
    const auto deadline=std::chrono::steady_clock::now()+20s;
    while(session.Running() && !session.peer->IsOpen()) {
        if(std::chrono::steady_clock::now()>deadline)return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        std::this_thread::sleep_for(10ms);
    }
    return session.Running()?S_OK:ConnectionLost;
}

void host_worker(NrMedia& session,std::wstring display,uint32_t fps,uint32_t bitrate,std::promise<HRESULT> init) noexcept {
    bool announced=false;
    auto finish=[&](HRESULT hr){if(!announced){init.set_value(hr);announced=true;}session.error.store(hr);};
    try {
        Runtime runtime;
        if(FAILED(runtime.mf)){finish(runtime.mf);return;}
        std::unique_ptr<nr::DesktopVideoSource> source;
        HRESULT hr=nr::DesktopVideoSource::Create(display.c_str(),fps,bitrate,source,static_cast<nr::VideoCodec>(session.info.codec),session.info.cursorless!=0);
        if(FAILED(hr)){finish(hr);return;}
        const auto& settings=source->Settings();
        session.info={settings.width,settings.height,settings.fps,settings.bitrate,session.info.audio,session.info.codec,source->Cursorless()?1u:0u};
        init.set_value(S_OK);announced=true;
        hr=await_peer(session);
        if(FAILED(hr)){if(!session.stop)finish(hr);return;}
        auto start=std::chrono::steady_clock::now();
        auto last_open=start;
        nr::FramePacer pacer(settings.fps,start);
        nr::EncodeTiming encode_timing;
        MediaWait wait;
        const auto captureWake=source->CaptureWakeHandle();
        bool idr=true;
        while(session.Running()) {
            if(!session.peer->IsOpen()) {
                if(std::chrono::steady_clock::now()-last_open>5s){finish(ConnectionLost);return;}
                idr=true;std::this_thread::sleep_for(5ms);continue;
            }
            auto now=std::chrono::steady_clock::now();
            last_open=now;
            for(unsigned i=0;i<8;++i){
                nr::EncodedAccessUnit packet;
                session.failure_stage=2;
                hr=source->Poll(packet);
                if(hr==S_FALSE)break;
                if(FAILED(hr)){finish(hr);return;}
                encode_timing.Output(packet.pts_100ns,session.timing);
                const auto sent=nr::MediaClock::now();
                if(!session.peer->Send(std::move(packet)))idr=true;
                session.timing.Observe(nr::MediaStage::Send,sent);
                ++session.processed;
            }
            now=std::chrono::steady_clock::now();
            if(pacer.Ready(now)) {
                idr|=session.peer->TakeKeyframeRequest();
                session.failure_stage=1;
                const auto source_start=nr::MediaClock::now();
                // Block briefly on the capture event only when there is no
                // encoder output to drain. Never delay a pending encoded frame.
                const auto timeout=!captureWake&&source->EncoderIdle()&&!idr&&!pacer.RepeatDue(now)?4u:0u;
                hr=source->CaptureLatest(timeout,&session.timing);
                if(FAILED(hr)){finish(hr);return;}
                now=nr::MediaClock::now();
                const auto ticks=std::chrono::duration_cast<std::chrono::nanoseconds>(now-start).count()/100;
                hr=source->SubmitLatest(ticks,idr,pacer.RepeatDue(now));
                if(FAILED(hr)){finish(hr);return;}
                if(hr==S_OK){pacer.Submitted(now);idr=false;encode_timing.Accepted(ticks,source_start);}
                if(hr==S_FALSE&&nr::MediaClock::now()-source_start>=1ms)continue;
            }
            const auto cadence=pacer.UntilReady(nr::MediaClock::now());
            const bool due=cadence<=nr::MediaClock::duration::zero();
            // For WGC, a new capture or a completed encode wakes the host
            // immediately. DXGI duplication has no waitable capture handle.
            const auto delay=due?(captureWake?nr::MediaClock::duration(20ms):nr::MediaClock::duration(1ms)):cadence;
            wait.Wait(source->EncoderWakeHandle(),due?captureWake:nullptr,delay);
        }
        if(!session.stop)finish(ConnectionLost);
    }catch(const std::bad_alloc&){finish(E_OUTOFMEMORY);}
     catch(...){finish(E_FAIL);}
}

void view_worker(NrMedia& session,HWND window,std::promise<HRESULT> init) noexcept {
    bool announced=false;
    auto finish=[&](HRESULT hr){if(!announced){init.set_value(hr);announced=true;}session.error.store(hr);};
    try {
        Runtime runtime;
        if(FAILED(runtime.mf)){finish(runtime.mf);return;}
        auto settings=nr::EncoderSettings{session.info.width,session.info.height,session.info.fps,session.info.bitrate,static_cast<nr::VideoCodec>(session.info.codec)};
        ComPtr<ID3D11Device> device;
        HRESULT hr=D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT|D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            nullptr,0,D3D11_SDK_VERSION,&device,nullptr,nullptr);
        if(FAILED(hr)){finish(hr);return;}
        std::unique_ptr<nr::VideoDecoder> decoder;
        hr=nr::VideoDecoder::Create(device.Get(),settings,decoder);
        if(FAILED(hr)){finish(hr);return;}
        nr::SwapChainOutput output;
        hr=output.Initialize(device.Get(),window,settings.codec);
        if(FAILED(hr)){finish(hr);return;}
        auto wake=std::shared_ptr<void>(CreateEventW(nullptr,FALSE,FALSE,nullptr),
            [](void* event){if(event)CloseHandle(event);});
        if(!wake){finish(HRESULT_FROM_WIN32(GetLastError()));return;}
        session.peer->SetReceiveWake([wake]{SetEvent(wake.get());});
        struct Unbind{
            nr::RtcPeer& peer;
            ~Unbind(){peer.SetReceiveWake({});}
        } unbind{*session.peer};
        init.set_value(S_OK);announced=true;
        hr=await_peer(session);
        if(FAILED(hr)){if(!session.stop)finish(hr);return;}
        session.peer->RequestKeyframe();
        auto last_open=std::chrono::steady_clock::now();
        auto last_reset=last_open-10s;
        nr::DecodedFrame pending;
        nr::MediaClock::time_point decoded_at{};
        auto clear_pending=[&]{
            if(pending.texture)session.timing.Superseded();
            pending={};decoded_at={};
        };
        auto reset_decoder=[&]() -> HRESULT {
            if(std::chrono::steady_clock::now()-last_reset<1s)return MF_E_INVALID_STREAM_DATA;
            last_reset=std::chrono::steady_clock::now();
            clear_pending();
            session.peer->ResetReceive();
            decoder.reset();
            return nr::VideoDecoder::Create(device.Get(),settings,decoder);
        };
        while(session.Running() && IsWindow(window)) {
            if(session.peer->IsOpen())last_open=std::chrono::steady_clock::now();
            else if(std::chrono::steady_clock::now()-last_open>5s){finish(ConnectionLost);return;}
            // Decode every reference in order, but retain only the freshest
            // decoded image. If the display is busy, a later frame replaces
            // that image; the last update is never thrown away just because
            // the preceding swap-chain presentation is still outstanding.
            for(unsigned received=0;received<6;++received){
                nr::EncodedAccessUnit packet;
                if(!session.peer->Receive(packet,0ms))break;
                session.timing.Observe(nr::MediaStage::ReceiveQueue,packet.received_at);
                const auto decode_start=nr::MediaClock::now();
                auto drain=[&]() -> HRESULT {
                    for(unsigned i=0;i<12;++i){
                        session.failure_stage=2;
                        nr::DecodedFrame frame;
                        const auto decoded=decoder->Poll(frame);
                        if(decoded==S_FALSE)return S_OK;
                        if(FAILED(decoded))return decoded;
                        session.failure_stage=3;
                        if(frame.width!=settings.width||frame.height!=settings.height)return MF_E_INVALIDMEDIATYPE;
                        if(pending.texture)session.timing.Superseded();
                        pending=std::move(frame);decoded_at=nr::MediaClock::now();
                    }
                    return S_OK;
                };
                session.failure_stage=1;
                hr=decoder->Submit(packet);
                if(hr==S_FALSE){
                    hr=drain();
                    if(SUCCEEDED(hr))hr=decoder->Submit(packet);
                }
                if(hr==S_OK)hr=drain();
                session.timing.Observe(nr::MediaStage::Decode,decode_start);
                if(hr!=S_OK){
                    const auto original=hr;session.last_error=original;
                    hr=reset_decoder();
                    if(FAILED(hr)){finish(FAILED(original)?original:hr);return;}
                    break;
                }
            }
            if(pending.texture){
                NrViewport view{};
                {std::lock_guard lock(session.view_mutex);view=session.viewport;}
                session.failure_stage=4;
                const auto present_start=nr::MediaClock::now();
                hr=output.Render(pending,view,settings.fps);
                if(FAILED(hr)){finish(hr);return;}
                if(hr==S_OK){
                    session.timing.Observe(nr::MediaStage::DisplayQueue,decoded_at,present_start);
                    session.timing.Observe(nr::MediaStage::Present,present_start);
                    ++session.processed;pending={};decoded_at={};
                }else if(!output.PendingPresentation())clear_pending();
            }
            HANDLE handles[]{wake.get(),pending.texture?output.PendingPresentation():nullptr};
            const DWORD count=handles[1]?2u:1u;
            const auto ready=WaitForMultipleObjects(count,handles,FALSE,20);
            if(ready==WAIT_OBJECT_0+1&&count==2)output.PresentationReady();
            else if(ready==WAIT_FAILED){finish(HRESULT_FROM_WIN32(GetLastError()));return;}
        }
        if(!session.stop)finish(ConnectionLost);
    }catch(const std::bad_alloc&){finish(E_OUTOFMEMORY);}
     catch(...){finish(E_FAIL);}
}
bool valid_settings(const NrMediaInfo& info) {
    return info.width>=32 && info.height>=32 && info.width<=8192 && info.height<=8192 &&
        !(info.width&1) && !(info.height&1) && info.fps>=1 && info.fps<=144 &&
        info.bitrate>=1000000 && info.bitrate<=150000000 && info.audio<=1 && info.codec<=3;
}
}

NR_API int32_t nr_media_host_open(const wchar_t* display,const char* local,const char* remote,
    uint32_t fps,uint32_t bitrate,uint32_t audio,uint32_t codec,uint32_t cursorless,NrMedia** out,NrMediaInfo* info) {
    if(!display || !local || !remote || !out || !info || fps<1 || fps>144 ||
        bitrate<1000000 || bitrate>150000000 || audio>1 || codec>3||cursorless>1)return E_INVALIDARG;
    *out=nullptr;*info={};
    try{
        auto session=std::make_unique<NrMedia>();
        session->sender=true;session->info.audio=audio;session->info.codec=codec;session->info.cursorless=cursorless;
        session->peer=nr::RtcPeer::Create(true,local,remote,audio!=0,static_cast<nr::VideoCodec>(codec));
        std::promise<HRESULT> init;auto result=init.get_future();
        session->worker=std::thread(host_worker,std::ref(*session),std::wstring(display),fps,bitrate,std::move(init));
        auto hr=result.get();
        if(FAILED(hr))return hr;
        if(audio){
            std::promise<int32_t> audio_init;auto ready=audio_init.get_future();
            session->audio_worker=std::thread(nr::win::AudioWorker,std::ref(*session->peer),true,
                std::ref(session->stop),std::ref(session->muted),std::ref(session->audio_counters),std::move(audio_init));
            hr=ready.get();if(FAILED(hr))return hr;
        }
        *info=session->info;*out=session.release();return S_OK;
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}

NR_API int32_t nr_media_view_open(void* window,const char* local,const char* remote,
    const NrMediaInfo* info,NrMedia** out) {
    if(!window || !local || !remote || !info || !out || !valid_settings(*info))return E_INVALIDARG;
    *out=nullptr;
    try{
        auto session=std::make_unique<NrMedia>();session->info=*info;
        session->peer=nr::RtcPeer::Create(false,local,remote,info->audio!=0,static_cast<nr::VideoCodec>(info->codec));
        std::promise<HRESULT> init;auto result=init.get_future();
        session->worker=std::thread(view_worker,std::ref(*session),static_cast<HWND>(window),std::move(init));
        auto hr=result.get();
        if(FAILED(hr))return hr;
        if(info->audio){
            std::promise<int32_t> audio_init;auto ready=audio_init.get_future();
            session->audio_worker=std::thread(nr::win::AudioWorker,std::ref(*session->peer),false,
                std::ref(session->stop),std::ref(session->muted),std::ref(session->audio_counters),std::move(audio_init));
            // Playback failure is isolated from video. The audio track remains
            // negotiated but no audio device is written on failure.
            (void)ready.get();
        }
        *out=session.release();return S_OK;
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}

NR_API int32_t nr_media_local_description(NrMedia* media,char* output,uint32_t capacity,uint32_t* written) {
    if(!media || !output || !written || capacity<65536)return E_INVALIDARG;
    *written=0;
    try{
        auto s=media->peer->LocalDescription(5s);
        if(s.size()+1>capacity)return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
        std::memcpy(output,s.data(),s.size());output[s.size()]=0;*written=static_cast<uint32_t>(s.size());
        return S_OK;
    }catch(const std::exception&){return InvalidSdp;}catch(...){return E_FAIL;}
}
NR_API int32_t nr_media_remote_description(NrMedia* media,const char* sdp,uint32_t length) {
    if(!media || !sdp || !length || length>65536)return E_INVALIDARG;
    try{
        media->peer->SetRemoteDescription(std::string(sdp,length));return S_OK;
    }catch(const std::exception&){return InvalidSdp;}catch(...){return E_FAIL;}
}
NR_API int32_t nr_media_stats(NrMedia* media,NrMediaStats* stats) {
    if(!media || !stats)return E_INVALIDARG;
    stats->error=media->error.load();
    stats->state=FAILED(stats->error)||media->peer->Failed()?2u:(media->peer->IsOpen()?1u:0u);
    stats->frames=media->peer->Frames();stats->bytes=media->peer->Bytes();
    stats->dropped=media->peer->Drops();stats->processed=media->processed.load();
    stats->failure_stage=media->failure_stage.load();stats->last_error=media->last_error.load();
    return S_OK;
}
NR_API int32_t nr_media_timing(NrMedia* media,NrMediaTiming* timing){
    if(!media||!timing)return E_INVALIDARG;
    *timing=media->timing.Snapshot();return S_OK;
}
NR_API int32_t nr_media_viewport(NrMedia* media,const NrViewport* viewport) {
    if(!media || !viewport || media->sender)return E_INVALIDARG;
    std::lock_guard lock(media->view_mutex);media->viewport=*viewport;return S_OK;
}
NR_API int32_t nr_media_audio_probe(uint32_t capture){
    return capture<=1&&nr::win::AudioAvailable(capture!=0)?S_OK:E_FAIL;
}
NR_API int32_t nr_media_audio_stats(NrMedia* media,NrAudioStats* stats){
    if(!media||!stats)return E_INVALIDARG;
    *stats={};if(!media->info.audio)return S_OK;
    auto& c=media->audio_counters;stats->muted=media->muted?1:0;stats->error=c.error;
    stats->packets=c.packets;stats->concealed=c.concealed;stats->dropped=c.dropped+media->peer->AudioDrops();
    stats->state=stats->error?3u:media->peer->AudioOpen()&&c.Recent()?2u:1u;
    return S_OK;
}
NR_API int32_t nr_media_audio_mute(NrMedia* media,uint32_t muted){
    if(!media||media->sender||muted>1)return E_INVALIDARG;
    media->muted=muted!=0;return S_OK;
}
NR_API void nr_media_close(NrMedia* media){delete media;}
