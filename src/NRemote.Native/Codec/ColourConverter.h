#pragma once
#include "VideoEncoder.h"

namespace nr {
// Exact GPU colour conversion for the advanced profiles. The source
// is BGRA8 SDR or FP16 linear scRGB, never an up-converted NV12 frame.
class ColourConverter final {
public:
    static HRESULT Create(ID3D11Device* device,const EncoderSettings& settings,std::unique_ptr<ColourConverter>& out);
    HRESULT Convert(ID3D11Texture2D* source,ComPtr<ID3D11Texture2D>& result,bool borrowed=false);
private:
    HRESULT Initialize(ID3D11Device* device,const EncoderSettings& settings);
    EncoderSettings settings_{};
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<ID3D11ComputeShader> luma_,chroma_;
    ComPtr<ID3D11Texture2D> source_;
    ComPtr<ID3D11ShaderResourceView> source_view_;
    HRESULT Allocate(ComPtr<ID3D11Texture2D>& texture,ComPtr<ID3D11UnorderedAccessView>& first,
        ComPtr<ID3D11UnorderedAccessView>& second);
};
}
