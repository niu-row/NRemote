#include "VideoEncoder.h"
#include "ColourConverter.h"
#include "../../NRemote.Media/Codec/HevcFormat.h"
#include <d3d11_1.h>
#include <dxgi.h>
#include <d3d10.h>
#include <mferror.h>
#include <codecapi.h>
#include <icodecapi.h>
#include <algorithm>
#include <cstring>
#include <new>
#include <limits>
#include <utility>

namespace nr {
namespace {
#define NR_TRY(expr) do { const HRESULT nr_hr_ = (expr); if (FAILED(nr_hr_)) return nr_hr_; } while (0)

void codec_uint(ICodecAPI* codec, const GUID& key, UINT32 value) {
    if (!codec) return;
    VARIANT v{}; v.vt = VT_UI4; v.ulVal = value;
    codec->SetValue(&key, &v);
}
void codec_bool(ICodecAPI* codec, const GUID& key, bool value) {
    if (!codec) return;
    VARIANT v{}; v.vt = VT_BOOL; v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
    codec->SetValue(&key, &v);
}
HRESULT media_type(const EncoderSettings& s, const GUID& subtype, IMFMediaType** result) {
    ComPtr<IMFMediaType> t;
    NR_TRY(MFCreateMediaType(&t));
    NR_TRY(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    NR_TRY(t->SetGUID(MF_MT_SUBTYPE, subtype));
    NR_TRY(MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, s.width, s.height));
    NR_TRY(MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, s.fps, 1));
    NR_TRY(MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    NR_TRY(t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    NR_TRY(t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235));
    NR_TRY(t->SetUINT32(MF_MT_YUV_MATRIX, IsHdr(s.codec)?MFVideoTransferMatrix_BT2020_10:MFVideoTransferMatrix_BT709));
    NR_TRY(t->SetUINT32(MF_MT_VIDEO_PRIMARIES, IsHdr(s.codec)?MFVideoPrimaries_BT2020:MFVideoPrimaries_BT709));
    NR_TRY(t->SetUINT32(MF_MT_TRANSFER_FUNCTION, IsHdr(s.codec)?MFVideoTransFunc_2084:MFVideoTransFunc_709));
    *result = t.Detach();
    return S_OK;
}

const GUID& subtype(VideoCodec codec) {
    return IsHevc(codec)?MFVideoFormat_HEVC:MFVideoFormat_H264;
}
const GUID& input_subtype(VideoCodec codec){
    return Is444(codec)?MFVideoFormat_Y410:IsHdr(codec)?MFVideoFormat_P010:MFVideoFormat_NV12;
}
DXGI_FORMAT input_format(VideoCodec codec){
    return Is444(codec)?DXGI_FORMAT_Y410:IsHdr(codec)?DXGI_FORMAT_P010:DXGI_FORMAT_NV12;
}
DXGI_FORMAT source_format(VideoCodec codec){
    return IsHdr(codec)?DXGI_FORMAT_R16G16B16A16_FLOAT:DXGI_FORMAT_B8G8R8A8_UNORM;
}
UINT32 profile(VideoCodec codec){
    if(Is444(codec))return eAVEncH265VProfile_Main_444_10;
    if(IsHdr(codec))return eAVEncH265VProfile_Main_420_10;
    return IsHevc(codec)?UINT32(eAVEncH265VProfile_Main_420_8):UINT32(eAVEncH264VProfile_Main);
}
}

HRESULT VideoEncoder::Create(ID3D11Device* device, const EncoderSettings& settings,
    std::unique_ptr<VideoEncoder>& out) {
    if (!device || !ValidCodec(settings.codec) || settings.width < 32 || settings.height < 32 || settings.width > 8192 ||
        settings.height > 8192 || (settings.width & 1) || (settings.height & 1) ||
        settings.fps < 1 || settings.fps > 240 || settings.bitrate < 100000 ||
        settings.bitrate > 500000000) return E_INVALIDARG;
    out.reset();
    ComPtr<IDXGIDevice> dxgi;
    NR_TRY(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
    ComPtr<IDXGIAdapter> adapter;
    NR_TRY(dxgi->GetAdapter(&adapter));
    DXGI_ADAPTER_DESC desc{};
    NR_TRY(adapter->GetDesc(&desc));
    ComPtr<IMFAttributes> attributes;
    NR_TRY(MFCreateAttributes(&attributes, 1));
    NR_TRY(attributes->SetBlob(MFT_ENUM_ADAPTER_LUID,
        reinterpret_cast<UINT8*>(&desc.AdapterLuid), sizeof(desc.AdapterLuid)));
    IMFActivate** raw = nullptr;
    UINT32 count = 0;
    MFT_REGISTER_TYPE_INFO in{MFMediaType_Video, input_subtype(settings.codec)};
    MFT_REGISTER_TYPE_INFO output{MFMediaType_Video, subtype(settings.codec)};
    NR_TRY(MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
        &in, &output, attributes.Get(), &raw, &count));
    struct Activations {
        IMFActivate** p; UINT32 n;
        ~Activations() { if (p) { for (UINT32 i=0; i<n; ++i) if (p[i]) p[i]->Release(); CoTaskMemFree(p); } }
    } cleanup{raw, count};
    HRESULT last = MF_E_TOPO_CODEC_NOT_FOUND;
    for (UINT32 i=0; i<count; ++i) {
        auto encoder = std::unique_ptr<VideoEncoder>(new VideoEncoder());
        last = encoder->Initialize(device, raw[i], settings);
        if (SUCCEEDED(last)) { out = std::move(encoder); return S_OK; }
    }
    return last;
}

HRESULT VideoEncoder::Initialize(ID3D11Device* device, IMFActivate* activation, const EncoderSettings& settings) {
    settings_ = settings;
    device_ = device;
    device_->GetImmediateContext(&context_);
    ComPtr<ID3D10Multithread> threading;
    if (SUCCEEDED(context_.As(&threading))) threading->SetMultithreadProtected(TRUE);
    if(Is444(settings.codec)||IsHdr(settings.codec)){
        NR_TRY(ColourConverter::Create(device_.Get(),settings,colour_));
    }else{
        NR_TRY(device_.As(&video_device_));
        NR_TRY(context_.As(&video_context_));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
        content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        content.InputFrameRate = {settings.fps, 1};
        content.InputWidth = settings.width; content.InputHeight = settings.height;
        content.OutputFrameRate = {settings.fps, 1};
        content.OutputWidth = settings.width; content.OutputHeight = settings.height;
        content.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        NR_TRY(video_device_->CreateVideoProcessorEnumerator(&content, &vp_enum_));
        UINT inSupport = 0, outSupport = 0;
        NR_TRY(vp_enum_->CheckVideoProcessorFormat(source_format(settings.codec), &inSupport));
        NR_TRY(vp_enum_->CheckVideoProcessorFormat(input_format(settings.codec), &outSupport));
        if (!(inSupport & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT) ||
            !(outSupport & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) return MF_E_INVALIDMEDIATYPE;
        NR_TRY(video_device_->CreateVideoProcessor(vp_enum_.Get(), 0, &processor_));
        video_context_->VideoProcessorSetStreamFrameFormat(processor_.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        video_context_->VideoProcessorSetStreamAutoProcessingMode(processor_.Get(), 0, FALSE);
        RECT rect{0,0,static_cast<LONG>(settings.width),static_cast<LONG>(settings.height)};
        video_context_->VideoProcessorSetStreamSourceRect(processor_.Get(), 0, TRUE, &rect);
        video_context_->VideoProcessorSetStreamDestRect(processor_.Get(), 0, TRUE, &rect);
        video_context_->VideoProcessorSetOutputTargetRect(processor_.Get(), TRUE, &rect);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE input_space{}, output_space{};
        input_space.RGB_Range = 0; input_space.YCbCr_Matrix = 1;
        input_space.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        output_space.YCbCr_Matrix = 1;
        output_space.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        video_context_->VideoProcessorSetStreamColorSpace(processor_.Get(), 0, &input_space);
        video_context_->VideoProcessorSetOutputColorSpace(processor_.Get(), &output_space);
    }

    activation_ = activation;
    WCHAR* label = nullptr; UINT32 labelLength = 0;
    if (SUCCEEDED(activation_->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &label, &labelLength))) {
        name_ = label ? label : L"Hardware video MFT"; CoTaskMemFree(label);
    }
    NR_TRY(activation_->ActivateObject(IID_PPV_ARGS(&transform_)));
    ComPtr<IMFAttributes> attrs;
    NR_TRY(transform_->GetAttributes(&attrs));
    UINT32 async = 0;
    NR_TRY(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &async));
    if (!async) return MF_E_INVALIDMEDIATYPE;
    NR_TRY(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
    UINT reset = 0;
    NR_TRY(MFCreateDXGIDeviceManager(&reset, &manager_));
    NR_TRY(manager_->ResetDevice(device_.Get(), reset));
    NR_TRY(transform_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager_.Get())));
    NR_TRY(transform_.As(&events_));
    wake_.Attach(new EncoderEventWake(events_.Get()));
    if(!wake_->Handle())return HRESULT_FROM_WIN32(GetLastError());
    DWORD inCount=0,outCount=0;
    NR_TRY(transform_->GetStreamCount(&inCount,&outCount));
    if (inCount != 1 || outCount != 1) return MF_E_INVALIDSTREAMNUMBER;
    HRESULT ids = transform_->GetStreamIDs(1,&input_id_,1,&output_id_);
    if (FAILED(ids) && ids != E_NOTIMPL) return ids;

    ComPtr<ICodecAPI> codec;
    transform_.As(&codec);
    codec_bool(codec.Get(), CODECAPI_AVLowLatencyMode, true);
    codec_uint(codec.Get(), CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR);
    codec_uint(codec.Get(), CODECAPI_AVEncCommonMeanBitRate, settings.bitrate);
    codec_uint(codec.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
    codec_uint(codec.Get(), CODECAPI_AVEncMPVGOPSize, settings.fps * 2);
    ComPtr<IMFMediaType> output, input;
    NR_TRY(media_type(settings, subtype(settings.codec), &output));
    NR_TRY(output->SetUINT32(MF_MT_AVG_BITRATE, settings.bitrate));
    NR_TRY(output->SetUINT32(MF_MT_MPEG2_PROFILE, profile(settings.codec)));
    NR_TRY(transform_->SetOutputType(output_id_, output.Get(), 0));
    NR_TRY(media_type(settings, input_subtype(settings.codec), &input));
    NR_TRY(transform_->SetInputType(input_id_, input.Get(), 0));
    MFT_INPUT_STREAM_INFO input_info{};
    // Only reuse input pixels with a transform that does not process its
    // input in-place. Samples and timestamps themselves are always distinct.
    can_reuse_conversion_=SUCCEEDED(transform_->GetInputStreamInfo(input_id_,&input_info))&&
        !(input_info.dwFlags&MFT_INPUT_STREAM_PROCESSES_IN_PLACE);
    UpdateSequenceHeader(); // Some hardware transforms publish headers with their first IDR.
    NR_TRY(transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
    NR_TRY(transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    streaming_ = true;
    return S_OK;
}

VideoEncoder::~VideoEncoder() {
    if(wake_)wake_->Stop();
    if (transform_) {
        if (streaming_) {
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, input_id_);
            transform_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        }
        transform_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, 0);
    }
    events_.Reset();
    transform_.Reset();
    if (activation_) activation_->ShutdownObject();
    wake_.Reset();
}

HRESULT VideoEncoder::PumpEvents() {
    ComPtr<IMFMediaEvent> completed;
    const auto state=wake_->Take(completed);
    if(state==S_FALSE)return S_OK;
    NR_TRY(state);
    for (unsigned i=0; i<128; ++i) {
        ComPtr<IMFMediaEvent> event;
        if(completed)event=std::move(completed);
        else{
            const auto hr=events_->GetEvent(MF_EVENT_FLAG_NO_WAIT,&event);
            if(hr==MF_E_NO_EVENTS_AVAILABLE)return wake_->Arm();
            NR_TRY(hr);
        }
        HRESULT status = S_OK;
        NR_TRY(event->GetStatus(&status));
        NR_TRY(status);
        MediaEventType type = MEUnknown;
        NR_TRY(event->GetType(&type));
        if (type == METransformNeedInput) ++needs_input_;
        else if (type == METransformHaveOutput) ++have_output_;
        if (needs_input_ > 64 || have_output_ > 64) return E_UNEXPECTED;
    }
    return wake_->Arm();
}

HRESULT VideoEncoder::ConvertBorrowedCopy(ID3D11Texture2D* source,ComPtr<ID3D11Texture2D>& result){
    // Some capture drivers do not expose a resource that can be bound
    // directly as a video processor/shader input. Keep a single compatible
    // fallback texture, and use it only after a genuine binding failure.
    if(!borrowed_copy_){
        D3D11_TEXTURE2D_DESC desc{};source->GetDesc(&desc);
        desc.Usage=D3D11_USAGE_DEFAULT;desc.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
        desc.CPUAccessFlags=0;desc.MiscFlags=0;
        NR_TRY(device_->CreateTexture2D(&desc,nullptr,&borrowed_copy_));
    }
    context_->CopyResource(borrowed_copy_.Get(),source);
    return Convert(borrowed_copy_.Get(),result,false);
}
HRESULT VideoEncoder::Convert(ID3D11Texture2D* bgra, ComPtr<ID3D11Texture2D>& nv12,bool borrowed) {
    if (!bgra) return E_POINTER;
    if(borrowed&&borrowed_copy_)return ConvertBorrowedCopy(bgra,nv12);
    if(colour_){
        auto hr=colour_->Convert(bgra,nv12,borrowed);
        if(borrowed&&(hr==E_INVALIDARG||hr==DXGI_ERROR_UNSUPPORTED))return ConvertBorrowedCopy(bgra,nv12);
        return hr;
    }
    D3D11_TEXTURE2D_DESC input{};
    bgra->GetDesc(&input);
    if (input.Width != settings_.width || input.Height != settings_.height ||
        input.Format != source_format(settings_.codec)) return MF_E_INVALIDMEDIATYPE;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = input.Width; desc.Height = input.Height;
    desc.MipLevels = 1; desc.ArraySize = 1; desc.Format = input_format(settings_.codec);
    desc.SampleDesc.Count = 1; desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET;
    // Each sample owns its texture until the asynchronous transform releases it.
    NR_TRY(device_->CreateTexture2D(&desc, nullptr, &nv12));
    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv{};
    iv.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    ComPtr<ID3D11VideoProcessorInputView> transient;
    ID3D11VideoProcessorInputView* source_view=nullptr;
    if(borrowed){
        const auto hr=video_device_->CreateVideoProcessorInputView(bgra,vp_enum_.Get(),&iv,&transient);
        if(hr==E_INVALIDARG||hr==DXGI_ERROR_UNSUPPORTED)return ConvertBorrowedCopy(bgra,nv12);
        NR_TRY(hr);
        source_view=transient.Get();
    }else{
        if(input_texture_.Get()!=bgra||!input_view_){
            ComPtr<ID3D11VideoProcessorInputView> view;
            NR_TRY(video_device_->CreateVideoProcessorInputView(bgra,vp_enum_.Get(),&iv,&view));
            input_texture_=bgra;input_view_=std::move(view);
        }
        source_view=input_view_.Get();
    }
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov{};
    ov.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    ComPtr<ID3D11VideoProcessorOutputView> out_view;
    NR_TRY(video_device_->CreateVideoProcessorOutputView(nv12.Get(), vp_enum_.Get(), &ov, &out_view));
    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE; stream.pInputSurface = source_view;
    NR_TRY(video_context_->VideoProcessorBlt(processor_.Get(), out_view.Get(), 0, 1, &stream));
    return device_->GetDeviceRemovedReason();
}

HRESULT VideoEncoder::Submit(ID3D11Texture2D* bgra, int64_t pts_100ns, bool force_idr,uint64_t source_revision,bool borrowed) {
    NR_TRY(PumpEvents());
    // Backpressure drops only unsubmitted source frames, never a coded reference frame.
    if(pending_.Stalled(EncoderWindow::Clock::now()))return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    if(!needs_input_||have_output_>0||pending_.Full())return S_FALSE;
    ComPtr<ID3D11Texture2D> nv12;
    if(can_reuse_conversion_&&source_revision&&source_revision==converted_revision_&&converted_)
        nv12=converted_;
    else{
        NR_TRY(Convert(bgra,nv12,borrowed));
        if(can_reuse_conversion_&&source_revision){converted_=nv12;converted_revision_=source_revision;}
        else{converted_.Reset();converted_revision_=0;}
    }
    ComPtr<IMFMediaBuffer> buffer;
    NR_TRY(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), nv12.Get(), 0, FALSE, &buffer));
    DWORD maximum=0;
    NR_TRY(buffer->GetMaxLength(&maximum));
    NR_TRY(buffer->SetCurrentLength(maximum));
    ComPtr<IMFSample> sample;
    NR_TRY(MFCreateSample(&sample));
    NR_TRY(sample->AddBuffer(buffer.Get()));
    NR_TRY(sample->SetSampleTime(pts_100ns));
    NR_TRY(sample->SetSampleDuration(10000000ll / settings_.fps));
    if (force_idr) {
        ComPtr<ICodecAPI> codec;
        if (SUCCEEDED(transform_.As(&codec))) codec_uint(codec.Get(), CODECAPI_AVEncVideoForceKeyFrame, 1);
    }
    auto hr = transform_->ProcessInput(input_id_, sample.Get(), 0);
    if (hr == MF_E_NOTACCEPTING) return S_FALSE;
    NR_TRY(hr);
    --needs_input_;
    pending_.Accept(pts_100ns,EncoderWindow::Clock::now());
    return S_OK;
}

HRESULT VideoEncoder::UpdateSequenceHeader() {
    ComPtr<IMFMediaType> type;
    NR_TRY(transform_->GetOutputCurrentType(output_id_, &type));
    UINT32 size=0;
    if (FAILED(type->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER, &size)) || !size || size>65536) return S_FALSE;
    std::vector<uint8_t> raw(size);VideoBytes parsed;
    NR_TRY(type->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER, raw.data(), size, nullptr));
    if (ReadConfiguration(settings_.codec,raw.data(),raw.size(),parsed))
        sequence_header_ = std::move(parsed);
    return S_OK;
}

HRESULT VideoEncoder::ReadOutput(EncodedAccessUnit& packet) {
    MFT_OUTPUT_STREAM_INFO info{};
    NR_TRY(transform_->GetOutputStreamInfo(output_id_, &info));
    MFT_OUTPUT_DATA_BUFFER output{};
    output.dwStreamID = output_id_;
    ComPtr<IMFSample> caller;
    if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
        const DWORD size = (std::max)(info.cbSize, 65536ul);
        if (size > 64u*1024u*1024u) return E_OUTOFMEMORY;
        ComPtr<IMFMediaBuffer> buffer;
        NR_TRY(MFCreateAlignedMemoryBuffer(size, info.cbAlignment ? info.cbAlignment-1 : 0, &buffer));
        NR_TRY(MFCreateSample(&caller));
        NR_TRY(caller->AddBuffer(buffer.Get()));
        output.pSample = caller.Get();
    }
    DWORD status=0;
    HRESULT hr = transform_->ProcessOutput(0,1,&output,&status);
    if (output.pEvents) output.pEvents->Release();
    ComPtr<IMFSample> sample;
    if (output.pSample == caller.Get()) sample = caller;
    else if (output.pSample) sample.Attach(output.pSample);
    if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
        for (DWORD i=0;;++i) {
            ComPtr<IMFMediaType> candidate;
            auto next = transform_->GetOutputAvailableType(output_id_, i, &candidate);
            if (FAILED(next)) return next;
            GUID candidate_subtype{};
            if (SUCCEEDED(candidate->GetGUID(MF_MT_SUBTYPE,&candidate_subtype)) && candidate_subtype == subtype(settings_.codec)) {
                NR_TRY(transform_->SetOutputType(output_id_,candidate.Get(),0));
                UpdateSequenceHeader();
                return S_FALSE;
            }
        }
    }
    NR_TRY(hr);
    if (!sample || (output.dwStatus & MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE)) return S_FALSE;
    ComPtr<IMFMediaBuffer> buffer;
    NR_TRY(sample->ConvertToContiguousBuffer(&buffer));
    BYTE* data=nullptr; DWORD length=0;
    NR_TRY(buffer->Lock(&data,nullptr,&length));
    struct Unlock { IMFMediaBuffer* b; ~Unlock(){ b->Unlock(); } } unlock{buffer.Get()};
    if (!NormalizeAnnexB(data,length,packet.annex_b)) return MF_E_INVALID_STREAM_DATA;
    const auto coded=InspectAccessUnit(settings_.codec,packet.annex_b);
    const HRESULT timestamp=sample->GetSampleTime(&packet.pts_100ns);
    if(coded.picture){
        NR_TRY(timestamp);
        pending_.CompleteThrough(packet.pts_100ns);
    }
    packet.keyframe=coded.keyframe;
    // Remember complete parameter sets from actual coded output, including
    // MFTs that emit a configuration-only sample before the first keyframe.
    const bool hevc=IsHevc(settings_.codec);
    if(coded.parameter_sets){
        VideoBytes headers;
        VisitNals(packet.annex_b,[&](const uint8_t* p,size_t n){
            int type=NalType(settings_.codec,p,n);
            if(hevc?(type>=32&&type<=34):(type==7||type==8))AppendNal(headers,p,n);
        });
        if(headers.size()<=65536&&ParameterSets(settings_.codec,headers))sequence_header_=std::move(headers);
    }
    if(packet.keyframe&&!coded.parameter_sets){
        UpdateSequenceHeader();
        if(sequence_header_.empty()||sequence_header_.size()+packet.annex_b.size()>MaxAccessUnit)return MF_E_INVALID_STREAM_DATA;
        packet.annex_b.insert(packet.annex_b.begin(),sequence_header_.begin(),sequence_header_.end());
        if(!ParameterSets(settings_.codec,packet.annex_b))return MF_E_INVALID_STREAM_DATA;
    }
    if((Is444(settings_.codec)||IsHdr(settings_.codec))&&!HevcSpsMatches(settings_,packet.annex_b,packet.keyframe))
        return MF_E_INVALID_STREAM_DATA;
    return S_OK;
}

HRESULT VideoEncoder::Poll(EncodedAccessUnit& packet) {
    packet = {};
    NR_TRY(PumpEvents());
    while(have_output_){
        --have_output_;
        const auto hr=ReadOutput(packet);
        if(hr!=S_FALSE)return hr;
        // An empty/configuration-change event must not make already
        // advertised output sleep until another notification arrives.
        packet={};
    }
    return S_FALSE;
}
}
