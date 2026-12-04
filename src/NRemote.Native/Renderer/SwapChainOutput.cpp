#include "SwapChainOutput.h"
#include <algorithm>
#include <cmath>

namespace nr {
namespace {
#define NR_TRY(expr) do { const HRESULT nr_hr_ = (expr); if (FAILED(nr_hr_)) return nr_hr_; } while (0)
}
bool SwapChainOutput::HdrWindow(HWND window) noexcept{
    if(!window||!IsWindow(window))return false;
    auto monitor=MonitorFromWindow(window,MONITOR_DEFAULTTONEAREST);
    ComPtr<IDXGIFactory1> factory;if(FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))return false;
    for(UINT i=0;;++i){
        ComPtr<IDXGIAdapter1> adapter;if(FAILED(factory->EnumAdapters1(i,&adapter)))break;
        for(UINT j=0;;++j){
            ComPtr<IDXGIOutput> output;if(FAILED(adapter->EnumOutputs(j,&output)))break;
            ComPtr<IDXGIOutput6> output6;if(FAILED(output.As(&output6)))continue;
            DXGI_OUTPUT_DESC1 desc{};
            if(SUCCEEDED(output6->GetDesc1(&desc))&&desc.AttachedToDesktop&&desc.Monitor==monitor)
                return desc.BitsPerColor>=10&&desc.ColorSpace==DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
        }
    }
    return false;
}
HRESULT SwapChainOutput::Initialize(ID3D11Device* device, HWND window,VideoCodec codec) {
    if(!device || !IsWindow(window))return E_INVALIDARG;
    if(IsHdr(codec)&&!HdrWindow(window))return DXGI_ERROR_UNSUPPORTED;
    window_=window;device_=device;codec_=codec;
    return S_OK;
}

HRESULT SwapChainOutput::Resize(uint32_t w,uint32_t h) {
    output_.reset();
    if(!swap_chain_) {
        ComPtr<IDXGIDevice> dxgi;
        NR_TRY(device_.As(&dxgi));
        ComPtr<IDXGIAdapter> adapter;
        NR_TRY(dxgi->GetAdapter(&adapter));
        ComPtr<IDXGIFactory2> factory;
        NR_TRY(adapter->GetParent(IID_PPV_ARGS(&factory)));
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width=w;desc.Height=h;desc.Format=IsHdr(codec_)?DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count=1;desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount=2;desc.Scaling=DXGI_SCALING_STRETCH;
        desc.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD;desc.AlphaMode=DXGI_ALPHA_MODE_IGNORE;
        desc.Flags=DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
        NR_TRY(factory->CreateSwapChainForHwnd(device_.Get(),window_,&desc,nullptr,nullptr,&swap_chain_));
        factory->MakeWindowAssociation(window_,DXGI_MWA_NO_ALT_ENTER);
        ComPtr<IDXGISwapChain2> swap2;
        NR_TRY(swap_chain_.As(&swap2));
        NR_TRY(swap2->SetMaximumFrameLatency(1));
        latency_=swap2->GetFrameLatencyWaitableObject();
        if(!latency_)return E_FAIL;
    } else {
        NR_TRY(swap_chain_->ResizeBuffers(0,w,h,DXGI_FORMAT_UNKNOWN,DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT));
    }
    if(IsHdr(codec_)){
        ComPtr<IDXGISwapChain3> swap3;NR_TRY(swap_chain_.As(&swap3));
        UINT support=0;NR_TRY(swap3->CheckColorSpaceSupport(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020,&support));
        if(!(support&DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT))return DXGI_ERROR_UNSUPPORTED;
        NR_TRY(swap3->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020));
    }
    width_=w;height_=h;
    return S_OK;
}

HRESULT SwapChainOutput::Render(const DecodedFrame& frame,const NrViewport& view,uint32_t fps) {
    blocked_=false;
    if(frame.codec!=codec_)return E_INVALIDARG;
    if(IsHdr(codec_)){
        auto now=std::chrono::steady_clock::now();
        if(now-last_check_>std::chrono::milliseconds(500)){
            if(!HdrWindow(window_))return DXGI_ERROR_ACCESS_LOST;
            last_check_=now;
        }
    }
    RECT client{};
    if(!GetClientRect(window_,&client))return HRESULT_FROM_WIN32(GetLastError());
    auto w=static_cast<uint32_t>(client.right),h=static_cast<uint32_t>(client.bottom);
    if(!w || !h)return S_FALSE;
    if(w>16384 || h>16384)return E_INVALIDARG;
    if(!swap_chain_ || w!=width_ || h!=height_)NR_TRY(Resize(w,h));
    if(!output_ || frame.width!=frame_width_ || frame.height!=frame_height_) {
        NR_TRY(VideoOutput::Create(device_.Get(),frame.width,frame.height,w,h,fps,output_,codec_));
        frame_width_=frame.width;frame_height_=frame.height;
    }
    RECT src{0,0,static_cast<LONG>(frame.width),static_cast<LONG>(frame.height)};
    RECT dst{0,0,static_cast<LONG>(w),static_cast<LONG>(h)};
    if(view.width==w && view.height==h && view.frame_width==frame.width && view.frame_height==frame.height &&
       view.source_left>=0 && view.source_top>=0 && view.source_right<=src.right && view.source_bottom<=src.bottom &&
       view.source_left<view.source_right && view.source_top<view.source_bottom &&
       view.dest_left>=0 && view.dest_top>=0 && view.dest_right<=dst.right && view.dest_bottom<=dst.bottom &&
       view.dest_left<view.dest_right && view.dest_top<view.dest_bottom) {
        src={view.source_left,view.source_top,view.source_right,view.source_bottom};
        dst={view.dest_left,view.dest_top,view.dest_right,view.dest_bottom};
    } else {
        const double fit=(std::min)(double(w)/frame.width,double(h)/frame.height);
        const LONG dw=(std::max)(1L,static_cast<LONG>(std::round(frame.width*fit)));
        const LONG dh=(std::max)(1L,static_cast<LONG>(std::round(frame.height*fit)));
        dst={(static_cast<LONG>(w)-dw)/2,(static_cast<LONG>(h)-dh)/2,
             (static_cast<LONG>(w)+dw)/2,(static_cast<LONG>(h)+dh)/2};
    }
    if(!permit_){
        const auto ready=WaitForSingleObject(latency_,0);
        if(ready==WAIT_TIMEOUT){blocked_=true;return S_FALSE;}
        if(ready!=WAIT_OBJECT_0)return HRESULT_FROM_WIN32(GetLastError());
        permit_=true;
    }
    ComPtr<ID3D11Texture2D> target;
    NR_TRY(swap_chain_->GetBuffer(0,IID_PPV_ARGS(&target)));
    NR_TRY(output_->Render(frame,target.Get(),&src,&dst));
    target.Reset();
    HRESULT hr=swap_chain_->Present(0,0);
    permit_=false;
    return hr==DXGI_STATUS_OCCLUDED?S_FALSE:hr;
}
}
