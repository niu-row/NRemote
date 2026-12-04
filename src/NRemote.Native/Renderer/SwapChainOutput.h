#pragma once
#include "../Codec/VideoDecoder.h"
#include "../Interop/nremote_native.h"
#include <dxgi1_6.h>
#include <chrono>

namespace nr {
class SwapChainOutput final {
public:
    SwapChainOutput()=default;
    ~SwapChainOutput(){if(latency_)CloseHandle(latency_);}
    SwapChainOutput(const SwapChainOutput&)=delete;
    SwapChainOutput& operator=(const SwapChainOutput&)=delete;
    HRESULT Initialize(ID3D11Device* device, HWND window,VideoCodec codec=VideoCodec::H264Main);
    static bool HdrWindow(HWND window) noexcept;
    HANDLE PendingPresentation()const noexcept{return blocked_?latency_:nullptr;}
    void PresentationReady()noexcept{permit_=true;blocked_=false;}
    HRESULT Render(const DecodedFrame& frame, const NrViewport& viewport, uint32_t fps);
private:
    HRESULT Resize(uint32_t width, uint32_t height);
    HWND window_ = nullptr;
    HANDLE latency_=nullptr;
    bool permit_=false,blocked_=false;
    VideoCodec codec_=VideoCodec::H264Main;
    std::chrono::steady_clock::time_point last_check_{};
    ComPtr<ID3D11Device> device_;
    ComPtr<IDXGISwapChain1> swap_chain_;
    std::unique_ptr<VideoOutput> output_;
    uint32_t width_=0,height_=0,frame_width_=0,frame_height_=0;
};
}
