#pragma once
#include <d3d11.h>
#include <wrl/client.h>
#include <mfapi.h>
#include <mftransform.h>
#include <strmif.h>
#include <codecapi.h>
#include <cstdint>
#include <string>
#include <vector>
#include "nvenc_encoder.h"
#include "color_converter.h"

using Microsoft::WRL::ComPtr;

namespace nl {

// Fallback hardware/software Media Foundation Transform encoder (H.264/HEVC)
class MftEncoder {
public:
    MftEncoder() = default;
    ~MftEncoder();

    bool Initialize(
        ID3D11Device* captureDevice,
        ID3D11DeviceContext* captureContext,
        uint32_t captureW, uint32_t captureH,
        uint32_t outW, uint32_t outH,
        int32_t fps,
        int32_t bitrateKbps,
        int32_t codec,
        std::string& outError);
    void Shutdown();

    bool Encode(ID3D11Texture2D* srcBgra, bool forceIdr, EncodedPacket& outPacket, double& outEncodeMs);
    bool ReconfigureBitrate(int32_t bitrateKbps);
    const std::string& GetEncoderName() const { return m_name; }
    int32_t GetCodec() const { return m_codec; }
    int32_t GetBitrateKbps() const { return m_bitrateKbps; }

private:
    ComPtr<ID3D11Device> m_device;
    ComPtr<ID3D11DeviceContext> m_context;
    ColorConverter m_converter;
    ComPtr<ID3D11Texture2D> m_nv12Tex;
    ComPtr<ID3D11Texture2D> m_nv12Staging;
    ComPtr<IMFTransform> m_mft;
    ComPtr<ICodecAPI> m_codecApi;

    uint32_t m_outW = 0, m_outH = 0;
    int32_t m_fps = 60;
    int32_t m_bitrateKbps = 25000;
    int32_t m_codec = 1;
    int64_t m_sampleIndex = 0;
    std::string m_name;
    bool m_mfStarted = false;
};

} // namespace nl
