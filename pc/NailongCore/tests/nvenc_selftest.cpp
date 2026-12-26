#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdio>
#include <vector>
#include <atomic>
#include <cstring>
#include <string>

#include "color_converter.h"
#include "nvenc_encoder.h"
#include "static_crisp_encoder.h"

using Microsoft::WRL::ComPtr;

static bool HasHevcVpsSpsPps(const uint8_t* data, size_t size) {
    bool vps = false, sps = false, pps = false;
    for (size_t i = 0; i + 4 < size; ++i) {
        size_t startLen = 0;
        if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) startLen = 3;
        else if (i + 5 < size && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) startLen = 4;
        if (startLen > 0) {
            uint8_t nalType = (data[i + startLen] >> 1) & 0x3F;
            if (nalType == 32) vps = true;
            if (nalType == 33) sps = true;
            if (nalType == 34) pps = true;
            i += startLen;
        }
    }
    return vps && sps && pps;
}

int main() {
    constexpr uint32_t W = 2560;
    constexpr uint32_t H = 1600;
    constexpr int NUM_FRAMES = 15;

    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
        printf("FAIL: CreateDXGIFactory1 failed.\n");
        return 1;
    }

    ComPtr<IDXGIAdapter1> nvAdapter;
    DXGI_ADAPTER_DESC1 desc{};
    for (UINT i = 0;; ++i) {
        ComPtr<IDXGIAdapter1> tmp;
        if (factory->EnumAdapters1(i, &tmp) == DXGI_ERROR_NOT_FOUND) break;
        DXGI_ADAPTER_DESC1 d{};
        tmp->GetDesc1(&d);
        if (d.VendorId == 0x10DE && !(d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)) {
            nvAdapter = tmp;
            desc = d;
            break;
        }
    }
    if (!nvAdapter) {
        printf("FAIL: No NVIDIA adapter found.\n");
        return 1;
    }
    printf("Using GPU: %ls (vendor=0x%04X)\n", desc.Description, desc.VendorId);

    D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    D3D_FEATURE_LEVEL fl{};
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    HRESULT hr = D3D11CreateDevice(
        nvAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
        levels, 2, D3D11_SDK_VERSION, &device, &fl, &ctx);
    if (FAILED(hr)) {
        printf("FAIL: D3D11CreateDevice failed: 0x%08X\n", static_cast<unsigned>(hr));
        return 1;
    }

    // Build sharp high-contrast synthetic 2560x1600 BGRA test pattern (simulates crisp code/text grid)
    std::vector<uint8_t> pixels(static_cast<size_t>(W) * H * 4);
    for (uint32_t y = 0; y < H; ++y) {
        uint8_t* row = pixels.data() + static_cast<size_t>(y) * W * 4;
        for (uint32_t x = 0; x < W; ++x) {
            bool checker = ((x / 16) + (y / 16)) % 2 == 0;
            bool fineLine = (x % 32 == 0) || (y % 24 == 0);
            uint8_t b = fineLine ? 24 : (checker ? 35 : 220);
            uint8_t g = fineLine ? 197 : (checker ? 38 : 224);
            uint8_t r = fineLine ? 245 : (checker ? 46 : 230);
            row[x * 4 + 0] = b;
            row[x * 4 + 1] = g;
            row[x * 4 + 2] = r;
            row[x * 4 + 3] = 255;
        }
    }

    D3D11_TEXTURE2D_DESC td{};
    td.Width = W;
    td.Height = H;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    D3D11_SUBRESOURCE_DATA init{};
    init.pSysMem = pixels.data();
    init.SysMemPitch = W * 4;
    ComPtr<ID3D11Texture2D> bgraTex;
    if (FAILED(device->CreateTexture2D(&td, &init, &bgraTex))) {
        printf("FAIL: CreateTexture2D failed.\n");
        return 1;
    }

    // 1. Test NVENC HEVC 2560x1600@60 45Mbps -> Reconfigure 18Mbps + Force IDR on frame 8
    nl::NvencEncoder enc;
    std::string err;
    if (!enc.Initialize(device.Get(), ctx.Get(), W, H, W, H, 60, 45000, 0, err)) {
        printf("FAIL: NvencEncoder::Initialize failed: %s\n", err.c_str());
        return 1;
    }
    printf("Initialized: %s (crossAdapter=%d)\n", enc.GetEncoderName().c_str(), enc.IsCrossAdapterBridge() ? 1 : 0);

    double sumEncMs = 0.0;
    int idrHeadersOk = 0;
    int totalIdrs = 0;
    for (int f = 0; f < NUM_FRAMES; ++f) {
        bool forceIdr = (f == 8);
        if (f == 8) {
            if (!enc.ReconfigureBitrate(18000)) {
                printf("FAIL: ReconfigureBitrate(18000) failed.\n");
                return 1;
            }
            printf("  Reconfigured bitrate -> %d kbps\n", enc.GetBitrateKbps());
        }
        nl::EncodedPacket pkt{};
        double encMs = 0.0;
        if (!enc.Encode(bgraTex.Get(), forceIdr, pkt, encMs)) {
            printf("FAIL: Encode failed at frame %d.\n", f);
            return 1;
        }
        sumEncMs += encMs;
        if (pkt.isKeyframe) {
            totalIdrs++;
            bool hdrOk = HasHevcVpsSpsPps(pkt.data.data(), pkt.data.size());
            if (hdrOk) idrHeadersOk++;
            printf("  Frame %2d [IDR]: %zu bytes, %.2f ms, VPS+SPS+PPS=%s\n",
                   f, pkt.data.size(), encMs, hdrOk ? "OK" : "MISSING");
        } else if (f == 1 || f == 14) {
            printf("  Frame %2d [P]  : %zu bytes, %.2f ms\n", f, pkt.data.size(), encMs);
        }
    }
    enc.Shutdown();

    double avgEncMs = sumEncMs / NUM_FRAMES;
    printf("NVENC summary: %d/%d frames OK, avgEncode=%.2f ms, IDR headers=%d/%d\n",
           NUM_FRAMES, NUM_FRAMES, avgEncMs, idrHeadersOk, totalIdrs);
    if (totalIdrs < 2 || idrHeadersOk != totalIdrs) {
        printf("FAIL: Expected >=2 IDR frames all containing VPS+SPS+PPS.\n");
        return 1;
    }

    // 2. Test WIC lossless 4:4:4 PNG StaticCrispEncoder
    std::atomic<bool> pngDone{ false };
    std::atomic<uint32_t> pngSize{ 0 };
    nl::StaticCrispEncoder crisp;
    crisp.Start([&](const uint8_t* data, uint32_t size, uint32_t seq, uint16_t w, uint16_t h) {
        if (size > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            w == W && h == H && seq == 99) {
            pngSize.store(size);
            pngDone.store(true);
        }
    });
    crisp.Submit(99, W, H, W * 4, pixels.data());
    for (int i = 0; i < 100 && !pngDone.load(); ++i) Sleep(25);
    crisp.Stop();

    if (!pngDone.load()) {
        printf("FAIL: StaticCrispEncoder did not emit valid PNG.\n");
        return 1;
    }
    printf("WIC PNG summary: 2560x1600 lossless RGB PNG OK (%u bytes)\n", pngSize.load());
    printf("PASS: Headless RTX 5060 NVENC + WIC PNG self-test succeeded.\n");
    return 0;
}
