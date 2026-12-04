#include "CursorlessCapture.h"
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <roapi.h>
#include <d3d10.h>
#include <atomic>
#include <chrono>
#include <stdexcept>

namespace nr {
using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
using Microsoft::WRL::ComPtr;

struct CursorlessCapture::Impl {
    GraphicsCaptureItem item{nullptr};
    Direct3D11CaptureFramePool pool{nullptr};
    Direct3D11CaptureFrame held{nullptr};
    GraphicsCaptureSession session{nullptr};
    struct Wake {
        HANDLE event=CreateEventW(nullptr,FALSE,FALSE,nullptr);
        std::atomic<bool> ended{false};
        ~Wake(){if(event)CloseHandle(event);}
    };
    winrt::event_token closed{},arrived{};
    std::shared_ptr<Wake> wake=std::make_shared<Wake>();
    UINT width=0,height=0;
    bool apartment=false,subscribed=false,frame_subscribed=false;
    ~Impl(){
        try{if(pool&&frame_subscribed)pool.FrameArrived(arrived);}catch(...){}
        try{if(item&&subscribed)item.Closed(closed);}catch(...){}
        try{if(session)session.Close();}catch(...){}
        try{if(held)held.Close();}catch(...){}
        held=nullptr;
        try{if(pool)pool.Close();}catch(...){}
        session=nullptr;pool=nullptr;item=nullptr;
        if(apartment)RoUninitialize();
    }
};
CursorlessCapture::CursorlessCapture():impl_(std::make_unique<Impl>()){}
CursorlessCapture::~CursorlessCapture()=default;
HANDLE CursorlessCapture::WakeHandle()const noexcept{return impl_->wake->event;}
std::unique_ptr<CursorlessCapture> CursorlessCapture::Open(ID3D11Device* device,HMONITOR monitor,UINT width,UINT height) noexcept {
    try{
        auto capture=std::unique_ptr<CursorlessCapture>(new CursorlessCapture());
        auto& p=*capture->impl_;
        check_hresult(RoInitialize(RO_INIT_MULTITHREADED));p.apartment=true;
        if(!p.wake->event||!monitor||!width||!height||!GraphicsCaptureSession::IsSupported()||
            !winrt::Windows::Foundation::Metadata::ApiInformation::IsPropertyPresent(
                L"Windows.Graphics.Capture.GraphicsCaptureSession",L"IsCursorCaptureEnabled"))return {};
        auto factory=get_activation_factory<GraphicsCaptureItem,IGraphicsCaptureItemInterop>();
        check_hresult(factory->CreateForMonitor(monitor,guid_of<GraphicsCaptureItem>(),put_abi(p.item)));
        auto size=p.item.Size();
        if(size.Width!=int32_t(width)||size.Height!=int32_t(height))return {};
        p.width=width;p.height=height;
        ComPtr<ID3D10Multithread> multithread;
        check_hresult(device->QueryInterface(IID_PPV_ARGS(&multithread)));
        multithread->SetMultithreadProtected(TRUE);
        ComPtr<IDXGIDevice> dxgi;check_hresult(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
        winrt::com_ptr<::IInspectable> bridge;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(),bridge.put()));
        auto d3d=bridge.as<IDirect3DDevice>();
        // One frame remains checked out while the encoder consumes its
        // texture; the other two allow capture to continue and stay fresh.
        p.pool=Direct3D11CaptureFramePool::CreateFreeThreaded(d3d,DirectXPixelFormat::B8G8R8A8UIntNormalized,3,size);
        p.session=p.pool.CreateCaptureSession(p.item);
        p.session.IsCursorCaptureEnabled(false);
        if(p.session.IsCursorCaptureEnabled())return {};
        auto wake=p.wake;
        p.closed=p.item.Closed([wake](auto const&,auto const&){wake->ended=true;SetEvent(wake->event);});p.subscribed=true;
        p.arrived=p.pool.FrameArrived([wake](auto const&,auto const&){SetEvent(wake->event);});p.frame_subscribed=true;
        // Keep the operating system's capture indicator and permission policy.
        p.session.StartCapture();
        return capture;
    }catch(...){return {};}
}
HRESULT CursorlessCapture::Next(ID3D11Device* device,uint32_t timeout,
    ComPtr<ID3D11Texture2D>& output,NrFrame* info) noexcept {
    try{
        auto& p=*impl_;
        auto until=std::chrono::steady_clock::now()+std::chrono::milliseconds(timeout);
        Direct3D11CaptureFrame latest{nullptr};
        do{
            if(p.wake->ended)return DXGI_ERROR_ACCESS_LOST;
            // Drop older capture buffers without queuing raw frames.
            for(int i=0;i<2;++i){
                auto frame=p.pool.TryGetNextFrame();if(!frame)break;
                if(latest)latest.Close();latest=std::move(frame);
            }
            if(latest)break;
            const auto remaining=until-std::chrono::steady_clock::now();
            if(remaining<=std::chrono::steady_clock::duration::zero())break;
            const auto delay=std::chrono::ceil<std::chrono::milliseconds>(remaining).count();
            const auto waited=WaitForSingleObject(p.wake->event,static_cast<DWORD>(delay));
            if(waited==WAIT_FAILED)return HRESULT_FROM_WIN32(GetLastError());
            if(waited==WAIT_TIMEOUT)break;
        }while(true);
        if(!latest)return S_FALSE;
        auto size=latest.ContentSize();
        if(size.Width!=int32_t(p.width)||size.Height!=int32_t(p.height))return DXGI_ERROR_ACCESS_LOST;
        auto access=latest.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        ComPtr<ID3D11Texture2D> source;
        check_hresult(access->GetInterface(IID_PPV_ARGS(&source)));
        D3D11_TEXTURE2D_DESC d{};source->GetDesc(&d);
        if(d.Width!=p.width||d.Height!=p.height||d.Format!=DXGI_FORMAT_B8G8R8A8_UNORM)return DXGI_ERROR_ACCESS_LOST;
        // Retain the capture frame, not just its texture. The encoder
        // submits GPU conversion on this same D3D device before the frame
        // is returned to the pool. No application-owned full-frame copy.
        // DesktopVideoSource drops its borrowed texture before Next(),
        // and the encoder never caches views of a borrowed surface.
        output.Reset();
        if(p.held)p.held.Close();
        p.held=std::move(latest);
        output=std::move(source);
        info->width=p.width;info->height=p.height;info->accumulated_frames=1;
        return device->GetDeviceRemovedReason();
    }catch(const winrt::hresult_error& e){return e.code().value;}catch(...){return E_FAIL;}
}
}
