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
    HRESULT CaptureLatest(uint32_t timeout_ms, MediaTiming* timing=nullptr);
    HRESULT SubmitLatest(int64_t pts_100ns,bool force_idr,bool repeat);
    HANDLE CaptureWakeHandle() const noexcept {return static_cast<HANDLE>(nr_capture_wake_handle(capture_));}
    HANDLE EncoderWakeHandle() const noexcept {return encoder_->WakeHandle();}
    bool EncoderIdle() const noexcept {return encoder_->Idle();}
    HRESULT Poll(EncodedAccessUnit& packet);
    bool DirectCapture() const noexcept {return Cursorless()&&!encoder_->CopiesBorrowedSource();}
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
    uint64_t revision_=1;
    bool fresh_=true;
    std::wstring adapter_name_;
};
}
