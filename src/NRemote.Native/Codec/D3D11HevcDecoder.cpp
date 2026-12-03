#include "D3D11HevcDecoder.h"
#include "../../NRemote.Media/Codec/HevcFormat.h"
#include <d3d10.h>
#include <initguid.h>
#include <dxva.h>
#include <mferror.h>
#include <cstring>
#include <cerrno>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/pixfmt.h>
}

namespace nr {
namespace {
#define NR_TRY(expr) do{const HRESULT nr_hr_=(expr);if(FAILED(nr_hr_))return nr_hr_;}while(0)
HRESULT error(int result){
    if(result==AVERROR(ENOMEM))return E_OUTOFMEMORY;
    if(result==AVERROR(EAGAIN)||result==AVERROR_EOF)return S_FALSE;
    return MF_E_INVALID_STREAM_DATA;
}
AVPixelFormat hardware_format(AVCodecContext* context,const AVPixelFormat* formats){
    const auto codec=*static_cast<const VideoCodec*>(context->opaque);
    const auto expected=Is444(codec)?AV_PIX_FMT_YUV444P10:IsHdr(codec)?AV_PIX_FMT_YUV420P10:AV_PIX_FMT_YUV420P;
    if(context->sw_pix_fmt!=expected)return AV_PIX_FMT_NONE;
    for(auto p=formats;*p!=AV_PIX_FMT_NONE;++p)if(*p==AV_PIX_FMT_D3D11)return *p;
    return AV_PIX_FMT_NONE;
}
DXGI_FORMAT output_format(VideoCodec codec){
    return Is444(codec)?DXGI_FORMAT_Y410:IsHdr(codec)?DXGI_FORMAT_P010:DXGI_FORMAT_NV12;
}
const AVCodec* HardwareDecoder(){
    auto codec=avcodec_find_decoder(AV_CODEC_ID_HEVC);
    if(!codec)return nullptr;
    for(int i=0;;++i){
        auto c=avcodec_get_hw_config(codec,i);if(!c)break;
        if(c->device_type==AV_HWDEVICE_TYPE_D3D11VA&&c->pix_fmt==AV_PIX_FMT_D3D11&&
            (c->methods&AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX))return codec;
    }
    return nullptr;
}
}
bool D3D11HevcDecoder::Supported(ID3D11Device* device,uint32_t width,uint32_t height,VideoCodec codec) noexcept{
    if(!device||width<32||height<32||width>8192||height>8192||(width&1)||(height&1)||!HardwareDecoder())return false;
    ComPtr<ID3D11VideoDevice> video;
    if(FAILED(device->QueryInterface(IID_PPV_ARGS(&video))))return false;
    if(!IsHevc(codec))return false;
    const auto profile=Is444(codec)?DXVA_ModeHEVC_VLD_Main10_444:IsHdr(codec)?DXVA_ModeHEVC_VLD_Main10:DXVA_ModeHEVC_VLD_Main;
    BOOL supported=FALSE;
    if(FAILED(video->CheckVideoDecoderFormat(&profile,output_format(codec),&supported))||!supported)return false;
    // Match the decoder's actual device, not a different enumerated adapter.
    for(uint32_t alignment:{1u,8u,16u,32u,64u}){
        D3D11_VIDEO_DECODER_DESC desc{};
        desc.Guid=profile;desc.SampleWidth=(width+alignment-1)&~(alignment-1);
        desc.SampleHeight=(height+alignment-1)&~(alignment-1);desc.OutputFormat=output_format(codec);
        UINT count=0;
        if(SUCCEEDED(video->GetVideoDecoderConfigCount(&desc,&count))&&count)return true;
    }
    return false;
}
HRESULT D3D11HevcDecoder::Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<VideoDecoder>& out){
    out.reset();
    if(!Supported(device,settings.width,settings.height,settings.codec)||!IsHevc(settings.codec)||!settings.fps)
        return MF_E_TOPO_CODEC_NOT_FOUND;
    auto decoder=std::unique_ptr<D3D11HevcDecoder>(new D3D11HevcDecoder);
    NR_TRY(decoder->Initialize(device,settings));
    out=std::move(decoder);return S_OK;
}
HRESULT D3D11HevcDecoder::Initialize(ID3D11Device* device,const EncoderSettings& settings){
    settings_=settings;
    ComPtr<ID3D11DeviceContext> immediate;
    device->GetImmediateContext(&immediate);
    ComPtr<ID3D10Multithread> threading;
    if(SUCCEEDED(immediate.As(&threading)))threading->SetMultithreadProtected(TRUE);
    auto codec=HardwareDecoder();if(!codec)return MF_E_TOPO_CODEC_NOT_FOUND;
    context_=avcodec_alloc_context3(codec);if(!context_)return E_OUTOFMEMORY;
    context_->hw_device_ctx=av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
    if(!context_->hw_device_ctx)return E_OUTOFMEMORY;
    auto hw=reinterpret_cast<AVHWDeviceContext*>(context_->hw_device_ctx->data);
    auto d3d=static_cast<AVD3D11VADeviceContext*>(hw->hwctx);
    d3d->device=device;device->AddRef();
    int result=av_hwdevice_ctx_init(context_->hw_device_ctx);if(result<0)return error(result);
    context_->opaque=&settings_.codec;
    context_->get_format=hardware_format;
    context_->thread_count=1;context_->flags|=AV_CODEC_FLAG_LOW_DELAY;
    context_->pkt_timebase={1,10000000};
    context_->framerate={static_cast<int>(settings.fps),1};
    context_->width=static_cast<int>(settings.width);context_->height=static_cast<int>(settings.height);
    context_->max_pixels=int64_t((settings.width+127)&~127u)*((settings.height+127)&~127u);
    context_->apply_cropping=0;
    context_->extra_hw_frames=2;
    context_->err_recognition=AV_EF_EXPLODE;
    result=avcodec_open2(context_,codec,nullptr);
    return result<0?error(result):S_OK;
}
D3D11HevcDecoder::~D3D11HevcDecoder(){avcodec_free_context(&context_);}
HRESULT D3D11HevcDecoder::Submit(const EncodedAccessUnit& packet){
    if(!context_||packet.annex_b.empty()||packet.annex_b.size()>MaxAccessUnit)return E_INVALIDARG;
    if((Is444(settings_.codec)||IsHdr(settings_.codec))&&!HevcSpsMatches(settings_,packet.annex_b,packet.keyframe))return MF_E_INVALID_STREAM_DATA;
    AVPacket* input=av_packet_alloc();if(!input)return E_OUTOFMEMORY;
    int result=av_new_packet(input,static_cast<int>(packet.annex_b.size()));
    if(result>=0){
        std::memcpy(input->data,packet.annex_b.data(),packet.annex_b.size());
        input->pts=input->dts=packet.pts_100ns;
        input->duration=10000000ll/settings_.fps;
        if(packet.keyframe)input->flags|=AV_PKT_FLAG_KEY;
        result=avcodec_send_packet(context_,input);
    }
    av_packet_free(&input);
    return result<0?error(result):S_OK;
}
HRESULT D3D11HevcDecoder::Poll(DecodedFrame& frame){
    frame={};
    auto raw=av_frame_alloc();if(!raw)return E_OUTOFMEMORY;
    std::shared_ptr<AVFrame> sample(raw,[](AVFrame* p){av_frame_free(&p);});
    auto result=avcodec_receive_frame(context_,raw);if(result<0)return error(result);
    const auto profile=Is444(settings_.codec)?AV_PROFILE_HEVC_REXT:IsHdr(settings_.codec)?AV_PROFILE_HEVC_MAIN_10:AV_PROFILE_HEVC_MAIN;
    const auto pix=Is444(settings_.codec)?AV_PIX_FMT_YUV444P10:IsHdr(settings_.codec)?AV_PIX_FMT_YUV420P10:AV_PIX_FMT_YUV420P;
    if(raw->format!=AV_PIX_FMT_D3D11||!raw->data[0]||raw->width<32||raw->height<32||
        context_->profile!=profile||context_->sw_pix_fmt!=pix)
        return MF_E_INVALIDMEDIATYPE;
    if(raw->crop_left>size_t(raw->width)||raw->crop_right>size_t(raw->width)-raw->crop_left||
        raw->crop_top>size_t(raw->height)||raw->crop_bottom>size_t(raw->height)-raw->crop_top)
        return MF_E_INVALIDMEDIATYPE;
    auto width=size_t(raw->width)-raw->crop_left-raw->crop_right;
    auto height=size_t(raw->height)-raw->crop_top-raw->crop_bottom;
    if(width!=settings_.width||height!=settings_.height||((raw->crop_left|raw->crop_top)&1))
        return MF_E_INVALIDMEDIATYPE;
    auto texture=reinterpret_cast<ID3D11Texture2D*>(raw->data[0]);
    auto slice=reinterpret_cast<uintptr_t>(raw->data[1]);
    D3D11_TEXTURE2D_DESC desc{};texture->GetDesc(&desc);
    if(desc.Format!=output_format(settings_.codec)||slice>=desc.ArraySize||!desc.MipLevels||
        raw->crop_left+width>desc.Width||raw->crop_top+height>desc.Height)return MF_E_INVALIDMEDIATYPE;
    if(IsHdr(settings_.codec)&&(raw->color_primaries!=AVCOL_PRI_BT2020||raw->color_trc!=AVCOL_TRC_SMPTE2084||
        raw->colorspace!=AVCOL_SPC_BT2020_NCL||raw->color_range!=AVCOL_RANGE_MPEG))
        return MF_E_INVALIDMEDIATYPE;
    frame.texture=texture;frame.lease=std::move(sample);
    frame.subresource=D3D11CalcSubresource(0,static_cast<UINT>(slice),desc.MipLevels);
    frame.width=settings_.width;frame.height=settings_.height;frame.codec=settings_.codec;
    frame.source_x=static_cast<int32_t>(raw->crop_left);frame.source_y=static_cast<int32_t>(raw->crop_top);
    frame.pts_100ns=raw->pts==AV_NOPTS_VALUE?0:raw->pts;return S_OK;
}
}
