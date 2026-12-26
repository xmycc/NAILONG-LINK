#pragma once
#include <d3d11_4.h>
#include <wrl/client.h>
#include <cstdint>
#include <string>
#include <vector>

#include "nvEncodeAPI.h"
#include "color_converter.h"

using Microsoft::WRL::ComPtr;

namespace nl {

struct EncodedPacket {
    std::vector<uint8_t> data;
    bool isKeyframe = false;
    int32_t codec = 0; // 0=HEVC, 1=H264
    uint64_t encodeMs = 0;
};

class NvencEncoder {
public:
    NvencEncoder() = default;
    ~NvencEncoder();

    bool Initialize(
        ID3D11Device* captureDevice,
        ID3D11DeviceContext* captureContext,
        uint32_t captureW, uint32_t captureH,
        uint32_t outW, uint32_t outH,
        int32_t fps,
        int32_t bitrateKbps,
        int32_t codec, // 0=HEVC, 1=H264
        std::string& outError);

    void Shutdown();

    bool Encode(ID3D11Texture2D* srcBgraOnCaptureDevice, bool forceIdr, EncodedPacket& outPacket, double& outEncodeMs);
    bool ReconfigureBitrate(int32_t bitrateKbps);

    const std::string& GetEncoderName() const { return m_encoderName; }
    bool IsCrossAdapterBridge() const { return m_crossAdapter; }
    int32_t GetCodec() const { return m_codec; }
    int32_t GetBitrateKbps() const { return m_bitrateKbps; }

private:
    bool InitNvidiaDevice(ID3D11Device* captureDevice, ID3D11DeviceContext* captureContext, uint32_t inW, uint32_t inH, std::string& outError);
    bool LoadNvencFunctions(std::string& outError);
    bool InitSession(std::string& outError);
    bool AllocateSurfaces(std::string& outError);
    void TransferCrossAdapter(ID3D11Texture2D* srcBgra);

    HMODULE m_nvencDll = nullptr;
    NV_ENCODE_API_FUNCTION_LIST m_nvenc{};
    void* m_encoder = nullptr;

    ComPtr<ID3D11Device> m_captureDevice;
    ComPtr<ID3D11DeviceContext> m_captureContext;
    ComPtr<ID3D11Device> m_encDevice;
    ComPtr<ID3D11DeviceContext> m_encContext;

    bool m_crossAdapter = false;
    ComPtr<ID3D11Texture2D> m_capStaging; // CPU_ACCESS_READ on captureDevice
    ComPtr<ID3D11Texture2D> m_encUpload;  // DEFAULT BGRA on encDevice (via UpdateSubresource)

    ColorConverter m_converter;
    ComPtr<ID3D11Texture2D> m_nv12Tex;
    NV_ENC_REGISTERED_PTR m_registeredPtr = nullptr;
    NV_ENC_OUTPUT_PTR m_bitstreamBuf = nullptr;

    NV_ENC_INITIALIZE_PARAMS m_initParams{};
    NV_ENC_CONFIG m_encodeConfig{};

    uint32_t m_captureW = 0, m_captureH = 0;
    uint32_t m_outW = 0, m_outH = 0;
    int32_t m_fps = 60;
    int32_t m_bitrateKbps = 45000;
    int32_t m_codec = 0;
    std::string m_encoderName;
    bool m_firstFrame = true;
};

} // namespace nl
