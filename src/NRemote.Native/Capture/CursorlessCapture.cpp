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
#include <thread>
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
    GraphicsCaptureSession session{nullptr};
    winrt::event_token closed{};
    std::shared_ptr<std::atomic<bool>> ended=std::make_shared<std::atomic<bool>>(false);
    UINT width=0,height=0;
    bool apartment=false,subscribed=false;
    ~Impl(){
        try{if(item&&subscribed)item.Closed(closed);}catch(...){}
        try{if(session)session.Close();}catch(...){}
        try{if(pool)pool.Close();}catch(...){}
        session=nullptr;pool=nullptr;item=nullptr;
        if(apartment)RoUninitialize();
    }
};
CursorlessCapture::CursorlessCapture():impl_(std::make_unique<Impl>()){}
CursorlessCapture::~CursorlessCapture()=default;
std::unique_ptr<CursorlessCapture> CursorlessCapture::Open(ID3D11Device* device,HMONITOR monitor,UINT width,UINT height) noexcept {
    try{
        auto capture=std::unique_ptr<CursorlessCapture>(new CursorlessCapture());
        auto& p=*capture->impl_;
        check_hresult(RoInitialize(RO_INIT_MULTITHREADED));p.apartment=true;
        if(!monitor||!width||!height||!GraphicsCaptureSession::IsSupported()||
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
        // Two buffers suffice for a free-threaded latest-frame consumer.
        p.pool=Direct3D11CaptureFramePool::CreateFreeThreaded(d3d,DirectXPixelFormat::B8G8R8A8UIntNormalized,2,size);
        p.session=p.pool.CreateCaptureSession(p.item);
        p.session.IsCursorCaptureEnabled(false);
        if(p.session.IsCursorCaptureEnabled())return {};
        auto ended=p.ended;
        p.closed=p.item.Closed([ended](auto const&,auto const&){ended->store(true);});p.subscribed=true;
        // Keep the operating system's capture indicator and permission policy.
        p.session.StartCapture();
        return capture;
    }catch(...){return {};}
}
HRESULT CursorlessCapture::Next(ID3D11Device* device,ID3D11DeviceContext* ctx,uint32_t timeout,
    ComPtr<ID3D11Texture2D>& output,NrFrame* info) noexcept {
    try{
        auto& p=*impl_;
        auto until=std::chrono::steady_clock::now()+std::chrono::milliseconds(timeout);
        Direct3D11CaptureFrame latest{nullptr};
        do{
            if(p.ended->load())return DXGI_ERROR_ACCESS_LOST;
            // Drop older capture buffers without queuing raw frames.
            for(int i=0;i<2;++i){
                auto frame=p.pool.TryGetNextFrame();if(!frame)break;
                if(latest)latest.Close();latest=std::move(frame);
            }
            if(latest||std::chrono::steady_clock::now()>=until)break;
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }while(true);
        if(!latest)return S_FALSE;
        auto size=latest.ContentSize();
        if(size.Width!=int32_t(p.width)||size.Height!=int32_t(p.height))return DXGI_ERROR_ACCESS_LOST;
        auto access=latest.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        ComPtr<ID3D11Texture2D> source;
        check_hresult(access->GetInterface(IID_PPV_ARGS(&source)));
        D3D11_TEXTURE2D_DESC d{};source->GetDesc(&d);
        if(d.Width!=p.width||d.Height!=p.height||d.Format!=DXGI_FORMAT_B8G8R8A8_UNORM)return DXGI_ERROR_ACCESS_LOST;
        if(!output){
            d.Usage=D3D11_USAGE_DEFAULT;d.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET;
            d.CPUAccessFlags=0;d.MiscFlags=0;
            check_hresult(device->CreateTexture2D(&d,nullptr,&output));
        }
        ctx->CopyResource(output.Get(),source.Get());
        latest.Close();
        info->width=p.width;info->height=p.height;info->accumulated_frames=1;
        return device->GetDeviceRemovedReason();
    }catch(const winrt::hresult_error& e){return e.code().value;}catch(...){return E_FAIL;}
}
}
