#pragma once
#include "../../NRemote.Media/Codec/VideoTypes.h"
#include "../../NRemote.Media/Timing/EncoderWindow.h"
#include "EncoderEventWake.h"
#include <Windows.h>
#include <d3d11.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <wrl/client.h>
#include <memory>
#include <vector>
#include <string>
#include <stdint.h>

namespace nr {
using Microsoft::WRL::ComPtr;

// Owned by one MTA media worker. MFStartup must remain active for its lifetime.
// The D3D11 input, video processor and hardware MFT share the same adapter/device.
class ColourConverter;
class VideoEncoder final {
public:
    static HRESULT Create(ID3D11Device* device, const EncoderSettings& settings,
                          std::unique_ptr<VideoEncoder>& out);
    ~VideoEncoder();
    HRESULT Submit(ID3D11Texture2D* bgra, int64_t pts_100ns, bool force_idr,uint64_t source_revision=0,bool borrowed=false);
    HRESULT Poll(EncodedAccessUnit& packet);
    HANDLE WakeHandle() const noexcept {return wake_?wake_->Handle():nullptr;}
    bool CopiesBorrowedSource() const noexcept {return borrowed_copy_!=nullptr;}
    bool Idle() const noexcept {return pending_.Empty()&&have_output_==0;}
    const std::wstring& Name() const noexcept { return name_; }
    VideoEncoder(const VideoEncoder&) = delete;
    VideoEncoder& operator=(const VideoEncoder&) = delete;

private:
    VideoEncoder() = default;
    HRESULT Initialize(ID3D11Device* device, IMFActivate* activation, const EncoderSettings& settings);
    HRESULT PumpEvents();
    HRESULT Convert(ID3D11Texture2D* bgra, ComPtr<ID3D11Texture2D>& nv12,bool borrowed);
    HRESULT ConvertBorrowedCopy(ID3D11Texture2D* source,ComPtr<ID3D11Texture2D>& result);
    HRESULT UpdateSequenceHeader();
    HRESULT ReadOutput(EncodedAccessUnit& packet);

    EncoderSettings settings_{};
    std::unique_ptr<ColourConverter> colour_;
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<ID3D11VideoDevice> video_device_;
    ComPtr<ID3D11VideoContext> video_context_;
    ComPtr<ID3D11VideoProcessorEnumerator> vp_enum_;
    ComPtr<ID3D11VideoProcessor> processor_;
    ComPtr<ID3D11Texture2D> converted_,input_texture_,borrowed_copy_;
    ComPtr<ID3D11VideoProcessorInputView> input_view_;
    uint64_t converted_revision_=0;
    bool can_reuse_conversion_=false;
    ComPtr<IMFDXGIDeviceManager> manager_;
    ComPtr<IMFActivate> activation_;
    ComPtr<IMFTransform> transform_;
    ComPtr<IMFMediaEventGenerator> events_;
    ComPtr<EncoderEventWake> wake_;
    DWORD input_id_ = 0, output_id_ = 0;
    unsigned needs_input_ = 0, have_output_ = 0;
    EncoderWindow pending_;
    bool streaming_ = false;
    std::wstring name_;
    VideoBytes sequence_header_;
};
}
