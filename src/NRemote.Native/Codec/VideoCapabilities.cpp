#include "../Interop/nremote_native.h"
#include "VideoEncoder.h"
#include "D3D11HevcDecoder.h"
#include <dxgi1_6.h>
#include "../Renderer/SwapChainOutput.h"
#include <mferror.h>

using Microsoft::WRL::ComPtr;
namespace {
struct Runtime{
    HRESULT com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
    HRESULT mf=(SUCCEEDED(com)||com==RPC_E_CHANGED_MODE)?MFStartup(MF_VERSION,MFSTARTUP_LITE):com;
    ~Runtime(){if(SUCCEEDED(mf))MFShutdown();if(SUCCEEDED(com))CoUninitialize();}
};
HRESULT device(IDXGIAdapter* adapter,ComPtr<ID3D11Device>& result){
    return D3D11CreateDevice(adapter,adapter?D3D_DRIVER_TYPE_UNKNOWN:D3D_DRIVER_TYPE_HARDWARE,nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT|D3D11_CREATE_DEVICE_VIDEO_SUPPORT,nullptr,0,D3D11_SDK_VERSION,&result,nullptr,nullptr);
}
}
NR_API uint32_t nr_video_decode(uint32_t width,uint32_t height,uint32_t codec,void* window){
    try{
        ComPtr<ID3D11Device> d;
        auto profile=static_cast<nr::VideoCodec>(codec);
        if(!nr::IsHevc(profile)||(nr::IsHdr(profile)&&!nr::SwapChainOutput::HdrWindow(static_cast<HWND>(window))))return 0;
        if(FAILED(device(nullptr,d))||!nr::D3D11HevcDecoder::Supported(d.Get(),width,height,profile))return 0;
        std::unique_ptr<nr::VideoOutput> output;
        return SUCCEEDED(nr::VideoOutput::Create(d.Get(),width,height,width,height,60,output,profile))?1u:0u;
    }catch(...){return 0;}
}
NR_API uint32_t nr_video_encode(const wchar_t* display,uint32_t width,uint32_t height,uint32_t codec){
    auto profile=static_cast<nr::VideoCodec>(codec);
    if(!display||!display[0]||!nr::IsHevc(profile))return 0;
    try{
        Runtime runtime;if(FAILED(runtime.mf))return 0;
        ComPtr<IDXGIFactory1> factory;if(FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))return 0;
        for(UINT i=0;;++i){
            ComPtr<IDXGIAdapter1> adapter;if(FAILED(factory->EnumAdapters1(i,&adapter)))break;
            DXGI_ADAPTER_DESC1 ad{};if(FAILED(adapter->GetDesc1(&ad))||(ad.Flags&DXGI_ADAPTER_FLAG_SOFTWARE))continue;
            for(UINT j=0;;++j){
                ComPtr<IDXGIOutput> output;if(FAILED(adapter->EnumOutputs(j,&output)))break;
                DXGI_OUTPUT_DESC desc{};
                if(FAILED(output->GetDesc(&desc))||!desc.AttachedToDesktop||_wcsicmp(display,desc.DeviceName))continue;
                if(nr::IsHdr(profile)){
                    ComPtr<IDXGIOutput6> output6;DXGI_OUTPUT_DESC1 colour{};
                    if(FAILED(output.As(&output6))||FAILED(output6->GetDesc1(&colour))||
                        colour.BitsPerColor<10||colour.ColorSpace!=DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020)return 0;
                }
                ComPtr<ID3D11Device> d;if(FAILED(device(adapter.Get(),d)))return 0;
                std::unique_ptr<nr::VideoEncoder> encoder;
                return SUCCEEDED(nr::VideoEncoder::Create(d.Get(),{width,height,60,20000000,profile},encoder))?1u:0u;
            }
        }
        return 0;
    }catch(...){return 0;}
}
