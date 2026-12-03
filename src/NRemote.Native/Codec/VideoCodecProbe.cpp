#include "nremote_native.h"
#include "VideoEncoder.h"
#include "../../NRemote.Media/Codec/VideoBitstream.h"
#include "VideoDecoder.h"
#include <Windows.h>
#include <dxgi1_2.h>
#include <mferror.h>
#include <chrono>
#include <thread>
#include <new>
#include <vector>
#include <cmath>

using Microsoft::WRL::ComPtr;
using namespace std::chrono_literals;

namespace {
struct Runtime {
    HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT mf = FAILED(com) ? com : MFStartup(MF_VERSION, MFSTARTUP_LITE);
    ~Runtime() { if (SUCCEEDED(mf)) MFShutdown(); if (SUCCEEDED(com)) CoUninitialize(); }
};

HRESULT attempt(IDXGIAdapter1* adapter, const nr::EncoderSettings& settings, NrVideoCodecProbe& result, bool loopback) {
    result.stage = 1;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    HRESULT hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
        nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context);
    if (FAILED(hr)) return hr;
    result.stage = 2;
    std::unique_ptr<nr::VideoEncoder> encoder;
    hr = nr::VideoEncoder::Create(device.Get(), settings, encoder);
    if (FAILED(hr)) return hr;
    wcsncpy_s(result.encoder, encoder->Name().c_str(), _TRUNCATE);
    result.stage = 3;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width=settings.width; desc.Height=settings.height; desc.MipLevels=1; desc.ArraySize=1;
    desc.Format=nr::IsHdr(settings.codec)?DXGI_FORMAT_R16G16B16A16_FLOAT:DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count=1;
    desc.Usage=D3D11_USAGE_DEFAULT; desc.BindFlags=D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> texture;
    hr=device->CreateTexture2D(&desc,nullptr,&texture);
    if (FAILED(hr)) return hr;
    ComPtr<ID3D11RenderTargetView> view;
    hr=device->CreateRenderTargetView(texture.Get(),nullptr,&view);
    if (FAILED(hr)) return hr;
    std::unique_ptr<nr::VideoDecoder> decoder;
    std::unique_ptr<nr::VideoOutput> renderer;
    ComPtr<ID3D11Texture2D> render_target;
    if (loopback) {
        result.stage=6;
        hr=nr::VideoDecoder::Create(device.Get(),settings,decoder);
        if (FAILED(hr)) return hr;
        wcsncpy_s(result.decoder,decoder->Name().c_str(),_TRUNCATE);
        auto target_desc=desc;if(nr::IsHdr(settings.codec))target_desc.Format=DXGI_FORMAT_R10G10B10A2_UNORM;
        hr=device->CreateTexture2D(&target_desc,nullptr,&render_target);
        if (FAILED(hr)) return hr;
    }
    auto drain_decoder = [&]() -> HRESULT {
        if (!decoder) return S_OK;
        for (int i=0;i<8;++i) {
            nr::DecodedFrame frame;
            HRESULT decoded=decoder->Poll(frame);
            if (decoded==S_FALSE) return S_OK;
            if (FAILED(decoded)) return decoded;
            ++result.decoded_frames;
            if (!renderer) {
                decoded=nr::VideoOutput::Create(device.Get(),frame.width,frame.height,
                    settings.width,settings.height,settings.fps,renderer,settings.codec);
                if (FAILED(decoded)) return decoded;
            }
            decoded=renderer->Render(frame,render_target.Get());
            if (FAILED(decoded)) return decoded;
            if(nr::Is444(settings.codec)&&result.rendered_frames==0){
                D3D11_TEXTURE2D_DESC read{};frame.texture->GetDesc(&read);
                read.ArraySize=1;read.MipLevels=1;read.Usage=D3D11_USAGE_STAGING;
                read.BindFlags=0;read.CPUAccessFlags=D3D11_CPU_ACCESS_READ;read.MiscFlags=0;
                ComPtr<ID3D11Texture2D> copy;
                decoded=device->CreateTexture2D(&read,nullptr,&copy);if(FAILED(decoded))return decoded;
                context->CopySubresourceRegion(copy.Get(),0,0,0,0,frame.texture.Get(),frame.subresource,nullptr);
                D3D11_MAPPED_SUBRESOURCE map{};decoded=context->Map(copy.Get(),0,D3D11_MAP_READ,0,&map);if(FAILED(decoded))return decoded;
                const unsigned y=(std::min)(32u,settings.height-1);
                auto row=reinterpret_cast<const uint32_t*>(static_cast<const uint8_t*>(map.pData)+size_t(frame.source_y+y)*map.RowPitch)+frame.source_x;
                uint64_t delta=0;unsigned pairs=0;
                const unsigned end=(std::min)(224u,settings.width);
                for(unsigned x=settings.width>64?32u:0u;x+1<end;x+=2){delta+=std::abs(int(row[x]&1023)-int(row[x+1]&1023));++pairs;}
                context->Unmap(copy.Get(),0);
                if(!pairs||delta/pairs<100)return MF_E_INVALID_STREAM_DATA;
            }
            ++result.rendered_frames;
        }
        return S_OK;
    };
    // Isolate pixel-scale chroma detail with alternating red/blue columns.
    // Readback is limited to the generated test surface, never real desktop pixels.
    std::vector<uint32_t> pattern;
    if(nr::Is444(settings.codec)){
        pattern.resize(size_t(settings.width)*settings.height);
        for(size_t i=0;i<pattern.size();++i)pattern[i]=(i%settings.width&1)?0xffff0000u:0xff0000ffu;
    }
    const auto deadline=std::chrono::steady_clock::now()+4s;
    result.stage=loopback?7:4;
    while (std::chrono::steady_clock::now()<deadline) {
        nr::EncodedAccessUnit packet;
        for (int i=0;i<8;++i) {
            hr=encoder->Poll(packet);
            if (hr==S_FALSE) break;
            if (FAILED(hr)) return hr;
            ++result.frames_out;
            result.bytes += static_cast<uint32_t>(packet.annex_b.size());
            if (packet.keyframe) ++result.keyframes;
            if (decoder) {
                hr=decoder->Submit(packet);
                if (hr==S_FALSE) {
                    hr=drain_decoder();
                    if (FAILED(hr)) return hr;
                    hr=decoder->Submit(packet);
                }
                if (hr!=S_OK) return FAILED(hr)?hr:E_UNEXPECTED;
                hr=drain_decoder();
                if (FAILED(hr)) return hr;
            }
        }
        if (result.frames_out>=3 && result.keyframes>0 && (!loopback || result.rendered_frames>=3)) {
            result.stage=loopback?8:5;
            return S_OK;
        }
        if (result.frames_in<8) {
            const float color[4]={nr::IsHdr(settings.codec)?8.0f:0.15f, (result.frames_in%2) ? 0.7f : 0.2f, 0.85f,1.0f};
            if(!pattern.empty())context->UpdateSubresource(texture.Get(),0,nullptr,pattern.data(),settings.width*4,0);
            else context->ClearRenderTargetView(view.Get(),color);
            hr=encoder->Submit(texture.Get(), (10000000ll*result.frames_in)/settings.fps, result.frames_in==0);
            if (FAILED(hr)) return hr;
            if (hr==S_OK) ++result.frames_in;
        }
        std::this_thread::sleep_for(2ms);
    }
    return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
}
}

static int32_t probe(uint32_t width,uint32_t height,uint32_t fps,uint32_t bitrate,NrVideoCodecProbe* result, bool loopback,nr::VideoCodec codec) {
    if (!result) return E_POINTER;
    *result={};
    if(!nr::ValidCodec(codec))return E_INVALIDARG;
    try {
        Runtime runtime;
        if (FAILED(runtime.mf)) { result->error=runtime.mf; return runtime.mf; }
        ComPtr<IDXGIFactory1> factory;
        HRESULT hr=CreateDXGIFactory1(IID_PPV_ARGS(&factory));
        if (FAILED(hr)) { result->error=hr; return hr; }
        HRESULT last=MF_E_TOPO_CODEC_NOT_FOUND;
        for (UINT index=0;;++index) {
            ComPtr<IDXGIAdapter1> adapter;
            hr=factory->EnumAdapters1(index,&adapter);
            if (hr==DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(hr)) { result->error=hr; return hr; }
            DXGI_ADAPTER_DESC1 desc{};
            if (FAILED(adapter->GetDesc1(&desc)) || (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)) continue;
            NrVideoCodecProbe candidate{};
            wcsncpy_s(candidate.adapter,desc.Description,_TRUNCATE);
            last=attempt(adapter.Get(), {width,height,fps,bitrate,codec},candidate,loopback);
            candidate.error=last;
            if (SUCCEEDED(last)) { *result=candidate; return S_OK; }
            if (candidate.stage>=result->stage) *result=candidate;
        }
        if (result->stage==0) result->error=last;
        return last;
    } catch (const std::bad_alloc&) { result->error=E_OUTOFMEMORY; return E_OUTOFMEMORY; }
      catch (...) { result->error=E_FAIL; return E_FAIL; }
}

NR_API int32_t nr_video_codec_probe(uint32_t width,uint32_t height,uint32_t fps,uint32_t bitrate,uint32_t codec,
    uint32_t loopback,NrVideoCodecProbe* result) {
    return probe(width,height,fps,bitrate,result,loopback!=0,static_cast<nr::VideoCodec>(codec));
}
