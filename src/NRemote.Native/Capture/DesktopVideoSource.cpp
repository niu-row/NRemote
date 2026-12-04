#include "DesktopVideoSource.h"
#include <dxgi1_2.h>
#include <mferror.h>
#include <chrono>
#include <thread>
#include <new>

namespace nr {
namespace {
#define NR_TRY(expr) do { const HRESULT nr_hr_ = (expr); if (FAILED(nr_hr_)) return nr_hr_; } while (0)
}

HRESULT DesktopVideoSource::Create(const wchar_t* display_id, uint32_t fps, uint32_t bitrate,
    std::unique_ptr<DesktopVideoSource>& out,VideoCodec codec,bool cursorless) {
    out.reset();
    auto source=std::unique_ptr<DesktopVideoSource>(new DesktopVideoSource());
    NR_TRY(nr_capture_open_profile_ex(display_id,static_cast<uint32_t>(codec),cursorless?1u:0u,&source->capture_));
    NrFrame info{};
    HRESULT acquired=nr_capture_next(source->capture_,1000,&info);
    if(acquired!=S_OK&&source->Cursorless()){
        nr_capture_close(source->capture_);source->capture_=nullptr;
        NR_TRY(nr_capture_open_profile(display_id,static_cast<uint32_t>(codec),&source->capture_));
        acquired=nr_capture_next(source->capture_,1000,&info);
    }
    if(acquired!=S_OK)return FAILED(acquired)?acquired:HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    if(info.rotation!=DXGI_MODE_ROTATION_IDENTITY && info.rotation!=DXGI_MODE_ROTATION_UNSPECIFIED)
        return MF_E_INVALIDMEDIATYPE; // Rotated desktop requires the rotation stage.
    void* device=nullptr;void* texture=nullptr;
    NR_TRY(nr_capture_get_texture(source->capture_,&device,&texture));
    source->device_.Attach(static_cast<ID3D11Device*>(device));
    source->frame_.Attach(static_cast<ID3D11Texture2D*>(texture));
    ComPtr<IDXGIDevice> dxgi;
    NR_TRY(source->device_.As(&dxgi));
    ComPtr<IDXGIAdapter> adapter;
    NR_TRY(dxgi->GetAdapter(&adapter));
    DXGI_ADAPTER_DESC desc{};
    NR_TRY(adapter->GetDesc(&desc));
    source->adapter_name_=desc.Description;
    source->settings_={info.width,info.height,fps,bitrate,codec};
    NR_TRY(VideoEncoder::Create(source->device_.Get(),source->settings_,source->encoder_));
    out=std::move(source);
    return S_OK;
}

DesktopVideoSource::~DesktopVideoSource() {
    encoder_.reset();
    frame_.Reset();
    device_.Reset();
    if(capture_)nr_capture_close(capture_);
}

HRESULT DesktopVideoSource::CaptureLatest(uint32_t timeout,MediaTiming* timing) {
    const auto capture_start=MediaClock::now();
    NrFrame info{};
    const bool borrowed=Cursorless();
    // A WGC pool surface must not outlive its checked-out capture frame.
    if(borrowed)frame_.Reset();
    HRESULT hr=nr_capture_next(capture_,fresh_?0:timeout,&info);
    if(FAILED(hr))return hr;
    if(hr==S_OK){
        if(info.width!=settings_.width || info.height!=settings_.height ||
            (info.rotation!=DXGI_MODE_ROTATION_IDENTITY && info.rotation!=DXGI_MODE_ROTATION_UNSPECIFIED))
            return MF_E_TRANSFORM_STREAM_CHANGE;
        ++revision_;fresh_=true;
    }
    if(hr==S_OK||borrowed){
        void* device=nullptr;void* texture=nullptr;
        NR_TRY(nr_capture_get_texture(capture_,&device,&texture));
        ComPtr<ID3D11Device> current;
        current.Attach(static_cast<ID3D11Device*>(device));
        frame_.Attach(static_cast<ID3D11Texture2D*>(texture));
        if(current.Get()!=device_.Get())return MF_E_TRANSFORM_STREAM_CHANGE;
    }
    if(hr==S_OK&&timing)timing->Observe(MediaStage::Capture,capture_start);
    return hr;
}

HRESULT DesktopVideoSource::SubmitLatest(int64_t pts_100ns,bool force_idr,bool repeat) {
    if(!fresh_&&!force_idr&&!repeat)return S_FALSE;
    // A rejected input does not discard the last captured image. Retry it
    // or replace it with a newer image as soon as the encoder has capacity.
    const auto hr=encoder_->Submit(frame_.Get(),pts_100ns,force_idr,revision_,Cursorless());
    if(hr==S_OK)fresh_=false;
    return hr;
}

HRESULT DesktopVideoSource::Poll(EncodedAccessUnit& packet) {
    return encoder_->Poll(packet);
}
}

NR_API int32_t nr_desktop_encode_probe(const wchar_t* display_id,uint32_t fps,uint32_t bitrate,uint32_t cursorless,NrDesktopEncodeProbe* result) {
    if(!result)return E_POINTER;
    *result={};
    HRESULT com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
    if(FAILED(com)){result->error=com;return com;}
    HRESULT startup=MFStartup(MF_VERSION,MFSTARTUP_LITE);
    if(FAILED(startup)){CoUninitialize();result->error=startup;return startup;}
    struct Runtime { ~Runtime(){MFShutdown();CoUninitialize();} } runtime;
    try {
        std::unique_ptr<nr::DesktopVideoSource> source;
        result->stage=1;
        HRESULT hr=nr::DesktopVideoSource::Create(display_id,fps,bitrate,source,nr::VideoCodec::H264Main,cursorless!=0);
        if(FAILED(hr)){result->error=hr;return hr;}
        result->stage=2;
        result->width=source->Settings().width;result->height=source->Settings().height;
        wcsncpy_s(result->adapter,source->AdapterName().c_str(),_TRUNCATE);
        wcsncpy_s(result->encoder,source->EncoderName().c_str(),_TRUNCATE);
        const auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(4);
        while(std::chrono::steady_clock::now()<deadline){
            for(int i=0;i<8;++i){
                nr::EncodedAccessUnit packet;
                hr=source->Poll(packet);
                if(hr==S_FALSE)break;
                if(FAILED(hr)){result->error=hr;return hr;}
                ++result->frames_out;
                if(packet.keyframe)++result->keyframes;
                // Intentionally discard compressed desktop content; no disk/network output.
            }
            if(result->frames_out>=3 && result->keyframes>0){
                result->cursorless=source->Cursorless()?1u:0u;
                result->direct_capture=source->DirectCapture()?1u:0u;
                result->stage=3;return S_OK;
            }
            if(result->frames_in<8){
                hr=source->CaptureLatest(1);
                if(SUCCEEDED(hr))hr=source->SubmitLatest(10000000ll*result->frames_in/fps,result->frames_in==0,true);
                if(FAILED(hr)){result->error=hr;return hr;}
                if(hr==S_OK)++result->frames_in;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        }
        result->error=HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        return result->error;
    } catch(const std::bad_alloc&){result->error=E_OUTOFMEMORY;return E_OUTOFMEMORY;}
      catch(...){result->error=E_FAIL;return E_FAIL;}
}
