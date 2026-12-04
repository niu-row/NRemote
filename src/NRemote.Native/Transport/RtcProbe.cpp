#include "../../NRemote.Media/Transport/RtcPeer.h"
#include "../Codec/VideoDecoder.h"
#include "../Interop/nremote_native.h"
#include <dxgi1_2.h>
#include <mferror.h>
#include <thread>
#include <chrono>
#include <memory>
#include <cstring>
#include <new>

using namespace std::chrono_literals;
using Microsoft::WRL::ComPtr;
namespace {
#define NR_TRY(expr) do{const HRESULT nr_hr_=(expr);if(FAILED(nr_hr_))return nr_hr_;}while(0)
struct Runtime {
    HRESULT com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
    HRESULT mf=FAILED(com)?com:MFStartup(MF_VERSION,MFSTARTUP_LITE);
    ~Runtime(){if(SUCCEEDED(mf))MFShutdown();if(SUCCEEDED(com))CoUninitialize();}
};

HRESULT probe(const char* address,uint32_t width,uint32_t height,NrRtcProbe& result) {
    Runtime runtime;
    NR_TRY(runtime.mf);
    result.stage=1;
    auto sender=nr::RtcPeer::Create(true,address,address);
    auto receiver=nr::RtcPeer::Create(false,address,address);
    auto offer=sender->LocalDescription(5s);
    result.stage=2;
    // A valid offer from a different endpoint must be rejected before ICE is started.
    try {
        auto forbidden=nr::RtcPeer::Create(false,address,"192.0.2.1");
        forbidden->SetRemoteDescription(offer);
        return E_ACCESSDENIED;
    } catch(const std::invalid_argument&) {result.foreign_candidate_rejected=1;}
    receiver->SetRemoteDescription(offer);
    auto answer=receiver->LocalDescription(5s);
    sender->SetRemoteDescription(answer);
    result.stage=3;
    auto connection_deadline=std::chrono::steady_clock::now()+12s;
    while(!(sender->IsOpen() && receiver->IsOpen())) {
        if(sender->Failed() || receiver->Failed())return E_FAIL;
        if(std::chrono::steady_clock::now()>connection_deadline)return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        std::this_thread::sleep_for(10ms);
    }
    result.stage=4;
    const nr::EncoderSettings settings{width,height,60,width>=3840?50000000u:20000000u};
    ComPtr<IDXGIFactory1> factory;
    NR_TRY(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    std::unique_ptr<nr::VideoEncoder> encoder;
    std::unique_ptr<nr::VideoDecoder> decoder;
    HRESULT last=MF_E_TOPO_CODEC_NOT_FOUND;
    for(UINT i=0;;++i){
        ComPtr<IDXGIAdapter1> adapter;
        HRESULT hr=factory->EnumAdapters1(i,&adapter);
        if(hr==DXGI_ERROR_NOT_FOUND)break;
        NR_TRY(hr);
        DXGI_ADAPTER_DESC1 desc{};NR_TRY(adapter->GetDesc1(&desc));
        if(desc.Flags&DXGI_ADAPTER_FLAG_SOFTWARE)continue;
        device.Reset();context.Reset();encoder.reset();decoder.reset();
        last=D3D11CreateDevice(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT|D3D11_CREATE_DEVICE_VIDEO_SUPPORT,nullptr,0,
            D3D11_SDK_VERSION,&device,nullptr,&context);
        if(FAILED(last))continue;
        last=nr::VideoEncoder::Create(device.Get(),settings,encoder);
        if(FAILED(last))continue;
        last=nr::VideoDecoder::Create(device.Get(),settings,decoder);
        if(SUCCEEDED(last)){wcsncpy_s(result.adapter,desc.Description,_TRUNCATE);break;}
    }
    NR_TRY(last);
    if(!encoder || !decoder)return E_FAIL;
    result.stage=5;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width=width;desc.Height=height;desc.MipLevels=1;desc.ArraySize=1;desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc.Count=1;desc.Usage=D3D11_USAGE_DEFAULT;desc.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> source,target;
    NR_TRY(device->CreateTexture2D(&desc,nullptr,&source));
    NR_TRY(device->CreateTexture2D(&desc,nullptr,&target));
    ComPtr<ID3D11RenderTargetView> surface;
    NR_TRY(device->CreateRenderTargetView(source.Get(),nullptr,&surface));
    std::unique_ptr<nr::VideoOutput> renderer;
    auto deadline=std::chrono::steady_clock::now()+6s;
    uint32_t submitted=0;
    bool force_idr=true;
    auto next=std::chrono::steady_clock::now();
    result.stage=6;
    while(std::chrono::steady_clock::now()<deadline) {
        nr::EncodedAccessUnit packet;
        for(int i=0;i<8;++i){
            HRESULT hr=encoder->Poll(packet);
            if(hr==S_FALSE)break;
            NR_TRY(hr);
            ++result.encoded;
            if(!sender->Send(std::move(packet)))return E_FAIL;
        }
        for(int i=0;i<8;++i) {
            if(!receiver->Receive(packet,0ms))break;
            ++result.received;
            auto hr=decoder->Submit(packet);
            NR_TRY(hr);
            if(hr!=S_OK)return E_UNEXPECTED;
            for(int n=0;n<8;++n) {
                nr::DecodedFrame frame;
                hr=decoder->Poll(frame);
                if(hr==S_FALSE)break;
                NR_TRY(hr);
                ++result.decoded;
                if(!renderer)NR_TRY(nr::VideoOutput::Create(device.Get(),frame.width,frame.height,width,height,60,renderer));
                NR_TRY(renderer->Render(frame,target.Get()));
                ++result.rendered;
            }
        }
        if(result.rendered>=8 && result.foreign_candidate_rejected) {
            result.stage=7;result.bytes=receiver->Bytes();return S_OK;
        }
        auto now=std::chrono::steady_clock::now();
        if(now>=next && submitted<60) {
            const float color[4]={0.1f,submitted%2?0.7f:0.2f,0.8f,1.0f};
            context->ClearRenderTargetView(surface.Get(),color);
            force_idr=force_idr || sender->TakeKeyframeRequest() || submitted==30;
            HRESULT hr=encoder->Submit(source.Get(),10000000ll*submitted/60,force_idr);
            NR_TRY(hr);
            if(hr==S_OK){++submitted;force_idr=false;}
            next=now+16ms;
        }
        std::this_thread::sleep_for(1ms);
    }
    result.bytes=receiver->Bytes();
    return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
}
}

NR_API int32_t nr_rtc_video_probe(const char* address,uint32_t width,uint32_t height,NrRtcProbe* result) {
    if(!result || !address)return E_INVALIDARG;
    *result={};
    try {result->error=probe(address,width,height,*result);return result->error;}
    catch(const std::exception& ex){
        strncpy_s(result->detail,ex.what(),_TRUNCATE);result->error=E_FAIL;return E_FAIL;
    }catch(...){result->error=E_FAIL;return E_FAIL;}
}
