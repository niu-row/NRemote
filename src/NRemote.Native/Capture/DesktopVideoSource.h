#pragma once
#include "nremote_native.h"
#include "../Codec/VideoEncoder.h"
#include "../../NRemote.Media/Timing/MediaTiming.h"

namespace nr {
// Single-worker desktop source. Produces bounded-latency Annex-B access units;
// frame pacing and packet delivery are supplied by the owning media session.
class DesktopVideoSource final {
public:
    static HRESULT Create(const wchar_t* display_id, uint32_t fps, uint32_t bitrate,
        std::unique_ptr<DesktopVideoSource>& out, VideoCodec codec=VideoCodec::H264Main,bool cursorless=false);
    ~DesktopVideoSource();
    HRESULT SubmitFrame(int64_t pts_100ns, bool force_idr, uint32_t capture_timeout_ms, MediaTiming* timing=nullptr);
    HRESULT Poll(EncodedAccessUnit& packet);
    bool Cursorless() const noexcept {return nr_capture_cursorless(capture_)!=0;}
    const EncoderSettings& Settings() const noexcept { return settings_; }
    const std::wstring& EncoderName() const noexcept { return encoder_->Name(); }
    const std::wstring& AdapterName() const noexcept { return adapter_name_; }
    DesktopVideoSource(const DesktopVideoSource&) = delete;
    DesktopVideoSource& operator=(const DesktopVideoSource&) = delete;
private:
    DesktopVideoSource() = default;
    NrCapture* capture_ = nullptr;
    std::unique_ptr<VideoEncoder> encoder_;
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11Texture2D> frame_;
    EncoderSettings settings_{};
    std::wstring adapter_name_;
};
}
