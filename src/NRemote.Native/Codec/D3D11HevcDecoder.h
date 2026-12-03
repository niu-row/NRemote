#pragma once
#include "VideoDecoder.h"

struct AVCodecContext;
namespace nr {
// FFmpeg parses HEVC syntax and drives D3D11VA; software pixel decoding
// is prohibited. The decoder and renderer use the same D3D11 device.
class D3D11HevcDecoder final : public VideoDecoder {
public:
    static HRESULT Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<VideoDecoder>& out);
    static bool Supported(ID3D11Device* device,uint32_t width,uint32_t height,VideoCodec codec=VideoCodec::HevcMain) noexcept;
    ~D3D11HevcDecoder() override;
    HRESULT Submit(const EncodedAccessUnit& packet) override;
    HRESULT Poll(DecodedFrame& frame) override;
    const std::wstring& Name()const noexcept override{return name_;}
private:
    D3D11HevcDecoder()=default;
    HRESULT Initialize(ID3D11Device* device,const EncoderSettings& settings);
    AVCodecContext* context_=nullptr;
    EncoderSettings settings_{};
    const std::wstring name_=L"FFmpeg HEVC D3D11VA";
};
}
