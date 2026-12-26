#pragma once
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <string>
#include <vector>
#include <cstdint>

using Microsoft::WRL::ComPtr;

namespace nl {

struct MonitorDesc {
    std::string deviceName;
    std::string friendlyName;
    int32_t left = 0;
    int32_t top = 0;
    int32_t width = 0;
    int32_t height = 0;
    int32_t refreshHz = 60;
    bool isPrimary = false;
    uint32_t adapterVendorId = 0;
    LUID adapterLuid{};
    uint32_t adapterIndex = 0;
    uint32_t outputIndex = 0;
};

struct CapturedFrame {
    ID3D11Texture2D* texture = nullptr; // BGRA8 on captureDevice
    bool hadDirtyContent = false;
    bool pointerChanged = false;
    bool pointerVisible = false;
    int32_t pointerX = 0;
    int32_t pointerY = 0;
};

class DxgiCapture {
public:
    DxgiCapture() = default;
    ~DxgiCapture();

    static std::vector<MonitorDesc> EnumerateMonitors();

    bool Initialize(const std::string& targetDeviceName, std::string& outError);
    void Shutdown();

    // Acquires frame with timeoutMs. Returns false on fatal error (reinit recommended).
    // If outGotFrame == false, timeout occurred (no new desktop update).
    bool AcquireFrame(uint32_t timeoutMs, bool drawCursor, bool& outGotFrame, CapturedFrame& outFrame, bool& outNeedReinit);
    void ReleaseFrame();

    ID3D11Device* GetDevice() const { return m_device.Get(); }
    ID3D11DeviceContext* GetContext() const { return m_context.Get(); }
    uint32_t GetWidth() const { return m_width; }
    uint32_t GetHeight() const { return m_height; }
    uint32_t GetAdapterVendorId() const { return m_vendorId; }
    LUID GetAdapterLuid() const { return m_adapterLuid; }
    const std::string& GetDeviceName() const { return m_deviceName; }

private:
    bool InitDuplication(std::string& outError);
    void CompositeCursor(ID3D11Texture2D* bgraTex);

    ComPtr<ID3D11Device> m_device;
    ComPtr<ID3D11DeviceContext> m_context;
    ComPtr<IDXGIOutputDuplication> m_dupl;
    ComPtr<ID3D11Texture2D> m_workTex;        // GPU BGRA copy with cursor composited
    ComPtr<ID3D11Texture2D> m_cursorStaging;  // Small staging texture for cursor blending
    bool m_frameAcquired = false;

    std::string m_deviceName;
    uint32_t m_width = 0;
    uint32_t m_height = 0;
    uint32_t m_vendorId = 0;
    LUID m_adapterLuid{};
    uint32_t m_adapterIndex = 0;
    uint32_t m_outputIndex = 0;

    // Cursor state
    std::vector<uint8_t> m_pointerShape;
    DXGI_OUTDUPL_POINTER_SHAPE_INFO m_pointerShapeInfo{};
    POINT m_pointerPos{};
    bool m_pointerVisible = false;
    bool m_hasPointerShape = false;
    std::vector<uint8_t> m_metaBuf;
};

} // namespace nl
