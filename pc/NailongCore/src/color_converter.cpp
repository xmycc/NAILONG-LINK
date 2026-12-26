#include "color_converter.h"
#include <cstdio>

namespace nl {

ColorConverter::~ColorConverter() {
    Shutdown();
}

bool ColorConverter::Initialize(
    ID3D11Device* device,
    ID3D11DeviceContext* context,
    uint32_t inW, uint32_t inH,
    uint32_t outW, uint32_t outH)
{
    Shutdown();
    m_device = device;
    m_context = context;
    m_inW = inW;
    m_inH = inH;
    m_outW = outW;
    m_outH = outH;

    if (FAILED(m_device.As(&m_videoDevice)) || FAILED(m_context.As(&m_videoContext))) {
        return false;
    }

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
    desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    desc.InputFrameRate.Numerator = 60;
    desc.InputFrameRate.Denominator = 1;
    desc.InputWidth = inW;
    desc.InputHeight = inH;
    desc.OutputFrameRate.Numerator = 60;
    desc.OutputFrameRate.Denominator = 1;
    desc.OutputWidth = outW;
    desc.OutputHeight = outH;
    desc.Usage = D3D11_VIDEO_USAGE_OPTIMAL_QUALITY;

    if (FAILED(m_videoDevice->CreateVideoProcessorEnumerator(&desc, &m_enumerator))) {
        return false;
    }
    if (FAILED(m_videoDevice->CreateVideoProcessor(m_enumerator.Get(), 0, &m_processor))) {
        return false;
    }

    ComPtr<ID3D11VideoContext1> vc1;
    if (SUCCEEDED(m_videoContext.As(&vc1))) {
        vc1->VideoProcessorSetStreamColorSpace1(m_processor.Get(), 0, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        vc1->VideoProcessorSetOutputColorSpace1(m_processor.Get(), DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P709);
    } else {
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs{};
        inCs.RGB_Range = 0; // Full
        inCs.YCbCr_Matrix = 1; // BT.709
        m_videoContext->VideoProcessorSetStreamColorSpace(m_processor.Get(), 0, &inCs);

        D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs{};
        outCs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        outCs.YCbCr_Matrix = 1; // BT.709
        m_videoContext->VideoProcessorSetOutputColorSpace(m_processor.Get(), &outCs);
    }

    m_videoContext->VideoProcessorSetStreamAutoProcessingMode(m_processor.Get(), 0, FALSE);

    RECT srcRect{ 0, 0, static_cast<LONG>(inW), static_cast<LONG>(inH) };
    RECT dstRect{ 0, 0, static_cast<LONG>(outW), static_cast<LONG>(outH) };
    m_videoContext->VideoProcessorSetStreamSourceRect(m_processor.Get(), 0, TRUE, &srcRect);
    m_videoContext->VideoProcessorSetStreamDestRect(m_processor.Get(), 0, TRUE, &dstRect);
    m_videoContext->VideoProcessorSetOutputTargetRect(m_processor.Get(), TRUE, &dstRect);

    return true;
}

void ColorConverter::Shutdown() {
    m_processor.Reset();
    m_enumerator.Reset();
    m_videoContext.Reset();
    m_videoDevice.Reset();
    m_context.Reset();
    m_device.Reset();
}

bool ColorConverter::Convert(ID3D11Texture2D* srcBgra, ID3D11Texture2D* dstNv12) {
    if (!m_processor || !srcBgra || !dstNv12) return false;

    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inDesc{};
    inDesc.FourCC = 0;
    inDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    inDesc.Texture2D.MipSlice = 0;
    inDesc.Texture2D.ArraySlice = 0;
    ComPtr<ID3D11VideoProcessorInputView> inView;
    HRESULT hr = m_videoDevice->CreateVideoProcessorInputView(srcBgra, m_enumerator.Get(), &inDesc, &inView);
    if (FAILED(hr)) {
        char buf[128];
        snprintf(buf, sizeof(buf), "[ColorConverter] CreateVideoProcessorInputView failed: 0x%08X\n", static_cast<unsigned>(hr));
        OutputDebugStringA(buf);
        fprintf(stderr, "%s", buf);
        return false;
    }

    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outDesc{};
    outDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    outDesc.Texture2D.MipSlice = 0;
    ComPtr<ID3D11VideoProcessorOutputView> outView;
    hr = m_videoDevice->CreateVideoProcessorOutputView(dstNv12, m_enumerator.Get(), &outDesc, &outView);
    if (FAILED(hr)) {
        char buf[128];
        snprintf(buf, sizeof(buf), "[ColorConverter] CreateVideoProcessorOutputView failed: 0x%08X\n", static_cast<unsigned>(hr));
        OutputDebugStringA(buf);
        fprintf(stderr, "%s", buf);
        return false;
    }

    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = inView.Get();
    hr = m_videoContext->VideoProcessorBlt(m_processor.Get(), outView.Get(), 0, 1, &stream);
    if (FAILED(hr)) {
        char buf[128];
        snprintf(buf, sizeof(buf), "[ColorConverter] VideoProcessorBlt failed: 0x%08X\n", static_cast<unsigned>(hr));
        OutputDebugStringA(buf);
        fprintf(stderr, "%s", buf);
        return false;
    }
    return true;
}

} // namespace nl
