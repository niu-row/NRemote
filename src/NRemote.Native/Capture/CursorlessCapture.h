#pragma once
#include "nremote_native.h"
#include <Windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <memory>
namespace nr {
class CursorlessCapture {
public:
    static std::unique_ptr<CursorlessCapture> Open(ID3D11Device* device,HMONITOR monitor,UINT width,UINT height) noexcept;
    ~CursorlessCapture();
    HANDLE WakeHandle() const noexcept;
    HRESULT Next(ID3D11Device* device,uint32_t timeout,
        Microsoft::WRL::ComPtr<ID3D11Texture2D>& output,NrFrame* info) noexcept;
private:
    CursorlessCapture();
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
}
