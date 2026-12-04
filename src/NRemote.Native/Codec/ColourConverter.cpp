#include "ColourConverter.h"
#include <d3dcompiler.h>
#include <d3d11_3.h>
#include <mferror.h>
#include <cstring>

namespace nr {
namespace {
#define NR_TRY(expr) do{const HRESULT hr_=(expr);if(FAILED(hr_))return hr_;}while(0)
constexpr char Source[]=R"HLSL(
Texture2D<float4> source : register(t0);
RWTexture2D<uint> target : register(u0);

uint quantize(float value,float scale,float offset,float low,float high) {
    return (uint)round(clamp(value*scale+offset,low,high));
}
float3 yuv709(float3 rgb) {
    float y=dot(rgb,float3(0.2126,0.7152,0.0722));
    return float3(y,(rgb.b-y)/1.8556,(rgb.r-y)/1.5748);
}
// Windows scRGB is linear Rec.709 with 1.0 = 80 cd/m2.
// Convert primaries before ST.2084; preserve values above SDR white.
float3 pq2020(float3 scrgb) {
    float3 rgb=float3(dot(scrgb,float3(0.6274040,0.3292820,0.0433136)),
                      dot(scrgb,float3(0.0690970,0.9195400,0.0113612)),
                      dot(scrgb,float3(0.0163916,0.0880132,0.8955950)));
    rgb=pow(saturate(rgb*(80.0/10000.0)),0.1593017578125);
    return pow((0.8359375+18.8515625*rgb)/(1.0+18.6875*rgb),78.84375);
}
float3 yuv2020(uint2 pos) {
    float3 rgb=pq2020(source.Load(int3(pos,0)).rgb);
    float y=dot(rgb,float3(0.2627,0.6780,0.0593));
    return float3(y,(rgb.b-y)/1.8814,(rgb.r-y)/1.4746);
}
[numthreads(16,16,1)]
void FullChroma(uint3 id:SV_DispatchThreadID) {
    uint w,h;source.GetDimensions(w,h);if(id.x>=w||id.y>=h)return;
    float3 v=yuv709(source.Load(int3(id.xy,0)).rgb);
    uint y=quantize(v.x,876,64,64,940);
    uint u=quantize(v.y,896,512,64,960);
    uint vv=quantize(v.z,896,512,64,960);
    target[id.xy]=u|(y<<10)|(vv<<20)|(3u<<30);
}
[numthreads(16,16,1)]
void HdrLuma(uint3 id:SV_DispatchThreadID) {
    uint w,h;source.GetDimensions(w,h);if(id.x>=w||id.y>=h)return;
    target[id.xy]=quantize(yuv2020(id.xy).x,876,64,64,940)<<6;
}
[numthreads(16,16,1)]
void HdrChroma(uint3 id:SV_DispatchThreadID) {
    uint w,h;source.GetDimensions(w,h);if(id.x>=w/2||id.y>=h/2)return;
    uint2 p=id.xy*2;
    // Left-sited 4:2:0, vertical averaging, horizontal low-pass centred
    // on the even luma column. Match the signalled chroma location.
    uint x0=p.x==0?0:p.x-1;
    uint x2=min(p.x+1,w-1);
    float2 a=yuv2020(uint2(x0,p.y)).yz+2*yuv2020(p).yz+yuv2020(uint2(x2,p.y)).yz;
    float2 b=yuv2020(uint2(x0,p.y+1)).yz+2*yuv2020(p+uint2(0,1)).yz+yuv2020(uint2(x2,p.y+1)).yz;
    float2 v=(a+b)/8.0;
    uint u=quantize(v.x,896,512,64,960)<<6;
    uint vv=quantize(v.y,896,512,64,960)<<6;
    target[id.xy]=u|(vv<<16);
}
)HLSL";
HRESULT shader(ID3D11Device* device,const char* name,ComPtr<ID3D11ComputeShader>& result){
    ComPtr<ID3DBlob> code,errors;
    NR_TRY(D3DCompile(Source,sizeof(Source)-1,"NRemote.ColourConverter",nullptr,nullptr,name,"cs_5_0",
        D3DCOMPILE_ENABLE_STRICTNESS|D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&code,&errors));
    return device->CreateComputeShader(code->GetBufferPointer(),code->GetBufferSize(),nullptr,&result);
}
}
HRESULT ColourConverter::Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<ColourConverter>& out){
    out.reset();
    if(!device||(!Is444(settings.codec)&&!IsHdr(settings.codec)))return E_INVALIDARG;
    auto c=std::make_unique<ColourConverter>();
    NR_TRY(c->Initialize(device,settings));out=std::move(c);return S_OK;
}
HRESULT ColourConverter::Initialize(ID3D11Device* device,const EncoderSettings& settings){
    settings_=settings;device_=device;device_->GetImmediateContext(&context_);
    NR_TRY(shader(device,Is444(settings.codec)?"FullChroma":"HdrLuma",luma_));
    if(IsHdr(settings.codec))NR_TRY(shader(device,"HdrChroma",chroma_));
    // Verify actual writable video texture/plane views, not just format flags.
    ComPtr<ID3D11Texture2D> t;ComPtr<ID3D11UnorderedAccessView> a,b;
    return Allocate(t,a,b);
}
HRESULT ColourConverter::Allocate(ComPtr<ID3D11Texture2D>& texture,
    ComPtr<ID3D11UnorderedAccessView>& first,ComPtr<ID3D11UnorderedAccessView>& second){
    D3D11_TEXTURE2D_DESC d{};
    d.Width=settings_.width;d.Height=settings_.height;d.MipLevels=1;d.ArraySize=1;
    d.Format=Is444(settings_.codec)?DXGI_FORMAT_Y410:DXGI_FORMAT_P010;
    d.SampleDesc.Count=1;d.Usage=D3D11_USAGE_DEFAULT;d.BindFlags=D3D11_BIND_UNORDERED_ACCESS;
    NR_TRY(device_->CreateTexture2D(&d,nullptr,&texture));
    D3D11_UNORDERED_ACCESS_VIEW_DESC v{};
    v.Format=Is444(settings_.codec)?DXGI_FORMAT_R32_UINT:DXGI_FORMAT_R16_UINT;
    v.ViewDimension=D3D11_UAV_DIMENSION_TEXTURE2D;
    NR_TRY(device_->CreateUnorderedAccessView(texture.Get(),&v,&first));
    if(IsHdr(settings_.codec)){
        // Explicit plane index, so R32_UINT cannot refer to the luma plane.
        ComPtr<ID3D11Device3> device3;NR_TRY(device_.As(&device3));
        D3D11_UNORDERED_ACCESS_VIEW_DESC1 uv{};uv.Format=DXGI_FORMAT_R32_UINT;
        uv.ViewDimension=D3D11_UAV_DIMENSION_TEXTURE2D;uv.Texture2D.PlaneSlice=1;
        ComPtr<ID3D11UnorderedAccessView1> plane;
        NR_TRY(device3->CreateUnorderedAccessView1(texture.Get(),&uv,&plane));
        NR_TRY(plane.As(&second));
    }
    return S_OK;
}
HRESULT ColourConverter::Convert(ID3D11Texture2D* source,ComPtr<ID3D11Texture2D>& result,bool borrowed){
    if(!source)return E_POINTER;
    D3D11_TEXTURE2D_DESC d{};source->GetDesc(&d);
    if(d.Width!=settings_.width||d.Height!=settings_.height||d.ArraySize!=1||d.MipLevels!=1||
       d.Format!=(Is444(settings_.codec)?DXGI_FORMAT_B8G8R8A8_UNORM:DXGI_FORMAT_R16G16B16A16_FLOAT))
        return MF_E_INVALIDMEDIATYPE;
    ComPtr<ID3D11ShaderResourceView> transient;
    ID3D11ShaderResourceView* input=nullptr;
    if(borrowed){
        NR_TRY(device_->CreateShaderResourceView(source,nullptr,&transient));
        input=transient.Get();
    }else{
        if(source_.Get()!=source||!source_view_){
            ComPtr<ID3D11ShaderResourceView> view;
            NR_TRY(device_->CreateShaderResourceView(source,nullptr,&view));
            source_=source;source_view_=std::move(view);
        }
        input=source_view_.Get();
    }
    ComPtr<ID3D11UnorderedAccessView> a,b;
    NR_TRY(Allocate(result,a,b));
    ID3D11ShaderResourceView* inputs[]={input};
    ID3D11UnorderedAccessView* outputs[]={a.Get()};
    context_->CSSetShaderResources(0,1,inputs);
    context_->CSSetShader(luma_.Get(),nullptr,0);
    context_->CSSetUnorderedAccessViews(0,1,outputs,nullptr);
    context_->Dispatch((d.Width+15)/16,(d.Height+15)/16,1);
    if(chroma_){
        outputs[0]=b.Get();
        context_->CSSetShader(chroma_.Get(),nullptr,0);
        context_->CSSetUnorderedAccessViews(0,1,outputs,nullptr);
        context_->Dispatch((d.Width/2+15)/16,(d.Height/2+15)/16,1);
    }
    outputs[0]=nullptr;inputs[0]=nullptr;
    context_->CSSetUnorderedAccessViews(0,1,outputs,nullptr);
    context_->CSSetShaderResources(0,1,inputs);
    context_->CSSetShader(nullptr,nullptr,0);
    return device_->GetDeviceRemovedReason();
}
}
