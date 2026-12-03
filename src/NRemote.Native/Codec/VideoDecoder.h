#pragma once
#include "VideoEncoder.h"

namespace nr {
struct DecodedFrame {
    ComPtr<IMFSample> sample; // Retains a Media Foundation surface lease.
    std::shared_ptr<void> lease; // Retains a D3D11VA AVFrame surface lease.
    ComPtr<ID3D11Texture2D> texture;
    uint32_t subresource = 0;
    VideoCodec codec=VideoCodec::H264Main;
    uint32_t width = 0, height = 0;
    int32_t source_x = 0, source_y = 0;
    int64_t pts_100ns = 0;
};

class VideoDecoder {
public:
    static HRESULT Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<VideoDecoder>& out);
    virtual ~VideoDecoder()=default;
    virtual HRESULT Submit(const EncodedAccessUnit& packet)=0;
    virtual HRESULT Poll(DecodedFrame& frame)=0;
    virtual const std::wstring& Name() const noexcept=0;
protected:
    VideoDecoder()=default;
};
class MftVideoDecoder final : public VideoDecoder {
public:
    static HRESULT Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<VideoDecoder>& out);
    ~MftVideoDecoder() override;
    HRESULT Submit(const EncodedAccessUnit& packet) override;
    HRESULT Poll(DecodedFrame& frame) override;
    const std::wstring& Name() const noexcept override { return name_; }
    MftVideoDecoder(const MftVideoDecoder&) = delete;
    MftVideoDecoder& operator=(const MftVideoDecoder&) = delete;
private:
    MftVideoDecoder() = default;
    HRESULT Initialize(ID3D11Device* device, IMFActivate* activation, const EncoderSettings& settings);
    HRESULT SelectOutput();
    EncoderSettings settings_{};
    ComPtr<IMFDXGIDeviceManager> manager_;
    ComPtr<IMFActivate> activation_;
    ComPtr<IMFTransform> transform_;
    DWORD input_id_ = 0, output_id_ = 0;
    uint32_t width_ = 0, height_ = 0;
    int32_t source_x_ = 0, source_y_ = 0;
    bool streaming_ = false;
    std::wstring name_;
};

// Converts a decoded GPU surface into an RGB GPU render target. A future swap chain
// supplies the render target, allowing the same path to render without CPU readback.
class VideoOutput final {
public:
    static HRESULT Create(ID3D11Device* device, uint32_t width, uint32_t height,
        uint32_t output_width, uint32_t output_height, uint32_t fps, std::unique_ptr<VideoOutput>& out,VideoCodec codec=VideoCodec::H264Main);
    HRESULT Render(const DecodedFrame& frame, ID3D11Texture2D* target, const RECT* source=nullptr, const RECT* dest=nullptr);
private:
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11VideoDevice> video_device_;
    ComPtr<ID3D11VideoContext> context_;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator_;
    ComPtr<ID3D11VideoProcessor> processor_;
    uint32_t width_ = 0, height_ = 0, output_width_ = 0, output_height_ = 0;
    VideoCodec codec_=VideoCodec::H264Main;
};
}
