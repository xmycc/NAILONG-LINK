#include "mft_encoder.h"
#include <mferror.h>
#include <algorithm>

namespace nl {

MftEncoder::~MftEncoder() {
    Shutdown();
}

bool MftEncoder::Initialize(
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
    if (FAILED(MFStartup(MF_VERSION))) {
        outError = "MFStartup failed.";
        return false;
    }
    m_mfStarted = true;

    m_device = captureDevice;
    m_context = captureContext;
    m_outW = (outW > 0 ? outW : captureW) & ~1u;
    m_outH = (outH > 0 ? outH : captureH) & ~1u;
    m_fps = std::max(1, fps);
    m_bitrateKbps = std::max(1000, bitrateKbps);
    m_codec = codec;

    MFT_REGISTER_TYPE_INFO outInfo{};
    outInfo.guidMajorType = MFMediaType_Video;
    outInfo.guidSubtype = (codec == 0) ? MFVideoFormat_HEVC : MFVideoFormat_H264;

    IMFActivate** activates = nullptr;
    UINT32 count = 0;
    HRESULT hr = MFTEnumEx(
        MFT_CATEGORY_VIDEO_ENCODER,
        MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER,
        nullptr, &outInfo, &activates, &count);

    if (FAILED(hr) || count == 0) {
        if (activates) CoTaskMemFree(activates);
        outError = "No Media Foundation video encoder found.";
        return false;
    }

    for (UINT32 i = 0; i < count; ++i) {
        if (!m_mft) {
            if (SUCCEEDED(activates[i]->ActivateObject(IID_PPV_ARGS(&m_mft)))) {
                m_name = (codec == 0) ? "MFT HEVC" : "MFT H.264";
            }
        }
        activates[i]->Release();
    }
    CoTaskMemFree(activates);

    if (!m_mft) {
        outError = "Failed to activate MFT encoder.";
        return false;
    }

    // Output media type
    ComPtr<IMFMediaType> outType;
    MFCreateMediaType(&outType);
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, outInfo.guidSubtype);
    outType->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(m_bitrateKbps * 1000));
    MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, m_outW, m_outH);
    MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(m_fps), 1);
    MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (FAILED(m_mft->SetOutputType(0, outType.Get(), 0))) {
        outError = "MFT SetOutputType failed.";
        Shutdown();
        return false;
    }

    // Input media type (NV12)
    ComPtr<IMFMediaType> inType;
    MFCreateMediaType(&inType);
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, m_outW, m_outH);
    MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(m_fps), 1);
    MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (FAILED(m_mft->SetInputType(0, inType.Get(), 0))) {
        outError = "MFT SetInputType NV12 failed.";
        Shutdown();
        return false;
    }

    if (SUCCEEDED(m_mft.As(&m_codecApi))) {
        VARIANT v{};
        v.vt = VT_BOOL;
        v.boolVal = VARIANT_TRUE;
        m_codecApi->SetValue(&CODECAPI_AVLowLatencyMode, &v);

        VARIANT b{};
        b.vt = VT_UI4;
        b.ulVal = static_cast<ULONG>(m_bitrateKbps * 1000);
        m_codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &b);

        VARIANT bframes{};
        bframes.vt = VT_UI4;
        bframes.ulVal = 0;
        m_codecApi->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &bframes);
    }

    m_mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    m_mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

    D3D11_TEXTURE2D_DESC td{};
    td.Width = m_outW;
    td.Height = m_outH;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_NV12;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET;
    m_device->CreateTexture2D(&td, nullptr, &m_nv12Tex);

    td.Usage = D3D11_USAGE_STAGING;
    td.BindFlags = 0;
    td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    m_device->CreateTexture2D(&td, nullptr, &m_nv12Staging);

    if (!m_converter.Initialize(m_device.Get(), m_context.Get(), captureW, captureH, m_outW, m_outH)) {
        outError = "MFT ColorConverter init failed.";
        Shutdown();
        return false;
    }

    return true;
}

void MftEncoder::Shutdown() {
    m_converter.Shutdown();
    m_codecApi.Reset();
    if (m_mft) {
        m_mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        m_mft.Reset();
    }
    m_nv12Staging.Reset();
    m_nv12Tex.Reset();
    m_context.Reset();
    m_device.Reset();
    if (m_mfStarted) {
        MFShutdown();
        m_mfStarted = false;
    }
}

bool MftEncoder::Encode(ID3D11Texture2D* srcBgra, bool forceIdr, EncodedPacket& outPacket, double& outEncodeMs) {
    outPacket = {};
    outEncodeMs = 0.0;
    if (!m_mft) return false;

    LARGE_INTEGER freq{}, t0{}, t1{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);

    if (forceIdr && m_codecApi) {
        VARIANT v{};
        v.vt = VT_UI4;
        v.ulVal = 1;
        m_codecApi->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
    }

    if (!m_converter.Convert(srcBgra, m_nv12Tex.Get())) return false;
    m_context->CopyResource(m_nv12Staging.Get(), m_nv12Tex.Get());

    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(m_context->Map(m_nv12Staging.Get(), 0, D3D11_MAP_READ, 0, &mapped))) return false;

    const DWORD dstSize = m_outW * m_outH * 3 / 2;
    ComPtr<IMFMediaBuffer> buf;
    MFCreateMemoryBuffer(dstSize, &buf);
    BYTE* dst = nullptr;
    buf->Lock(&dst, nullptr, nullptr);
    const uint8_t* src = static_cast<const uint8_t*>(mapped.pData);
    for (uint32_t y = 0; y < m_outH; ++y) {
        memcpy(dst + y * m_outW, src + y * mapped.RowPitch, m_outW);
    }
    uint8_t* uvDst = dst + m_outW * m_outH;
    const uint8_t* uvSrc = src + m_outH * mapped.RowPitch;
    for (uint32_t y = 0; y < m_outH / 2; ++y) {
        memcpy(uvDst + y * m_outW, uvSrc + y * mapped.RowPitch, m_outW);
    }
    buf->Unlock();
    buf->SetCurrentLength(dstSize);
    m_context->Unmap(m_nv12Staging.Get(), 0);

    ComPtr<IMFSample> sample;
    MFCreateSample(&sample);
    sample->AddBuffer(buf.Get());
    int64_t dur = 10000000LL / m_fps;
    sample->SetSampleTime(m_sampleIndex * dur);
    sample->SetSampleDuration(dur);
    m_sampleIndex++;

    if (FAILED(m_mft->ProcessInput(0, sample.Get(), 0))) return false;

    MFT_OUTPUT_STREAM_INFO info{};
    m_mft->GetOutputStreamInfo(0, &info);
    MFT_OUTPUT_DATA_BUFFER outBuf{};
    ComPtr<IMFSample> outSample;
    if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
        MFCreateSample(&outSample);
        ComPtr<IMFMediaBuffer> ob;
        MFCreateMemoryBuffer(std::max<DWORD>(info.cbSize, 1024 * 1024), &ob);
        outSample->AddBuffer(ob.Get());
        outBuf.pSample = outSample.Get();
    }

    DWORD status = 0;
    HRESULT hr = m_mft->ProcessOutput(0, 1, &outBuf, &status);
    if (hr == S_OK && outBuf.pSample) {
        ComPtr<IMFMediaBuffer> resBuf;
        outBuf.pSample->ConvertToContiguousBuffer(&resBuf);
        BYTE* p = nullptr;
        DWORD len = 0;
        if (SUCCEEDED(resBuf->Lock(&p, nullptr, &len))) {
            outPacket.data.assign(p, p + len);
            UINT32 cleanPoint = 0;
            outBuf.pSample->GetUINT32(MFSampleExtension_CleanPoint, &cleanPoint);
            outPacket.isKeyframe = (cleanPoint != 0) || forceIdr;
            outPacket.codec = m_codec;
            resBuf->Unlock();
        }
        if (info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) {
            outBuf.pSample->Release();
        }
    }

    QueryPerformanceCounter(&t1);
    outEncodeMs = (static_cast<double>(t1.QuadPart - t0.QuadPart) * 1000.0) / static_cast<double>(freq.QuadPart);
    return !outPacket.data.empty();
}

bool MftEncoder::ReconfigureBitrate(int32_t bitrateKbps) {
    if (!m_codecApi) return false;
    m_bitrateKbps = std::max(1000, std::min(100000, bitrateKbps));
    VARIANT b{};
    b.vt = VT_UI4;
    b.ulVal = static_cast<ULONG>(m_bitrateKbps * 1000);
    return SUCCEEDED(m_codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &b));
}

} // namespace nl
