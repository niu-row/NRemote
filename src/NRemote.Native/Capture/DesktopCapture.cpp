#include "nremote_native.h"
#include <Windows.h>
#include <dxgi1_6.h>
#include "../../NRemote.Media/Codec/VideoBitstream.h"
#include <chrono>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <algorithm>
#include <vector>
#include <cstring>
#include <wrl/client.h>
#include <memory>
#include <new>
#include <cwchar>
#include "CursorlessCapture.h"

using Microsoft::WRL::ComPtr;

namespace {
#define NR_CAPTURE_TRY(expr) do { const HRESULT hr_=(expr); if(FAILED(hr_))return hr_; } while(0)

// DXGI can supply a separate hardware cursor, including frames which contain
// only pointer changes. Keep a clean GPU desktop and composite the cursor into
// a second GPU texture; never read the desktop back to the CPU.
constexpr char pointer_shader[]=R"HLSL(
Texture2D<float4> desktop : register(t0);
Texture2D<uint> cursorImage : register(t1);
cbuffer PointerData : register(b0) { int2 origin; uint kind; uint hdr; };
float4 vertex(uint id:SV_VertexID) : SV_Position {
    float2 p=float2((id<<1)&2,id&2);
    return float4(p*float2(2,-2)+float2(-1,1),0,1);
}
float3 linearize(float3 c) {
    return lerp(c/12.92,pow((c+0.055)/1.055,2.4),step(0.04045,c));
}
float3 toSrgb(float3 c) {
    c=saturate(c);
    return lerp(c*12.92,1.055*pow(c,1.0/2.4)-0.055,step(0.0031308,c));
}
float4 pixel(float4 pos:SV_Position) : SV_Target {
    int2 xy=int2(pos.xy);
    float4 bg=desktop.Load(int3(xy,0));
    uint v=cursorImage.Load(int3(xy-origin,0));
    if(kind==1) {
        bool andBit=(v&1)!=0, xorBit=(v&2)!=0;
        if(andBit&&!xorBit)return bg;
        if(andBit&&xorBit)return float4(hdr!=0?linearize(1-toSrgb(bg.rgb)):1-saturate(bg.rgb),1);
        return float4(xorBit?1:0,xorBit?1:0,xorBit?1:0,1);
    }
    uint3 rgb=uint3((v>>16)&255,(v>>8)&255,v&255);
    float3 color=float3(rgb)/255.0;
    if(kind==4 && (v>>24)!=0) {
        uint3 old=uint3(round(saturate(hdr!=0?toSrgb(bg.rgb):bg.rgb)*255));
        color=float3(old^rgb)/255.0;
    }
    if(hdr!=0)color=linearize(color);
    if(kind==2)return float4(lerp(bg.rgb,color,float(v>>24)/255.0),1);
    return float4(color,1);
}
)HLSL";

struct PointerOverlay {
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11ShaderResourceView> cursor,base_view;
    ComPtr<ID3D11RenderTargetView> target_view;
    ID3D11Texture2D* base_texture=nullptr;
    ID3D11Texture2D* output_texture=nullptr;
    D3D11_BOX previous_pointer{};
    bool composed_current=false;
    POINT position{};
    UINT width=0,height=0,type=0;
    bool visible=false;

    HRESULT Initialize(ID3D11Device* device) {
        if(vs&&ps&&constants)return S_OK;
        ComPtr<ID3DBlob> v,p;
        NR_CAPTURE_TRY(D3DCompile(pointer_shader,sizeof(pointer_shader)-1,"NRemote.Pointer",nullptr,nullptr,
            "vertex","vs_5_0",D3DCOMPILE_ENABLE_STRICTNESS|D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&v,nullptr));
        NR_CAPTURE_TRY(D3DCompile(pointer_shader,sizeof(pointer_shader)-1,"NRemote.Pointer",nullptr,nullptr,
            "pixel","ps_5_0",D3DCOMPILE_ENABLE_STRICTNESS|D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&p,nullptr));
        NR_CAPTURE_TRY(device->CreateVertexShader(v->GetBufferPointer(),v->GetBufferSize(),nullptr,&vs));
        NR_CAPTURE_TRY(device->CreatePixelShader(p->GetBufferPointer(),p->GetBufferSize(),nullptr,&ps));
        D3D11_BUFFER_DESC d{};d.ByteWidth=16;d.Usage=D3D11_USAGE_DEFAULT;d.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        return device->CreateBuffer(&d,nullptr,&constants);
    }

    HRESULT Update(ID3D11Device* device,IDXGIOutputDuplication* duplication,const DXGI_OUTDUPL_FRAME_INFO& info) {
        if(info.LastMouseUpdateTime.QuadPart!=0){
            visible=info.PointerPosition.Visible!=FALSE;position=info.PointerPosition.Position;
        }
        if(!info.PointerShapeBufferSize)return S_OK;
        constexpr UINT maxBytes=8*1024*1024;
        if(info.PointerShapeBufferSize>maxBytes)return E_INVALIDARG;
        std::vector<uint8_t> bytes(info.PointerShapeBufferSize);
        DXGI_OUTDUPL_POINTER_SHAPE_INFO shape{};UINT required=0;
        NR_CAPTURE_TRY(duplication->GetFramePointerShape(static_cast<UINT>(bytes.size()),bytes.data(),&required,&shape));
        if(required>bytes.size()||!shape.Width||!shape.Height||shape.Width>1024||shape.Height>2048||
            !shape.Pitch||uint64_t(shape.Pitch)*shape.Height>required)return E_INVALIDARG;
        const bool mono=shape.Type==DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME;
        if(!mono&&shape.Type!=DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR&&shape.Type!=DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR)
            return E_INVALIDARG;
        if((mono&&(shape.Height%2||shape.Pitch<(shape.Width+7)/8))||(!mono&&shape.Pitch<shape.Width*4))return E_INVALIDARG;
        const UINT h=mono?shape.Height/2:shape.Height;
        if(h>1024)return E_INVALIDARG;
        std::vector<uint32_t> pixels(size_t(shape.Width)*h);
        for(UINT y=0;y<h;++y){
            const uint8_t* row=bytes.data()+size_t(y)*shape.Pitch;
            if(mono){
                const uint8_t* xorRow=bytes.data()+size_t(y+h)*shape.Pitch;
                for(UINT x=0;x<shape.Width;++x){
                    const uint8_t bit=uint8_t(0x80u>>(x%8));
                    pixels[size_t(y)*shape.Width+x]=((row[x/8]&bit)?1u:0u)|((xorRow[x/8]&bit)?2u:0u);
                }
            }else std::memcpy(pixels.data()+size_t(y)*shape.Width,row,size_t(shape.Width)*4);
        }
        D3D11_TEXTURE2D_DESC d{};d.Width=shape.Width;d.Height=h;d.ArraySize=1;d.MipLevels=1;
        d.Format=DXGI_FORMAT_R32_UINT;d.SampleDesc.Count=1;d.Usage=D3D11_USAGE_IMMUTABLE;d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA data{};data.pSysMem=pixels.data();data.SysMemPitch=shape.Width*4;
        ComPtr<ID3D11Texture2D> tex;ComPtr<ID3D11ShaderResourceView> view;
        NR_CAPTURE_TRY(device->CreateTexture2D(&d,&data,&tex));
        NR_CAPTURE_TRY(device->CreateShaderResourceView(tex.Get(),nullptr,&view));
        width=shape.Width;height=h;type=shape.Type;cursor=std::move(view);return S_OK;
    }

    bool Drawn(UINT w,UINT h) const {
        return visible&&cursor&&int64_t(position.x)+width>0&&int64_t(position.y)+height>0&&
            position.x<int64_t(w)&&position.y<int64_t(h);
    }

    void InvalidateComposite() noexcept {composed_current=false;}

    HRESULT Draw(ID3D11Device* device,ID3D11DeviceContext* ctx,ID3D11Texture2D* base,ID3D11Texture2D* output) {
        NR_CAPTURE_TRY(Initialize(device));
        D3D11_TEXTURE2D_DESC d{};base->GetDesc(&d);
        const LONG left=std::max<LONG>(0,position.x),top=std::max<LONG>(0,position.y);
        const LONG right=static_cast<LONG>(std::min<int64_t>(d.Width,int64_t(position.x)+width));
        const LONG bottom=static_cast<LONG>(std::min<int64_t>(d.Height,int64_t(position.y)+height));
        if(right<=left||bottom<=top)return E_INVALIDARG;
        if(base_texture!=base||output_texture!=output||!base_view||!target_view){
            ComPtr<ID3D11ShaderResourceView> srv;ComPtr<ID3D11RenderTargetView> rtv;
            NR_CAPTURE_TRY(device->CreateShaderResourceView(base,nullptr,&srv));
            NR_CAPTURE_TRY(device->CreateRenderTargetView(output,nullptr,&rtv));
            base_view=std::move(srv);target_view=std::move(rtv);
            base_texture=base;output_texture=output;InvalidateComposite();
        }
        if(!composed_current)ctx->CopyResource(output,base);
        else ctx->CopySubresourceRegion(output,0,previous_pointer.left,previous_pointer.top,0,base,0,&previous_pointer);
        struct Data { LONG x,y;UINT kind,hdr; } cb{position.x,position.y,type,d.Format==DXGI_FORMAT_R16G16B16A16_FLOAT?1u:0u};
        ctx->UpdateSubresource(constants.Get(),0,nullptr,&cb,0,0);
        const D3D11_VIEWPORT viewport{float(left),float(top),float(right-left),float(bottom-top),0,1};
        ctx->RSSetViewports(1,&viewport);ctx->RSSetState(nullptr);
        ctx->IASetInputLayout(nullptr);ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vs.Get(),nullptr,0);ctx->GSSetShader(nullptr,nullptr,0);ctx->PSSetShader(ps.Get(),nullptr,0);
        ID3D11ShaderResourceView* inputs[]={base_view.Get(),cursor.Get()};
        ID3D11Buffer* buffer=constants.Get();ID3D11RenderTargetView* rtv=target_view.Get();
        ctx->PSSetShaderResources(0,2,inputs);ctx->PSSetConstantBuffers(0,1,&buffer);
        ctx->OMSetBlendState(nullptr,nullptr,0xffffffff);ctx->OMSetDepthStencilState(nullptr,0);
        ctx->OMSetRenderTargets(1,&rtv,nullptr);ctx->Draw(3,0);
        inputs[0]=inputs[1]=nullptr;rtv=nullptr;buffer=nullptr;
        ctx->PSSetShaderResources(0,2,inputs);ctx->PSSetConstantBuffers(0,1,&buffer);
        ctx->OMSetRenderTargets(0,nullptr,nullptr);ctx->VSSetShader(nullptr,nullptr,0);ctx->PSSetShader(nullptr,nullptr,0);
        previous_pointer={UINT(left),UINT(top),0,UINT(right),UINT(bottom),1};
        composed_current=true;
        return device->GetDeviceRemovedReason();
    }
};
}

struct NrCapture {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIOutputDuplication> duplication;
    std::unique_ptr<nr::CursorlessCapture> clean;
    ComPtr<ID3D11Texture2D> desktop;
    ComPtr<ID3D11Texture2D> composed;
    ComPtr<ID3D11Texture2D> texture;
    PointerOverlay pointer;
    ComPtr<IDXGIOutput6> hdr_output;
    DXGI_FORMAT format=DXGI_FORMAT_B8G8R8A8_UNORM;
    std::chrono::steady_clock::time_point last_check{};
    DXGI_MODE_ROTATION rotation = DXGI_MODE_ROTATION_UNSPECIFIED;
};

NR_API int32_t nr_capture_open(const wchar_t* display_id, NrCapture** out) {
    return nr_capture_open_profile(display_id,0,out);
}
NR_API int32_t nr_capture_open_profile(const wchar_t* display_id,uint32_t codec,NrCapture** out) {
    return nr_capture_open_profile_ex(display_id,codec,0,out);
}
NR_API int32_t nr_capture_open_profile_ex(const wchar_t* display_id,uint32_t codec,uint32_t cursorless,NrCapture** out) {
    if (cursorless>1||!out || !display_id || !*display_id || !nr::ValidCodec(static_cast<nr::VideoCodec>(codec))) return E_INVALIDARG;
    *out = nullptr;
    try {
        ComPtr<IDXGIFactory1> factory;
        HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
        if (FAILED(hr)) return hr;
        for (UINT adapterIndex = 0;; ++adapterIndex) {
            ComPtr<IDXGIAdapter1> adapter;
            hr = factory->EnumAdapters1(adapterIndex, &adapter);
            if (hr == DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(hr)) return hr;
            for (UINT outputIndex = 0;; ++outputIndex) {
                ComPtr<IDXGIOutput> output;
                hr = adapter->EnumOutputs(outputIndex, &output);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                if (FAILED(hr)) return hr;
                DXGI_OUTPUT_DESC desc{};
                if (FAILED(output->GetDesc(&desc)) || !desc.AttachedToDesktop ||
                    _wcsicmp(desc.DeviceName, display_id) != 0) continue;
                auto capture = std::make_unique<NrCapture>();
                ComPtr<IDXGIOutput1> output1;
                hr = output.As(&output1);
                if (FAILED(hr)) return hr;
                constexpr UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
                hr = D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags,
                    nullptr, 0, D3D11_SDK_VERSION, &capture->device, nullptr, &capture->context);
                if (FAILED(hr)) return hr;
                // Only advertise a separate cursor when Windows actually
                // provides a cursor-excluding capture session. DXGI cannot
                // promise this: some drivers already bake the pointer in.
                if(cursorless&&!nr::IsHdr(static_cast<nr::VideoCodec>(codec))&&(desc.Rotation==DXGI_MODE_ROTATION_IDENTITY||desc.Rotation==DXGI_MODE_ROTATION_UNSPECIFIED)){
                    capture->clean=nr::CursorlessCapture::Open(capture->device.Get(),desc.Monitor,
                        UINT(desc.DesktopCoordinates.right-desc.DesktopCoordinates.left),
                        UINT(desc.DesktopCoordinates.bottom-desc.DesktopCoordinates.top));
                    if(capture->clean){
                        capture->rotation=desc.Rotation;*out=capture.release();return S_OK;
                    }
                }
                if(nr::IsHdr(static_cast<nr::VideoCodec>(codec))){
                    hr=output.As(&capture->hdr_output);if(FAILED(hr))return hr;
                    DXGI_OUTPUT_DESC1 colour{};
                    hr=capture->hdr_output->GetDesc1(&colour);if(FAILED(hr))return hr;
                    if(colour.BitsPerColor<10||colour.ColorSpace!=DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020)return DXGI_ERROR_UNSUPPORTED;
                    ComPtr<IDXGIOutput5> output5;
                    hr=output.As(&output5);if(FAILED(hr))return hr;
                    capture->format=DXGI_FORMAT_R16G16B16A16_FLOAT;
                    hr=output5->DuplicateOutput1(capture->device.Get(),0,1,&capture->format,&capture->duplication);
                }else hr = output1->DuplicateOutput(capture->device.Get(), &capture->duplication);
                if (FAILED(hr)) return hr;
                DXGI_OUTDUPL_DESC duplicateDesc{};
                capture->duplication->GetDesc(&duplicateDesc);
                if(duplicateDesc.ModeDesc.Format!=capture->format)return DXGI_ERROR_UNSUPPORTED;
                capture->rotation = duplicateDesc.Rotation;
                *out = capture.release();
                return S_OK;
            }
        }
        return DXGI_ERROR_NOT_FOUND;
    } catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
      catch (...) { return E_FAIL; }
}

NR_API int32_t nr_capture_next(NrCapture* capture, uint32_t timeout_ms, NrFrame* info) {
    if (!capture || !info || timeout_ms > 1000) return E_INVALIDARG;
    *info = {};
    if(capture->clean){
        auto hr=capture->clean->Next(capture->device.Get(),timeout_ms,capture->texture,info);
        if(hr==S_OK)info->rotation=uint32_t(capture->rotation);
        return hr;
    }
    if(capture->hdr_output){
        auto now=std::chrono::steady_clock::now();
        if(now-capture->last_check>std::chrono::milliseconds(500)){
            DXGI_OUTPUT_DESC1 colour{};
            if(FAILED(capture->hdr_output->GetDesc1(&colour))||!colour.AttachedToDesktop||colour.BitsPerColor<10||
                colour.ColorSpace!=DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020)return DXGI_ERROR_ACCESS_LOST;
            capture->last_check=now;
        }
    }
    DXGI_OUTDUPL_FRAME_INFO metadata{};
    ComPtr<IDXGIResource> resource;
    const HRESULT acquired = capture->duplication->AcquireNextFrame(timeout_ms, &metadata, &resource);
    if (acquired == DXGI_ERROR_WAIT_TIMEOUT) return S_FALSE;
    if (FAILED(acquired)) return acquired;
    struct FrameGuard {
        IDXGIOutputDuplication* duplication;
        ~FrameGuard() { duplication->ReleaseFrame(); }
    } guard{capture->duplication.Get()};
    try {
        NR_CAPTURE_TRY(capture->pointer.Update(capture->device.Get(),capture->duplication.Get(),metadata));
        const bool newDesktop=metadata.LastPresentTime.QuadPart!=0||!capture->desktop;
        if(!newDesktop&&metadata.LastMouseUpdateTime.QuadPart==0&&!metadata.PointerShapeBufferSize)return S_FALSE;
        if(newDesktop){
            capture->pointer.InvalidateComposite();
            ComPtr<ID3D11Texture2D> source;
            NR_CAPTURE_TRY(resource.As(&source));
            D3D11_TEXTURE2D_DESC desc{};source->GetDesc(&desc);
            if(desc.Format!=capture->format)return DXGI_ERROR_ACCESS_LOST;
            bool recreate=!capture->desktop;
            if(capture->desktop){
                D3D11_TEXTURE2D_DESC existing{};capture->desktop->GetDesc(&existing);
                recreate=desc.Width!=existing.Width||desc.Height!=existing.Height||desc.Format!=existing.Format;
            }
            if(recreate){
                auto target=desc;target.Usage=D3D11_USAGE_DEFAULT;
                target.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
                target.CPUAccessFlags=0;target.MiscFlags=0;
                ComPtr<ID3D11Texture2D> texture;
                NR_CAPTURE_TRY(capture->device->CreateTexture2D(&target,nullptr,&texture));
                capture->desktop=std::move(texture);capture->composed.Reset();
            }
            capture->context->CopyResource(capture->desktop.Get(),source.Get());
        }
        D3D11_TEXTURE2D_DESC desc{};capture->desktop->GetDesc(&desc);
        capture->texture=capture->desktop;
        if(capture->pointer.Drawn(desc.Width,desc.Height)){
            if(!capture->composed)
                NR_CAPTURE_TRY(capture->device->CreateTexture2D(&desc,nullptr,&capture->composed));
            NR_CAPTURE_TRY(capture->pointer.Draw(capture->device.Get(),capture->context.Get(),capture->desktop.Get(),capture->composed.Get()));
            capture->texture=capture->composed;
        }
        info->width=desc.Width;info->height=desc.Height;
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
    const auto error = capture->device->GetDeviceRemovedReason();
    if (FAILED(error)) return error;
    info->rotation = static_cast<uint32_t>(capture->rotation);
    info->accumulated_frames = metadata.AccumulatedFrames;
    info->present_qpc = std::max(metadata.LastPresentTime.QuadPart,metadata.LastMouseUpdateTime.QuadPart);
    return S_OK;
}

NR_API int32_t nr_capture_get_texture(NrCapture* capture, void** device, void** texture) {
    if (!capture || !device || !texture) return E_INVALIDARG;
    *device = nullptr; *texture = nullptr;
    if (!capture->texture) return E_UNEXPECTED;
    capture->device->AddRef(); capture->texture->AddRef();
    *device = capture->device.Get(); *texture = capture->texture.Get();
    return S_OK;
}
NR_API uint32_t nr_capture_cursorless(const NrCapture* capture){return capture&&capture->clean?1u:0u;}
void* nr_capture_wake_handle(const NrCapture* capture){return capture&&capture->clean?capture->clean->WakeHandle():nullptr;}
NR_API void nr_capture_close(NrCapture* capture) { delete capture; }
