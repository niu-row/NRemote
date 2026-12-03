#include "nremote_native.h"
#include <Windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>

static HRESULT count_transforms(GUID category, GUID inputType, GUID outputType, UINT32 flags, uint32_t& count) {
    IMFActivate** activations = nullptr;
    UINT32 size = 0;
    MFT_REGISTER_TYPE_INFO input{MFMediaType_Video, inputType};
    MFT_REGISTER_TYPE_INFO output{MFMediaType_Video, outputType};
    HRESULT hr = MFTEnumEx(category, flags, &input, &output, &activations, &size);
    count = SUCCEEDED(hr) ? size : 0;
    if (activations) {
        for (UINT32 i = 0; i < size; ++i) if (activations[i]) activations[i]->Release();
        CoTaskMemFree(activations);
    }
    return hr;
}

NR_API int32_t nr_codec_probe(NrCodecProbe* probe) {
    if (!probe) return E_POINTER;
    *probe = {};
    HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(com) && com != RPC_E_CHANGED_MODE) return com;
    HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hr)) { if (SUCCEEDED(com)) CoUninitialize(); return hr; }
    constexpr UINT32 hw = MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;
    constexpr UINT32 sw = MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER;
    HRESULT first_error = S_OK;
    auto query = [&](GUID category, GUID input, GUID output, UINT32 flags, uint32_t& target) {
        auto result = count_transforms(category, input, output, flags, target);
        if (FAILED(result) && SUCCEEDED(first_error)) first_error = result;
    };
    query(MFT_CATEGORY_VIDEO_ENCODER, MFVideoFormat_NV12, MFVideoFormat_H264, hw, probe->h264_hardware_encoders);
    query(MFT_CATEGORY_VIDEO_DECODER, MFVideoFormat_H264, MFVideoFormat_NV12, hw, probe->h264_hardware_decoders);
    query(MFT_CATEGORY_VIDEO_ENCODER, MFVideoFormat_NV12, MFVideoFormat_HEVC, hw, probe->hevc_hardware_encoders);
    query(MFT_CATEGORY_VIDEO_DECODER, MFVideoFormat_HEVC, MFVideoFormat_NV12, hw, probe->hevc_hardware_decoders);
    query(MFT_CATEGORY_VIDEO_ENCODER, MFVideoFormat_NV12, MFVideoFormat_H264, sw, probe->h264_software_encoders);
    query(MFT_CATEGORY_VIDEO_DECODER, MFVideoFormat_H264, MFVideoFormat_NV12, sw, probe->h264_software_decoders);
    query(MFT_CATEGORY_VIDEO_ENCODER, MFVideoFormat_NV12, MFVideoFormat_HEVC, sw, probe->hevc_software_encoders);
    query(MFT_CATEGORY_VIDEO_DECODER, MFVideoFormat_HEVC, MFVideoFormat_NV12, sw, probe->hevc_software_decoders);
    MFShutdown();
    if (SUCCEEDED(com)) CoUninitialize();
    return first_error;
}
