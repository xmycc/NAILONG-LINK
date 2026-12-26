#include "dxgi_capture.h"
#include <algorithm>
#include <cstring>

namespace nl {

static std::string WideToUtf8(const wchar_t* w) {
    if (!w || !w[0]) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 1) return {};
    std::string s(len - 1, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, s.data(), len, nullptr, nullptr);
    return s;
}

DxgiCapture::~DxgiCapture() {
    Shutdown();
}

std::vector<MonitorDesc> DxgiCapture::EnumerateMonitors() {
    std::vector<MonitorDesc> result;
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return result;

    ComPtr<IDXGIAdapter1> adapter;
    for (UINT ai = 0; factory->EnumAdapters1(ai, &adapter) != DXGI_ERROR_NOT_FOUND; ++ai) {
        DXGI_ADAPTER_DESC1 ad{};
        adapter->GetDesc1(&ad);
        std::string adapterName = WideToUtf8(ad.Description);

        ComPtr<IDXGIOutput> output;
        for (UINT oi = 0; adapter->EnumOutputs(oi, &output) != DXGI_ERROR_NOT_FOUND; ++oi) {
            DXGI_OUTPUT_DESC od{};
            output->GetDesc(&od);
            if (!od.AttachedToDesktop) {
                output.Reset();
                continue;
            }
            MonitorDesc m;
            m.deviceName = WideToUtf8(od.DeviceName);
            m.friendlyName = adapterName;
            m.left = od.DesktopCoordinates.left;
            m.top = od.DesktopCoordinates.top;
            m.width = od.DesktopCoordinates.right - od.DesktopCoordinates.left;
            m.height = od.DesktopCoordinates.bottom - od.DesktopCoordinates.top;
            m.isPrimary = (m.left == 0 && m.top == 0);
            m.adapterVendorId = ad.VendorId;
            m.adapterLuid = ad.AdapterLuid;
            m.adapterIndex = ai;
            m.outputIndex = oi;

            // Query current refresh rate via EnumDisplaySettingsW
            DEVMODEW dm{};
            dm.dmSize = sizeof(dm);
            if (EnumDisplaySettingsW(od.DeviceName, ENUM_CURRENT_SETTINGS, &dm) && dm.dmDisplayFrequency > 0) {
                m.refreshHz = static_cast<int32_t>(dm.dmDisplayFrequency);
            }
            result.push_back(m);
            output.Reset();
        }
        adapter.Reset();
    }
    return result;
}

bool DxgiCapture::Initialize(const std::string& targetDeviceName, std::string& outError) {
    Shutdown();
    auto monitors = EnumerateMonitors();
    if (monitors.empty()) {
        outError = "No active desktop monitors found via DXGI.";
        return false;
    }

    const MonitorDesc* chosen = nullptr;
    if (!targetDeviceName.empty()) {
        for (const auto& m : monitors) {
            if (_stricmp(m.deviceName.c_str(), targetDeviceName.c_str()) == 0) {
                chosen = &m;
                break;
            }
        }
    }
    if (!chosen) {
        for (const auto& m : monitors) {
            if (m.isPrimary) {
                chosen = &m;
                break;
            }
        }
    }
    if (!chosen) chosen = &monitors[0];

    m_deviceName = chosen->deviceName;
    m_width = static_cast<uint32_t>(chosen->width);
    m_height = static_cast<uint32_t>(chosen->height);
    m_vendorId = chosen->adapterVendorId;
    m_adapterLuid = chosen->adapterLuid;
    m_adapterIndex = chosen->adapterIndex;
    m_outputIndex = chosen->outputIndex;

    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
        outError = "CreateDXGIFactory1 failed.";
        return false;
    }
    ComPtr<IDXGIAdapter1> adapter;
    if (FAILED(factory->EnumAdapters1(m_adapterIndex, &adapter))) {
        outError = "EnumAdapters1 failed.";
        return false;
    }

    D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    D3D_FEATURE_LEVEL createdLevel{};
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    HRESULT hr = D3D11CreateDevice(
        adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags,
        levels, 2, D3D11_SDK_VERSION,
        &m_device, &createdLevel, &m_context);
    if (FAILED(hr)) {
        // Fallback without VIDEO_SUPPORT flag if driver rejects it
        hr = D3D11CreateDevice(
            adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels, 2, D3D11_SDK_VERSION,
            &m_device, &createdLevel, &m_context);
    }
    if (FAILED(hr)) {
        outError = "D3D11CreateDevice failed for capture adapter.";
        return false;
    }

    ComPtr<ID3D11Multithread> mt;
    if (SUCCEEDED(m_device.As(&mt))) {
        mt->SetMultithreadProtected(TRUE);
    }

    return InitDuplication(outError);
}

bool DxgiCapture::InitDuplication(std::string& outError) {
    m_dupl.Reset();
    m_workTex.Reset();
    m_cursorStaging.Reset();

    ComPtr<IDXGIDevice> dxgiDevice;
    if (FAILED(m_device.As(&dxgiDevice))) {
        outError = "QueryInterface IDXGIDevice failed.";
        return false;
    }
    ComPtr<IDXGIAdapter> adapter;
    if (FAILED(dxgiDevice->GetAdapter(&adapter))) {
        outError = "GetAdapter failed.";
        return false;
    }
    ComPtr<IDXGIOutput> output;
    if (FAILED(adapter->EnumOutputs(m_outputIndex, &output))) {
        outError = "EnumOutputs failed.";
        return false;
    }
    DXGI_OUTPUT_DESC od{};
    output->GetDesc(&od);
    m_width = static_cast<uint32_t>(od.DesktopCoordinates.right - od.DesktopCoordinates.left);
    m_height = static_cast<uint32_t>(od.DesktopCoordinates.bottom - od.DesktopCoordinates.top);

    ComPtr<IDXGIOutput1> output1;
    if (FAILED(output.As(&output1))) {
        outError = "QueryInterface IDXGIOutput1 failed.";
        return false;
    }
    HRESULT hr = output1->DuplicateOutput(m_device.Get(), &m_dupl);
    if (FAILED(hr)) {
        char buf[128];
        snprintf(buf, sizeof(buf), "DuplicateOutput failed: 0x%08X", static_cast<unsigned>(hr));
        outError = buf;
        return false;
    }

    D3D11_TEXTURE2D_DESC td{};
    td.Width = m_width;
    td.Height = m_height;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    hr = m_device->CreateTexture2D(&td, nullptr, &m_workTex);
    if (FAILED(hr)) {
        outError = "CreateTexture2D workTex failed.";
        return false;
    }

    return true;
}

void DxgiCapture::Shutdown() {
    ReleaseFrame();
    m_cursorStaging.Reset();
    m_workTex.Reset();
    m_dupl.Reset();
    m_context.Reset();
    m_device.Reset();
    m_pointerShape.clear();
    m_hasPointerShape = false;
}

bool DxgiCapture::AcquireFrame(uint32_t timeoutMs, bool drawCursor, bool& outGotFrame, CapturedFrame& outFrame, bool& outNeedReinit) {
    outGotFrame = false;
    outNeedReinit = false;
    outFrame = {};

    if (!m_dupl) {
        outNeedReinit = true;
        return false;
    }

    ReleaseFrame();

    DXGI_OUTDUPL_FRAME_INFO info{};
    ComPtr<IDXGIResource> res;
    HRESULT hr = m_dupl->AcquireNextFrame(timeoutMs, &info, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
        return true;
    }
    if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL) {
        outNeedReinit = true;
        return false;
    }
    if (FAILED(hr)) {
        outNeedReinit = true;
        return false;
    }
    m_frameAcquired = true;

    bool pointerChanged = false;
    if (info.LastMouseUpdateTime.QuadPart != 0) {
        bool vis = info.PointerPosition.Visible != FALSE;
        if (vis != m_pointerVisible ||
            info.PointerPosition.Position.x != m_pointerPos.x ||
            info.PointerPosition.Position.y != m_pointerPos.y) {
            pointerChanged = true;
        }
        m_pointerVisible = vis;
        m_pointerPos = info.PointerPosition.Position;
    }

    if (info.PointerShapeBufferSize > 0) {
        m_pointerShape.resize(info.PointerShapeBufferSize);
        UINT required = 0;
        if (SUCCEEDED(m_dupl->GetFramePointerShape(
                info.PointerShapeBufferSize, m_pointerShape.data(), &required, &m_pointerShapeInfo))) {
            m_hasPointerShape = true;
            pointerChanged = true;
        }
    }

    bool hadDirtyContent = (info.AccumulatedFrames > 0);
    if (!hadDirtyContent && info.TotalMetadataBufferSize > 0) {
        m_metaBuf.resize(info.TotalMetadataBufferSize);
        UINT moveSize = 0, dirtySize = 0;
        m_dupl->GetFrameMoveRects(info.TotalMetadataBufferSize, reinterpret_cast<DXGI_OUTDUPL_MOVE_RECT*>(m_metaBuf.data()), &moveSize);
        m_dupl->GetFrameDirtyRects(info.TotalMetadataBufferSize, reinterpret_cast<RECT*>(m_metaBuf.data()), &dirtySize);
        if (moveSize > 0 || dirtySize > 0) hadDirtyContent = true;
    }

    ComPtr<ID3D11Texture2D> desktopTex;
    hr = res.As(&desktopTex);
    if (FAILED(hr)) {
        ReleaseFrame();
        return false;
    }

    // Copy desktop texture into our working texture so cursor compositing never mutates DXGI owned surface
    m_context->CopyResource(m_workTex.Get(), desktopTex.Get());

    if (drawCursor && m_pointerVisible && m_hasPointerShape) {
        CompositeCursor(m_workTex.Get());
    }

    outGotFrame = true;
    outFrame.texture = m_workTex.Get();
    outFrame.hadDirtyContent = hadDirtyContent;
    outFrame.pointerChanged = pointerChanged;
    outFrame.pointerVisible = m_pointerVisible;
    outFrame.pointerX = m_pointerPos.x;
    outFrame.pointerY = m_pointerPos.y;
    return true;
}

void DxgiCapture::CompositeCursor(ID3D11Texture2D* bgraTex) {
    const int cw = static_cast<int>(m_pointerShapeInfo.Width);
    const int ch = (m_pointerShapeInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME)
        ? static_cast<int>(m_pointerShapeInfo.Height / 2)
        : static_cast<int>(m_pointerShapeInfo.Height);
    if (cw <= 0 || ch <= 0 || cw > 256 || ch > 256) return;

    int left = m_pointerPos.x;
    int top = m_pointerPos.y;
    int right = std::min(left + cw, static_cast<int>(m_width));
    int bottom = std::min(top + ch, static_cast<int>(m_height));
    int startX = std::max(0, left);
    int startY = std::max(0, top);
    int copyW = right - startX;
    int copyH = bottom - startY;
    if (copyW <= 0 || copyH <= 0) return;

    // Recreate small staging patch (max 256x256) if needed
    if (!m_cursorStaging) {
        D3D11_TEXTURE2D_DESC sd{};
        sd.Width = 256;
        sd.Height = 256;
        sd.MipLevels = 1;
        sd.ArraySize = 1;
        sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        sd.SampleDesc.Count = 1;
        sd.Usage = D3D11_USAGE_STAGING;
        sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ | D3D11_CPU_ACCESS_WRITE;
        if (FAILED(m_device->CreateTexture2D(&sd, nullptr, &m_cursorStaging))) return;
    }

    D3D11_BOX srcBox{
        static_cast<UINT>(startX), static_cast<UINT>(startY), 0,
        static_cast<UINT>(right), static_cast<UINT>(bottom), 1
    };
    m_context->CopySubresourceRegion(m_cursorStaging.Get(), 0, 0, 0, 0, bgraTex, 0, &srcBox);

    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(m_context->Map(m_cursorStaging.Get(), 0, D3D11_MAP_READ_WRITE, 0, &mapped))) return;

    uint8_t* dstBase = static_cast<uint8_t*>(mapped.pData);
    const uint8_t* shape = m_pointerShape.data();
    const int pitch = static_cast<int>(m_pointerShapeInfo.Pitch);
    const int shapeOffX = startX - left;
    const int shapeOffY = startY - top;

    for (int y = 0; y < copyH; ++y) {
        uint32_t* dstRow = reinterpret_cast<uint32_t*>(dstBase + y * mapped.RowPitch);
        int sy = y + shapeOffY;
        for (int x = 0; x < copyW; ++x) {
            int sx = x + shapeOffX;
            uint32_t bg = dstRow[x];
            if (m_pointerShapeInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR) {
                const uint8_t* sp = shape + sy * pitch + sx * 4;
                uint32_t sb = sp[0], sg = sp[1], sr = sp[2], sa = sp[3];
                if (sa == 0) continue;
                if (sa == 255) {
                    dstRow[x] = (255u << 24) | (sr << 16) | (sg << 8) | sb;
                } else {
                    uint32_t bb = bg & 0xFF, bgr = (bg >> 8) & 0xFF, br = (bg >> 16) & 0xFF;
                    uint32_t inv = 255u - sa;
                    uint32_t ob = (sb * sa + bb * inv) / 255u;
                    uint32_t og = (sg * sa + bgr * inv) / 255u;
                    uint32_t or_ = (sr * sa + br * inv) / 255u;
                    dstRow[x] = (255u << 24) | (or_ << 16) | (og << 8) | ob;
                }
            } else if (m_pointerShapeInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) {
                uint8_t mask = static_cast<uint8_t>(0x80 >> (sx & 7));
                uint8_t andBit = shape[sy * pitch + (sx >> 3)] & mask;
                uint8_t xorBit = shape[(sy + ch) * pitch + (sx >> 3)] & mask;
                uint32_t val = bg & 0x00FFFFFFu;
                val = (andBit ? val : 0u) ^ (xorBit ? 0x00FFFFFFu : 0u);
                dstRow[x] = 0xFF000000u | val;
            } else if (m_pointerShapeInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR) {
                const uint8_t* sp = shape + sy * pitch + sx * 4;
                uint32_t maskVal = sp[3];
                uint32_t col = (uint32_t(sp[2]) << 16) | (uint32_t(sp[1]) << 8) | sp[0];
                if (maskVal != 0) {
                    dstRow[x] = 0xFF000000u | ((bg ^ col) & 0x00FFFFFFu);
                } else {
                    dstRow[x] = 0xFF000000u | col;
                }
            }
        }
    }

    m_context->Unmap(m_cursorStaging.Get(), 0);
    D3D11_BOX patchBox{ 0, 0, 0, static_cast<UINT>(copyW), static_cast<UINT>(copyH), 1 };
    m_context->CopySubresourceRegion(bgraTex, 0, static_cast<UINT>(startX), static_cast<UINT>(startY), 0, m_cursorStaging.Get(), 0, &patchBox);
}

void DxgiCapture::ReleaseFrame() {
    if (m_frameAcquired && m_dupl) {
        m_dupl->ReleaseFrame();
        m_frameAcquired = false;
    }
}

} // namespace nl
