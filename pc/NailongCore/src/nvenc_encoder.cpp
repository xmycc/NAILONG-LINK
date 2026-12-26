#include "nvenc_encoder.h"
#include <dxgi1_2.h>
#include <cstring>
#include <algorithm>
#include <cstdio>

namespace nl {

static std::string WStrToUtf8(const wchar_t* w) {
    if (!w || !w[0]) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 1) return {};
    std::string s(len - 1, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, s.data(), len, nullptr, nullptr);
    return s;
}

static bool IsSameLuid(const LUID& a, const LUID& b) {
    return a.LowPart == b.LowPart && a.HighPart == b.HighPart;
}

NvencEncoder::~NvencEncoder() {
    Shutdown();
}

bool NvencEncoder::LoadNvencFunctions(std::string& outError) {
    m_nvencDll = LoadLibraryW(L"nvEncodeAPI64.dll");
    if (!m_nvencDll) {
        outError = "nvEncodeAPI64.dll not found.";
        return false;
    }

    using PFN_GetMaxVer = NVENCSTATUS(NVENCAPI*)(uint32_t*);
    auto getMaxVer = reinterpret_cast<PFN_GetMaxVer>(GetProcAddress(m_nvencDll, "NvEncodeAPIGetMaxSupportedVersion"));
    if (!getMaxVer) {
        outError = "NvEncodeAPIGetMaxSupportedVersion missing.";
        return false;
    }
    uint32_t maxVer = 0;
    if (getMaxVer(&maxVer) != NV_ENC_SUCCESS) {
        outError = "NvEncodeAPIGetMaxSupportedVersion failed.";
        return false;
    }
    uint32_t curVer = (NVENCAPI_MAJOR_VERSION << 4) | NVENCAPI_MINOR_VERSION;
    if (maxVer < curVer) {
        char buf[128];
        snprintf(buf, sizeof(buf), "NVENC driver API version (0x%X) < header (0x%X).", maxVer, curVer);
        outError = buf;
        return false;
    }

    using PFN_CreateInst = NVENCSTATUS(NVENCAPI*)(NV_ENCODE_API_FUNCTION_LIST*);
    auto createInst = reinterpret_cast<PFN_CreateInst>(GetProcAddress(m_nvencDll, "NvEncodeAPICreateInstance"));
    if (!createInst) {
        outError = "NvEncodeAPICreateInstance missing.";
        return false;
    }

    ZeroMemory(&m_nvenc, sizeof(m_nvenc));
    m_nvenc.version = NV_ENCODE_API_FUNCTION_LIST_VER;
    if (createInst(&m_nvenc) != NV_ENC_SUCCESS) {
        outError = "NvEncodeAPICreateInstance failed.";
        return false;
    }
    return true;
}

bool NvencEncoder::InitNvidiaDevice(
    ID3D11Device* captureDevice,
    ID3D11DeviceContext* captureContext,
    uint32_t inW, uint32_t inH,
    std::string& outError)
{
    m_captureDevice = captureDevice;
    m_captureContext = captureContext;

    ComPtr<IDXGIDevice> capDxgi;
    ComPtr<IDXGIAdapter> capAdapter;
    DXGI_ADAPTER_DESC capDesc{};
    if (SUCCEEDED(captureDevice->QueryInterface(IID_PPV_ARGS(&capDxgi))) &&
        SUCCEEDED(capDxgi->GetAdapter(&capAdapter))) {
        capAdapter->GetDesc(&capDesc);
    }

    if (capDesc.VendorId == 0x10DE) {
        // Capture is already on NVIDIA GPU — zero copy!
        m_encDevice = captureDevice;
        m_encContext = captureContext;
        m_crossAdapter = false;
        m_encoderName = (m_codec == 0 ? "NVENC HEVC (" : "NVENC H.264 (") + WStrToUtf8(capDesc.Description) + ")";
        return true;
    }

    // Optimus laptop case: virtual/desktop display is on Intel iGPU, create NVENC device on NVIDIA GPU
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
        outError = "CreateDXGIFactory1 failed while searching for NVIDIA adapter.";
        return false;
    }
    ComPtr<IDXGIAdapter1> nvAdapter;
    DXGI_ADAPTER_DESC1 nvDesc{};
    bool found = false;
    ComPtr<IDXGIAdapter1> tmp;
    for (UINT i = 0; factory->EnumAdapters1(i, &tmp) != DXGI_ERROR_NOT_FOUND; ++i) {
        DXGI_ADAPTER_DESC1 d{};
        tmp->GetDesc1(&d);
        if (d.VendorId == 0x10DE && !(d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)) {
            nvAdapter = tmp;
            nvDesc = d;
            found = true;
            break;
        }
        tmp.Reset();
    }
    if (!found) {
        outError = "No NVIDIA hardware adapter found.";
        return false;
    }

    D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    D3D_FEATURE_LEVEL fl{};
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    HRESULT hr = D3D11CreateDevice(nvAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags, levels, 2, D3D11_SDK_VERSION, &m_encDevice, &fl, &m_encContext);
    if (FAILED(hr)) {
        hr = D3D11CreateDevice(nvAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 2, D3D11_SDK_VERSION, &m_encDevice, &fl, &m_encContext);
    }
    if (FAILED(hr)) {
        outError = "Failed to create D3D11 device on NVIDIA adapter.";
        return false;
    }

    ComPtr<ID3D11Multithread> mt;
    if (SUCCEEDED(m_encDevice.As(&mt))) mt->SetMultithreadProtected(TRUE);

    m_crossAdapter = !IsSameLuid(capDesc.AdapterLuid, nvDesc.AdapterLuid);

    // Create staging texture on capture adapter & upload texture on NVIDIA adapter
    D3D11_TEXTURE2D_DESC sd{};
    sd.Width = inW;
    sd.Height = inH;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (FAILED(captureDevice->CreateTexture2D(&sd, nullptr, &m_capStaging))) {
        outError = "Failed to create cross-adapter staging texture.";
        return false;
    }

    D3D11_TEXTURE2D_DESC ud{};
    ud.Width = inW;
    ud.Height = inH;
    ud.MipLevels = 1;
    ud.ArraySize = 1;
    ud.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    ud.SampleDesc.Count = 1;
    ud.Usage = D3D11_USAGE_DEFAULT;
    ud.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    if (FAILED(m_encDevice->CreateTexture2D(&ud, nullptr, &m_encUpload))) {
        outError = "Failed to create cross-adapter upload texture on NVIDIA GPU.";
        return false;
    }

    m_encoderName = (m_codec == 0 ? "NVENC HEVC Bridge (" : "NVENC H.264 Bridge (") + WStrToUtf8(nvDesc.Description) + ")";
    return true;
}

bool NvencEncoder::InitSession(std::string& outError) {
    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS openParams{};
    openParams.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    openParams.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    openParams.device = m_encDevice.Get();
    openParams.apiVersion = NVENCAPI_VERSION;

    NVENCSTATUS st = m_nvenc.nvEncOpenEncodeSessionEx(&openParams, &m_encoder);
    if (st != NV_ENC_SUCCESS) {
        char buf[128];
        snprintf(buf, sizeof(buf), "nvEncOpenEncodeSessionEx failed: %d", static_cast<int>(st));
        outError = buf;
        return false;
    }

    GUID codecGuid = (m_codec == 0) ? NV_ENC_CODEC_HEVC_GUID : NV_ENC_CODEC_H264_GUID;
    GUID presetGuid = NV_ENC_PRESET_P1_GUID; // Fastest / lowest latency
    NV_ENC_TUNING_INFO tuning = NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;

    NV_ENC_PRESET_CONFIG presetCfg{};
    presetCfg.version = NV_ENC_PRESET_CONFIG_VER;
    presetCfg.presetCfg.version = NV_ENC_CONFIG_VER;
    st = m_nvenc.nvEncGetEncodePresetConfigEx(m_encoder, codecGuid, presetGuid, tuning, &presetCfg);
    if (st != NV_ENC_SUCCESS) {
        // Retry with P2 + LOW_LATENCY if P1/ULL unavailable
        presetGuid = NV_ENC_PRESET_P2_GUID;
        tuning = NV_ENC_TUNING_INFO_LOW_LATENCY;
        st = m_nvenc.nvEncGetEncodePresetConfigEx(m_encoder, codecGuid, presetGuid, tuning, &presetCfg);
        if (st != NV_ENC_SUCCESS) {
            char buf[128];
            snprintf(buf, sizeof(buf), "nvEncGetEncodePresetConfigEx failed: %d", static_cast<int>(st));
            outError = buf;
            return false;
        }
    }

    m_encodeConfig = presetCfg.presetCfg;
    m_encodeConfig.version = NV_ENC_CONFIG_VER;
    m_encodeConfig.gopLength = NVENC_INFINITE_GOPLENGTH;
    m_encodeConfig.frameIntervalP = 1; // Zero B-frames!

    auto& rc = m_encodeConfig.rcParams;
    rc.rateControlMode = NV_ENC_PARAMS_RC_CBR;
    rc.averageBitRate = static_cast<uint32_t>(std::max(1000, m_bitrateKbps)) * 1000u;
    rc.maxBitRate = rc.averageBitRate;
    rc.vbvBufferSize = rc.averageBitRate / static_cast<uint32_t>(std::max(1, m_fps)); // Single-frame VBV for minimum latency
    rc.vbvInitialDelay = rc.vbvBufferSize;
    rc.zeroReorderDelay = 1;
    rc.lowDelayKeyFrameScale = 1;

    if (m_codec == 0) {
        auto& hevc = m_encodeConfig.encodeCodecConfig.hevcConfig;
        m_encodeConfig.profileGUID = NV_ENC_HEVC_PROFILE_MAIN_GUID;
        hevc.idrPeriod = NVENC_INFINITE_GOPLENGTH;
        hevc.repeatSPSPPS = 1;
        hevc.chromaFormatIDC = 1; // 4:2:0 — Snapdragon 870 HW decoder requires 4:2:0!
        hevc.outputAUD = 0;
        hevc.hevcVUIParameters.videoSignalTypePresentFlag = 1;
        hevc.hevcVUIParameters.videoFullRangeFlag = 1; // Full range 0-255 matches ColorConverter
        hevc.hevcVUIParameters.colourDescriptionPresentFlag = 1;
        hevc.hevcVUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
        hevc.hevcVUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
        hevc.hevcVUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
    } else {
        auto& h264 = m_encodeConfig.encodeCodecConfig.h264Config;
        m_encodeConfig.profileGUID = NV_ENC_H264_PROFILE_HIGH_GUID;
        h264.idrPeriod = NVENC_INFINITE_GOPLENGTH;
        h264.repeatSPSPPS = 1;
        h264.chromaFormatIDC = 1;
        h264.outputAUD = 0;
        h264.h264VUIParameters.videoSignalTypePresentFlag = 1;
        h264.h264VUIParameters.videoFullRangeFlag = 1;
        h264.h264VUIParameters.colourDescriptionPresentFlag = 1;
        h264.h264VUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
        h264.h264VUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
        h264.h264VUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
    }

    ZeroMemory(&m_initParams, sizeof(m_initParams));
    m_initParams.version = NV_ENC_INITIALIZE_PARAMS_VER;
    m_initParams.encodeGUID = codecGuid;
    m_initParams.presetGUID = presetGuid;
    m_initParams.tuningInfo = tuning;
    m_initParams.encodeWidth = m_outW;
    m_initParams.encodeHeight = m_outH;
    m_initParams.darWidth = m_outW;
    m_initParams.darHeight = m_outH;
    m_initParams.frameRateNum = static_cast<uint32_t>(std::max(1, m_fps));
    m_initParams.frameRateDen = 1;
    m_initParams.enablePTD = 1;
    m_initParams.encodeConfig = &m_encodeConfig;
    m_initParams.maxEncodeWidth = m_outW;
    m_initParams.maxEncodeHeight = m_outH;
    m_initParams.reportSliceOffsets = 0;
    m_initParams.enableSubFrameWrite = 0;

    st = m_nvenc.nvEncInitializeEncoder(m_encoder, &m_initParams);
    if (st != NV_ENC_SUCCESS) {
        char buf[128];
        snprintf(buf, sizeof(buf), "nvEncInitializeEncoder failed: %d", static_cast<int>(st));
        outError = buf;
        return false;
    }
    return true;
}

bool NvencEncoder::AllocateSurfaces(std::string& outError) {
    D3D11_TEXTURE2D_DESC nd{};
    nd.Width = m_outW;
    nd.Height = m_outH;
    nd.MipLevels = 1;
    nd.ArraySize = 1;
    nd.Format = DXGI_FORMAT_NV12;
    nd.SampleDesc.Count = 1;
    nd.Usage = D3D11_USAGE_DEFAULT;
    nd.BindFlags = D3D11_BIND_RENDER_TARGET;
    if (FAILED(m_encDevice->CreateTexture2D(&nd, nullptr, &m_nv12Tex))) {
        outError = "CreateTexture2D NV12 failed.";
        return false;
    }

    NV_ENC_REGISTER_RESOURCE reg{};
    reg.version = NV_ENC_REGISTER_RESOURCE_VER;
    reg.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
    reg.resourceToRegister = m_nv12Tex.Get();
    reg.width = m_outW;
    reg.height = m_outH;
    reg.pitch = 0;
    reg.bufferFormat = NV_ENC_BUFFER_FORMAT_NV12;
    reg.bufferUsage = NV_ENC_INPUT_IMAGE;
    NVENCSTATUS st = m_nvenc.nvEncRegisterResource(m_encoder, &reg);
    if (st != NV_ENC_SUCCESS) {
        char buf[128];
        snprintf(buf, sizeof(buf), "nvEncRegisterResource failed: %d", static_cast<int>(st));
        outError = buf;
        return false;
    }
    m_registeredPtr = reg.registeredResource;

    NV_ENC_CREATE_BITSTREAM_BUFFER bs{};
    bs.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
    st = m_nvenc.nvEncCreateBitstreamBuffer(m_encoder, &bs);
    if (st != NV_ENC_SUCCESS) {
        outError = "nvEncCreateBitstreamBuffer failed.";
        return false;
    }
    m_bitstreamBuf = bs.bitstreamBuffer;

    if (!m_converter.Initialize(m_encDevice.Get(), m_encContext.Get(), m_captureW, m_captureH, m_outW, m_outH)) {
        outError = "ColorConverter (D3D11 VideoProcessor BGRA->NV12) init failed.";
        return false;
    }
    return true;
}

bool NvencEncoder::Initialize(
    ID3D11Device* captureDevice,
    ID3D11DeviceContext* captureContext,
    uint32_t captureW, uint32_t captureH,
    uint32_t outW, uint32_t outH,
    int32_t fps,
    int32_t bitrateKbps,
    int32_t codec,
    std::string& outError)
{
    Shutdown();
    m_captureW = captureW;
    m_captureH = captureH;
    m_outW = (outW > 0 ? outW : captureW) & ~1u;
    m_outH = (outH > 0 ? outH : captureH) & ~1u;
    m_fps = std::max(1, fps);
    m_bitrateKbps = std::max(1000, bitrateKbps);
    m_codec = codec;
    m_firstFrame = true;

    if (!LoadNvencFunctions(outError)) { Shutdown(); return false; }
    if (!InitNvidiaDevice(captureDevice, captureContext, captureW, captureH, outError)) { Shutdown(); return false; }
    if (!InitSession(outError)) { Shutdown(); return false; }
    if (!AllocateSurfaces(outError)) { Shutdown(); return false; }
    return true;
}

void NvencEncoder::Shutdown() {
    m_converter.Shutdown();
    if (m_encoder) {
        if (m_bitstreamBuf) {
            m_nvenc.nvEncDestroyBitstreamBuffer(m_encoder, m_bitstreamBuf);
            m_bitstreamBuf = nullptr;
        }
        if (m_registeredPtr) {
            m_nvenc.nvEncUnregisterResource(m_encoder, m_registeredPtr);
            m_registeredPtr = nullptr;
        }
        m_nvenc.nvEncDestroyEncoder(m_encoder);
        m_encoder = nullptr;
    }
    m_nv12Tex.Reset();
    m_encUpload.Reset();
    m_capStaging.Reset();
    m_encContext.Reset();
    m_encDevice.Reset();
    m_captureContext.Reset();
    m_captureDevice.Reset();
    if (m_nvencDll) {
        FreeLibrary(m_nvencDll);
        m_nvencDll = nullptr;
    }
    ZeroMemory(&m_nvenc, sizeof(m_nvenc));
}

void NvencEncoder::TransferCrossAdapter(ID3D11Texture2D* srcBgra) {
    m_captureContext->CopyResource(m_capStaging.Get(), srcBgra);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (SUCCEEDED(m_captureContext->Map(m_capStaging.Get(), 0, D3D11_MAP_READ, 0, &mapped))) {
        m_encContext->UpdateSubresource(m_encUpload.Get(), 0, nullptr, mapped.pData, mapped.RowPitch, 0);
        m_captureContext->Unmap(m_capStaging.Get(), 0);
    }
}

bool NvencEncoder::Encode(ID3D11Texture2D* srcBgraOnCaptureDevice, bool forceIdr, EncodedPacket& outPacket, double& outEncodeMs) {
    outPacket = {};
    outEncodeMs = 0.0;
    if (!m_encoder || !m_registeredPtr || !m_bitstreamBuf) return false;

    LARGE_INTEGER freq{}, t0{}, t1{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);

    ID3D11Texture2D* bgraOnEnc = srcBgraOnCaptureDevice;
    if (m_crossAdapter) {
        TransferCrossAdapter(srcBgraOnCaptureDevice);
        bgraOnEnc = m_encUpload.Get();
    }

    if (!m_converter.Convert(bgraOnEnc, m_nv12Tex.Get())) {
        fprintf(stderr, "[NVENC] ColorConverter::Convert failed\n");
        return false;
    }
    m_encContext->Flush();

    NV_ENC_MAP_INPUT_RESOURCE map{};
    map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
    map.registeredResource = m_registeredPtr;
    NVENCSTATUS mapSt = m_nvenc.nvEncMapInputResource(m_encoder, &map);
    if (mapSt != NV_ENC_SUCCESS) {
        fprintf(stderr, "[NVENC] nvEncMapInputResource failed: %d\n", static_cast<int>(mapSt));
        return false;
    }

    bool doIdr = forceIdr || m_firstFrame;
    NV_ENC_PIC_PARAMS pic{};
    pic.version = NV_ENC_PIC_PARAMS_VER;
    pic.inputWidth = m_outW;
    pic.inputHeight = m_outH;
    pic.inputPitch = m_outW;
    pic.inputBuffer = map.mappedResource;
    pic.outputBitstream = m_bitstreamBuf;
    pic.bufferFmt = map.mappedBufferFmt;
    pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
    if (doIdr) {
        pic.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
    }

    NVENCSTATUS st = m_nvenc.nvEncEncodePicture(m_encoder, &pic);
    m_nvenc.nvEncUnmapInputResource(m_encoder, map.mappedResource);
    if (st != NV_ENC_SUCCESS && st != NV_ENC_ERR_NEED_MORE_INPUT) {
        fprintf(stderr, "[NVENC] nvEncEncodePicture failed: %d\n", static_cast<int>(st));
        return false;
    }

    if (st == NV_ENC_SUCCESS) {
        NV_ENC_LOCK_BITSTREAM lock{};
        lock.version = NV_ENC_LOCK_BITSTREAM_VER;
        lock.outputBitstream = m_bitstreamBuf;
        NVENCSTATUS lockSt = m_nvenc.nvEncLockBitstream(m_encoder, &lock);
        if (lockSt != NV_ENC_SUCCESS) {
            fprintf(stderr, "[NVENC] nvEncLockBitstream failed: %d\n", static_cast<int>(lockSt));
            return false;
        }
        const uint8_t* ptr = static_cast<const uint8_t*>(lock.bitstreamBufferPtr);
        outPacket.data.assign(ptr, ptr + lock.bitstreamSizeInBytes);
        outPacket.isKeyframe = (lock.pictureType == NV_ENC_PIC_TYPE_IDR || lock.pictureType == NV_ENC_PIC_TYPE_I || doIdr);
        outPacket.codec = m_codec;
        m_nvenc.nvEncUnlockBitstream(m_encoder, m_bitstreamBuf);
        m_firstFrame = false;
    }

    QueryPerformanceCounter(&t1);
    outEncodeMs = (static_cast<double>(t1.QuadPart - t0.QuadPart) * 1000.0) / static_cast<double>(freq.QuadPart);
    return !outPacket.data.empty();
}

bool NvencEncoder::ReconfigureBitrate(int32_t bitrateKbps) {
    if (!m_encoder) return false;
    int32_t clamped = std::max(1000, std::min(150000, bitrateKbps));
    if (clamped == m_bitrateKbps) return true;

    m_bitrateKbps = clamped;
    auto& rc = m_encodeConfig.rcParams;
    rc.averageBitRate = static_cast<uint32_t>(clamped) * 1000u;
    rc.maxBitRate = rc.averageBitRate;
    rc.vbvBufferSize = rc.averageBitRate / static_cast<uint32_t>(std::max(1, m_fps));
    rc.vbvInitialDelay = rc.vbvBufferSize;

    NV_ENC_RECONFIGURE_PARAMS rec{};
    rec.version = NV_ENC_RECONFIGURE_PARAMS_VER;
    rec.reInitEncodeParams = m_initParams;
    rec.reInitEncodeParams.encodeConfig = &m_encodeConfig;
    rec.resetEncoder = 0;
    rec.forceIDR = 0;
    return m_nvenc.nvEncReconfigureEncoder(m_encoder, &rec) == NV_ENC_SUCCESS;
}

} // namespace nl
