#pragma once
#include <d3d11_1.h>
#include <wrl/client.h>
#include <cstdint>

using Microsoft::WRL::ComPtr;

namespace nl {

// Converts BGRA8 texture to NV12 (BT.709 Full Range) on GPU via ID3D11VideoProcessor.
// Also handles scaling when input dimensions != output dimensions.
class ColorConverter {
public:
    ColorConverter() = default;
    ~ColorConverter();

    bool Initialize(
        ID3D11Device* device,
        ID3D11DeviceContext* context,
        uint32_t inW, uint32_t inH,
        uint32_t outW, uint32_t outH);
    void Shutdown();

    bool Convert(ID3D11Texture2D* srcBgra, ID3D11Texture2D* dstNv12);

private:
    ComPtr<ID3D11Device> m_device;
    ComPtr<ID3D11DeviceContext> m_context;
    ComPtr<ID3D11VideoDevice> m_videoDevice;
    ComPtr<ID3D11VideoContext> m_videoContext;
    ComPtr<ID3D11VideoProcessorEnumerator> m_enumerator;
    ComPtr<ID3D11VideoProcessor> m_processor;

    uint32_t m_inW = 0, m_inH = 0;
    uint32_t m_outW = 0, m_outH = 0;
};

} // namespace nl
