#include "VideoDecoder.h"
#include "D3D11HevcDecoder.h"
#include "../../NRemote.Media/Codec/VideoBitstream.h"
#include <d3d10.h>
#include <d3d11_1.h>
#include <mferror.h>
#include <codecapi.h>
#include <icodecapi.h>
#include <algorithm>
#include <cstring>

namespace nr {
namespace {
#define NR_TRY(expr) do { const HRESULT nr_hr_ = (expr); if (FAILED(nr_hr_)) return nr_hr_; } while (0)
}

HRESULT VideoDecoder::Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<VideoDecoder>& out){
    if(!ValidCodec(settings.codec))return E_INVALIDARG;
    if(IsHevc(settings.codec))return D3D11HevcDecoder::Create(device,settings,out);
    return MftVideoDecoder::Create(device,settings,out);
}

HRESULT MftVideoDecoder::Create(ID3D11Device* device, const EncoderSettings& settings,
    std::unique_ptr<VideoDecoder>& out) {
    if (!device || settings.width < 32 || settings.height < 32 ||
        settings.width > 8192 || settings.height > 8192 || !settings.fps) return E_INVALIDARG;
    out.reset();
    IMFActivate** raw=nullptr;
    UINT32 count=0;
    MFT_REGISTER_TYPE_INFO input{MFMediaType_Video,MFVideoFormat_H264};
    MFT_REGISTER_TYPE_INFO output{MFMediaType_Video,MFVideoFormat_NV12};
    NR_TRY(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER,
        MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
        &input,&output,&raw,&count));
    struct Activations {
        IMFActivate** p; UINT32 n;
        ~Activations(){if(p){for(UINT32 i=0;i<n;++i) if(p[i])p[i]->Release();CoTaskMemFree(p);}}
    } cleanup{raw,count};
    HRESULT last=MF_E_TOPO_CODEC_NOT_FOUND;
    for(UINT32 i=0;i<count;++i) {
        auto decoder=std::unique_ptr<MftVideoDecoder>(new MftVideoDecoder());
        last=decoder->Initialize(device,raw[i],settings);
        if(SUCCEEDED(last)){out=std::move(decoder);return S_OK;}
    }
    return last;
}

HRESULT MftVideoDecoder::Initialize(ID3D11Device* device, IMFActivate* activation,const EncoderSettings& settings) {
    settings_=settings;
    activation_=activation;
    WCHAR* label=nullptr;UINT32 chars=0;
    if(SUCCEEDED(activation_->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute,&label,&chars))){
        name_=label?label:L"D3D11 H.264 Decoder";CoTaskMemFree(label);
    }
    NR_TRY(activation_->ActivateObject(IID_PPV_ARGS(&transform_)));
    ComPtr<IMFAttributes> attrs;
    NR_TRY(transform_->GetAttributes(&attrs));
    UINT32 aware=0;
    NR_TRY(attrs->GetUINT32(MF_SA_D3D11_AWARE,&aware));
    if(!aware)return MF_E_INVALIDMEDIATYPE;
    attrs->SetUINT32(MF_LOW_LATENCY,TRUE);
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    ComPtr<ID3D10Multithread> threading;
    if(SUCCEEDED(context.As(&threading))) threading->SetMultithreadProtected(TRUE);
    UINT reset=0;
    NR_TRY(MFCreateDXGIDeviceManager(&reset,&manager_));
    NR_TRY(manager_->ResetDevice(device,reset));
    NR_TRY(transform_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,reinterpret_cast<ULONG_PTR>(manager_.Get())));
    DWORD inputs=0,outputs=0;
    NR_TRY(transform_->GetStreamCount(&inputs,&outputs));
    if(inputs!=1 || outputs!=1)return MF_E_INVALIDSTREAMNUMBER;
    HRESULT ids=transform_->GetStreamIDs(1,&input_id_,1,&output_id_);
    if(FAILED(ids) && ids!=E_NOTIMPL)return ids;
    ComPtr<ICodecAPI> codec;
    if(SUCCEEDED(transform_.As(&codec))){
        VARIANT v{};v.vt=VT_UI4;v.ulVal=1;codec->SetValue(&CODECAPI_AVLowLatencyMode,&v);
    }
    ComPtr<IMFMediaType> input;
    NR_TRY(MFCreateMediaType(&input));
    NR_TRY(input->SetGUID(MF_MT_MAJOR_TYPE,MFMediaType_Video));
    NR_TRY(input->SetGUID(MF_MT_SUBTYPE,MFVideoFormat_H264));
    NR_TRY(MFSetAttributeSize(input.Get(),MF_MT_FRAME_SIZE,settings.width,settings.height));
    NR_TRY(MFSetAttributeRatio(input.Get(),MF_MT_FRAME_RATE,settings.fps,1));
    NR_TRY(MFSetAttributeRatio(input.Get(),MF_MT_PIXEL_ASPECT_RATIO,1,1));
    NR_TRY(input->SetUINT32(MF_MT_INTERLACE_MODE,MFVideoInterlace_Progressive));
    NR_TRY(transform_->SetInputType(input_id_,input.Get(),0));
    NR_TRY(SelectOutput());
    NR_TRY(transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0));
    NR_TRY(transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0));
    streaming_=true;
    return S_OK;
}

HRESULT MftVideoDecoder::SelectOutput() {
    for(DWORD i=0;i<64;++i){
        ComPtr<IMFMediaType> type;
        HRESULT hr=transform_->GetOutputAvailableType(output_id_,i,&type);
        if(FAILED(hr))return hr;
        GUID subtype{};
        if(FAILED(type->GetGUID(MF_MT_SUBTYPE,&subtype)) || subtype!=MFVideoFormat_NV12)continue;
        hr=transform_->SetOutputType(output_id_,type.Get(),0);
        if(FAILED(hr))continue;
        UINT32 w=0,h=0;
        if(FAILED(MFGetAttributeSize(type.Get(),MF_MT_FRAME_SIZE,&w,&h))){
            w=settings_.width;h=settings_.height;
        }
        if(w<32 || h<32 || w>8192 || h>8192)return MF_E_INVALIDMEDIATYPE;
        // The decoder may report an H.264 macroblock-aligned coded surface rather than
        // the visible desktop size. Preserve visible pixels and crop padding, never stretch it.
        source_x_=source_y_=0;
        bool matched=w==settings_.width && h==settings_.height;
        if(!matched){
            const GUID apertures[]={MF_MT_MINIMUM_DISPLAY_APERTURE,MF_MT_GEOMETRIC_APERTURE};
            for(const auto& attribute:apertures){
                MFVideoArea area{};UINT32 bytes=0;
                if(FAILED(type->GetBlob(attribute,reinterpret_cast<UINT8*>(&area),sizeof(area),&bytes)) ||
                   bytes!=sizeof(area) || area.OffsetX.fract || area.OffsetY.fract ||
                   area.OffsetX.value<0 || area.OffsetY.value<0 || area.Area.cx<=0 || area.Area.cy<=0)continue;
                if(static_cast<UINT32>(area.Area.cx)==settings_.width &&
                   static_cast<UINT32>(area.Area.cy)==settings_.height &&
                   static_cast<UINT32>(area.OffsetX.value)+settings_.width<=w &&
                   static_cast<UINT32>(area.OffsetY.value)+settings_.height<=h){
                    source_x_=area.OffsetX.value;source_y_=area.OffsetY.value;matched=true;break;
                }
            }
            // Some MFTs omit the aperture for a macroblock-rounded surface. The peer's
            // authenticated native capture dimensions give the exact top-left visible area.
            if(!matched && w>=settings_.width && h>=settings_.height &&
               w<=((settings_.width+15u)&~15u) && h<=((settings_.height+15u)&~15u))matched=true;
        }
        if(!matched)return MF_E_INVALIDMEDIATYPE;
        width_=settings_.width;height_=settings_.height;return S_OK;
    }
    return MF_E_INVALIDMEDIATYPE;
}

MftVideoDecoder::~MftVideoDecoder() {
    if(transform_){
        if(streaming_){
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM,input_id_);
            transform_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0);
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0);
        }
        transform_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,0);
    }
    transform_.Reset();
    if(activation_)activation_->ShutdownObject();
}

HRESULT MftVideoDecoder::Submit(const EncodedAccessUnit& packet) {
    if(packet.annex_b.empty() || packet.annex_b.size()>64u*1024u*1024u)return E_INVALIDARG;
    ComPtr<IMFMediaBuffer> buffer;
    NR_TRY(MFCreateMemoryBuffer(static_cast<DWORD>(packet.annex_b.size()),&buffer));
    BYTE* dst=nullptr;
    NR_TRY(buffer->Lock(&dst,nullptr,nullptr));
    std::memcpy(dst,packet.annex_b.data(),packet.annex_b.size());
    buffer->Unlock();
    NR_TRY(buffer->SetCurrentLength(static_cast<DWORD>(packet.annex_b.size())));
    ComPtr<IMFSample> sample;
    NR_TRY(MFCreateSample(&sample));
    NR_TRY(sample->AddBuffer(buffer.Get()));
    NR_TRY(sample->SetSampleTime(packet.pts_100ns));
    NR_TRY(sample->SetSampleDuration(10000000ll/settings_.fps));
    if(packet.keyframe)sample->SetUINT32(MFSampleExtension_CleanPoint,TRUE);
    HRESULT hr=transform_->ProcessInput(input_id_,sample.Get(),0);
    return hr==MF_E_NOTACCEPTING?S_FALSE:hr;
}

HRESULT MftVideoDecoder::Poll(DecodedFrame& frame) {
    frame={};
    for(unsigned retry=0;retry<4;++retry) {
        MFT_OUTPUT_STREAM_INFO info{};
        NR_TRY(transform_->GetOutputStreamInfo(output_id_,&info));
        // Do not silently allocate CPU video buffers for a GPU-only decoder.
        if(!(info.dwFlags&(MFT_OUTPUT_STREAM_PROVIDES_SAMPLES|MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)))
            return MF_E_INVALIDMEDIATYPE;
        MFT_OUTPUT_DATA_BUFFER output{};output.dwStreamID=output_id_;
        DWORD status=0;
        HRESULT hr=transform_->ProcessOutput(0,1,&output,&status);
        if(output.pEvents)output.pEvents->Release();
        ComPtr<IMFSample> sample;
        if(output.pSample)sample.Attach(output.pSample);
        if(hr==MF_E_TRANSFORM_NEED_MORE_INPUT)return S_FALSE;
        if(hr==MF_E_TRANSFORM_STREAM_CHANGE){NR_TRY(SelectOutput());continue;}
        NR_TRY(hr);
        if(!sample || (output.dwStatus&MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE))return S_FALSE;
        ComPtr<IMFMediaBuffer> buffer;
        NR_TRY(sample->GetBufferByIndex(0,&buffer));
        ComPtr<IMFDXGIBuffer> surface;
        NR_TRY(buffer.As(&surface));
        NR_TRY(surface->GetResource(IID_PPV_ARGS(&frame.texture)));
        NR_TRY(surface->GetSubresourceIndex(&frame.subresource));
        frame.width=width_;frame.height=height_;frame.source_x=source_x_;frame.source_y=source_y_;
        sample->GetSampleTime(&frame.pts_100ns);
        frame.sample=std::move(sample);
        return S_OK;
    }
    return E_UNEXPECTED;
}

namespace {
DXGI_FORMAT decoded_format(VideoCodec codec){return Is444(codec)?DXGI_FORMAT_Y410:IsHdr(codec)?DXGI_FORMAT_P010:DXGI_FORMAT_NV12;}
DXGI_FORMAT render_format(VideoCodec codec){return IsHdr(codec)?DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM;}
}
HRESULT VideoOutput::Create(ID3D11Device* device,uint32_t width,uint32_t height,
    uint32_t output_width,uint32_t output_height,uint32_t fps,std::unique_ptr<VideoOutput>& out,VideoCodec codec) {
    if(!device || !width || !height || !output_width || !output_height || !fps)return E_INVALIDARG;
    auto v=std::make_unique<VideoOutput>();
    v->device_=device;v->codec_=codec;v->width_=width;v->height_=height;
    v->output_width_=output_width;v->output_height_=output_height;
    NR_TRY(v->device_.As(&v->video_device_));
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    NR_TRY(context.As(&v->context_));
    D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
    desc.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    desc.InputFrameRate={fps,1};desc.OutputFrameRate={fps,1};
    desc.InputWidth=width;desc.InputHeight=height;
    desc.OutputWidth=output_width;desc.OutputHeight=output_height;
    desc.Usage=D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
    NR_TRY(v->video_device_->CreateVideoProcessorEnumerator(&desc,&v->enumerator_));
    UINT input=0,output=0;
    NR_TRY(v->enumerator_->CheckVideoProcessorFormat(decoded_format(codec),&input));
    NR_TRY(v->enumerator_->CheckVideoProcessorFormat(render_format(codec),&output));
    if(!(input&D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT) || !(output&D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT))
        return MF_E_INVALIDMEDIATYPE;
    NR_TRY(v->video_device_->CreateVideoProcessor(v->enumerator_.Get(),0,&v->processor_));
    v->context_->VideoProcessorSetStreamFrameFormat(v->processor_.Get(),0,D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    v->context_->VideoProcessorSetStreamAutoProcessingMode(v->processor_.Get(),0,FALSE);
    RECT src{0,0,static_cast<LONG>(width),static_cast<LONG>(height)};
    RECT dst{0,0,static_cast<LONG>(output_width),static_cast<LONG>(output_height)};
    v->context_->VideoProcessorSetStreamSourceRect(v->processor_.Get(),0,TRUE,&src);
    v->context_->VideoProcessorSetStreamDestRect(v->processor_.Get(),0,TRUE,&dst);
    v->context_->VideoProcessorSetOutputTargetRect(v->processor_.Get(),TRUE,&dst);
    D3D11_VIDEO_PROCESSOR_COLOR_SPACE in{},rgb{};
    in.YCbCr_Matrix=1;in.Nominal_Range=D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
    rgb.RGB_Range=0;rgb.Nominal_Range=D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
    v->context_->VideoProcessorSetStreamColorSpace(v->processor_.Get(),0,&in);
    v->context_->VideoProcessorSetOutputColorSpace(v->processor_.Get(),&rgb);
    if(Is444(codec)||IsHdr(codec)){
        ComPtr<ID3D11VideoContext1> context1;ComPtr<ID3D11VideoProcessorEnumerator1> enum1;
        NR_TRY(v->context_.As(&context1));NR_TRY(v->enumerator_.As(&enum1));
        auto inSpace=IsHdr(codec)?DXGI_COLOR_SPACE_YCBCR_STUDIO_G2084_LEFT_P2020:DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
        auto outSpace=IsHdr(codec)?DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020:DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
        BOOL supported=FALSE;
        NR_TRY(enum1->CheckVideoProcessorFormatConversion(decoded_format(codec),inSpace,render_format(codec),outSpace,&supported));
        if(!supported)return MF_E_INVALIDMEDIATYPE;
        context1->VideoProcessorSetStreamColorSpace1(v->processor_.Get(),0,inSpace);
        context1->VideoProcessorSetOutputColorSpace1(v->processor_.Get(),outSpace);
    }
    out=std::move(v);return S_OK;
}

HRESULT VideoOutput::Render(const DecodedFrame& frame,ID3D11Texture2D* target,const RECT* source,const RECT* dest) {
    if(!frame.texture || !target || frame.width!=width_ || frame.height!=height_)return E_INVALIDARG;
    D3D11_TEXTURE2D_DESC input{},output{};
    frame.texture->GetDesc(&input);target->GetDesc(&output);
    if(frame.codec!=codec_ || input.Format!=decoded_format(codec_) || output.Format!=render_format(codec_) ||
        output.Width!=output_width_ || output.Height!=output_height_ || !input.MipLevels)return MF_E_INVALIDMEDIATYPE;
    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv{};
    iv.ViewDimension=D3D11_VPIV_DIMENSION_TEXTURE2D;
    iv.Texture2D.MipSlice=frame.subresource%input.MipLevels;
    iv.Texture2D.ArraySlice=frame.subresource/input.MipLevels;
    if(iv.Texture2D.ArraySlice>=input.ArraySize)return E_INVALIDARG;
    ComPtr<ID3D11VideoProcessorInputView> in;
    NR_TRY(video_device_->CreateVideoProcessorInputView(frame.texture.Get(),enumerator_.Get(),&iv,&in));
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov{};
    ov.ViewDimension=D3D11_VPOV_DIMENSION_TEXTURE2D;
    ComPtr<ID3D11VideoProcessorOutputView> out;
    NR_TRY(video_device_->CreateVideoProcessorOutputView(target,enumerator_.Get(),&ov,&out));
    RECT src{0,0,static_cast<LONG>(width_),static_cast<LONG>(height_)};
    RECT dst{0,0,static_cast<LONG>(output_width_),static_cast<LONG>(output_height_)};
    if(source)src=*source;
    if(src.left<0 || src.top<0 || src.right>static_cast<LONG>(frame.width) ||
       src.bottom>static_cast<LONG>(frame.height) || src.left>=src.right || src.top>=src.bottom)
        return E_INVALIDARG;
    OffsetRect(&src,frame.source_x,frame.source_y);
    if(src.left<0 || src.top<0 || src.right>static_cast<LONG>(input.Width) ||
       src.bottom>static_cast<LONG>(input.Height))return MF_E_INVALIDMEDIATYPE;
    context_->VideoProcessorSetStreamSourceRect(processor_.Get(),0,TRUE,&src);
    context_->VideoProcessorSetStreamDestRect(processor_.Get(),0,TRUE,dest?dest:&dst);
    D3D11_VIDEO_COLOR black{};black.RGBA.A=1.0f;
    context_->VideoProcessorSetOutputBackgroundColor(processor_.Get(),FALSE,&black);
    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable=TRUE;stream.pInputSurface=in.Get();
    NR_TRY(context_->VideoProcessorBlt(processor_.Get(),out.Get(),0,1,&stream));
    return device_->GetDeviceRemovedReason();
}
}
