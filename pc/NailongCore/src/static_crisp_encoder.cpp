#include "static_crisp_encoder.h"
#include <windows.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <objbase.h>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace nl {

StaticCrispEncoder::~StaticCrispEncoder() {
    Stop();
}

void StaticCrispEncoder::Start(Callback cb) {
    Stop();
    m_cb = std::move(cb);
    m_running = true;
    m_thread = std::thread(&StaticCrispEncoder::WorkerLoop, this);
}

void StaticCrispEncoder::Stop() {
    {
        std::lock_guard<std::mutex> lk(m_mutex);
        if (!m_running) return;
        m_running = false;
        m_hasJob = false;
    }
    m_cv.notify_all();
    if (m_thread.joinable()) m_thread.join();
}

void StaticCrispEncoder::Submit(uint32_t frameSeq, uint32_t width, uint32_t height, uint32_t rowPitch, const uint8_t* bgraData) {
    if (!bgraData || width == 0 || height == 0) return;
    const size_t tightPitch = static_cast<size_t>(width) * 4;
    Job job;
    job.frameSeq = frameSeq;
    job.width = width;
    job.height = height;
    job.bgra.resize(tightPitch * height);
    for (uint32_t y = 0; y < height; ++y) {
        memcpy(job.bgra.data() + y * tightPitch, bgraData + y * rowPitch, tightPitch);
    }

    {
        std::lock_guard<std::mutex> lk(m_mutex);
        if (!m_running) return;
        m_job = std::move(job);
        m_hasJob = true;
        m_latestAllowedSeq.store(frameSeq, std::memory_order_release);
    }
    m_cv.notify_one();
}

void StaticCrispEncoder::CancelPending(uint32_t minNewSeq) {
    m_latestAllowedSeq.store(minNewSeq, std::memory_order_release);
    std::lock_guard<std::mutex> lk(m_mutex);
    if (m_hasJob && m_job.frameSeq < minNewSeq) {
        m_hasJob = false;
    }
}

void StaticCrispEncoder::WorkerLoop() {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    while (true) {
        Job job;
        {
            std::unique_lock<std::mutex> lk(m_mutex);
            m_cv.wait(lk, [this] { return !m_running || m_hasJob; });
            if (!m_running) break;
            job = std::move(m_job);
            m_hasJob = false;
        }

        if (job.frameSeq < m_latestAllowedSeq.load(std::memory_order_acquire)) {
            continue;
        }

        std::vector<uint8_t> png;
        if (EncodePngWic(job.width, job.height, job.bgra, png) && !png.empty()) {
            // Discard stale crisp snapshot if desktop moved while encoding PNG
            if (job.frameSeq >= m_latestAllowedSeq.load(std::memory_order_acquire) && m_cb) {
                m_cb(png.data(), static_cast<uint32_t>(png.size()), job.frameSeq,
                     static_cast<uint16_t>(job.width), static_cast<uint16_t>(job.height));
            }
        }
    }
    CoUninitialize();
}

bool StaticCrispEncoder::EncodePngWic(uint32_t width, uint32_t height, const std::vector<uint8_t>& bgra, std::vector<uint8_t>& outPng) {
    outPng.clear();
    ComPtr<IWICImagingFactory> factory;
    if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory)))) {
        return false;
    }

    ComPtr<IStream> memStream;
    if (FAILED(CreateStreamOnHGlobal(nullptr, TRUE, &memStream))) {
        return false;
    }

    ComPtr<IWICBitmapEncoder> encoder;
    if (FAILED(factory->CreateEncoder(GUID_ContainerFormatPng, nullptr, &encoder))) {
        return false;
    }
    if (FAILED(encoder->Initialize(memStream.Get(), WICBitmapEncoderNoCache))) {
        return false;
    }

    ComPtr<IWICBitmapFrameEncode> frame;
    ComPtr<IPropertyBag2> props;
    if (FAILED(encoder->CreateNewFrame(&frame, &props))) {
        return false;
    }
    if (props) {
        // Fast zlib compression — desktop screenshots compress fast and small
        PROPBAG2 opt{};
        opt.pstrName = const_cast<LPOLESTR>(L"FilterOption");
        VARIANT var{};
        var.vt = VT_UI1;
        var.bVal = static_cast<BYTE>(WICPngFilterSub);
        props->Write(1, &opt, &var);
    }
    if (FAILED(frame->Initialize(props.Get()))) {
        return false;
    }
    if (FAILED(frame->SetSize(width, height))) {
        return false;
    }

    // Encode as 24-bit BGR (no alpha overhead, true lossless 4:4:4 RGB)
    WICPixelFormatGUID fmt = GUID_WICPixelFormat24bppBGR;
    frame->SetPixelFormat(&fmt);

    const UINT bgrStride = width * 3;
    std::vector<uint8_t> bgr(static_cast<size_t>(bgrStride) * height);
    const size_t srcStride = static_cast<size_t>(width) * 4;
    for (uint32_t y = 0; y < height; ++y) {
        const uint8_t* sp = bgra.data() + y * srcStride;
        uint8_t* dp = bgr.data() + y * bgrStride;
        for (uint32_t x = 0; x < width; ++x) {
            dp[x * 3 + 0] = sp[x * 4 + 0]; // B
            dp[x * 3 + 1] = sp[x * 4 + 1]; // G
            dp[x * 3 + 2] = sp[x * 4 + 2]; // R
        }
    }

    if (FAILED(frame->WritePixels(height, bgrStride, static_cast<UINT>(bgr.size()), bgr.data()))) {
        return false;
    }
    if (FAILED(frame->Commit()) || FAILED(encoder->Commit())) {
        return false;
    }

    STATSTG stat{};
    if (FAILED(memStream->Stat(&stat, STATFLAG_NONAME))) {
        return false;
    }
    const size_t size = static_cast<size_t>(stat.cbSize.QuadPart);
    outPng.resize(size);
    LARGE_INTEGER zero{};
    memStream->Seek(zero, STREAM_SEEK_SET, nullptr);
    ULONG read = 0;
    memStream->Read(outPng.data(), static_cast<ULONG>(size), &read);
    outPng.resize(read);
    return !outPng.empty();
}

} // namespace nl
