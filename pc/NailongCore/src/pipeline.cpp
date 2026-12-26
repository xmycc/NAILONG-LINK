#include "nailong_core.h"
#include "dxgi_capture.h"
#include "nvenc_encoder.h"
#include "mft_encoder.h"
#include "static_crisp_encoder.h"

#include <windows.h>
#include <mmsystem.h>
#include <atomic>
#include <thread>
#include <mutex>
#include <cstring>
#include <algorithm>

namespace nl {

static uint64_t NowUs() {
    static LARGE_INTEGER s_freq = [] {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return f;
    }();
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    return static_cast<uint64_t>((static_cast<double>(now.QuadPart) * 1000000.0) / static_cast<double>(s_freq.QuadPart));
}

class Pipeline {
public:
    Pipeline(const NlConfig& cfg, NlCallbacks cbs) : m_cfg(cfg), m_cbs(cbs) {
        if (m_cfg.fps <= 0) m_cfg.fps = 60;
        if (m_cfg.bitrateKbps <= 0) m_cfg.bitrateKbps = 45000;
        if (m_cfg.crispDelayMs <= 0) m_cfg.crispDelayMs = 150;
        if (m_cfg.powerSaveDelayMs <= 0) m_cfg.powerSaveDelayMs = 300;
        m_crispEnabled.store(m_cfg.crispStaticEnabled != 0);
        m_crispDelayMs.store(m_cfg.crispDelayMs);
        m_powerSaveEnabled.store(m_cfg.powerSaveEnabled != 0);
        m_powerSaveDelayMs.store(m_cfg.powerSaveDelayMs);
        m_drawCursor.store(m_cfg.drawCursor != 0);
        m_targetBitrateKbps.store(m_cfg.bitrateKbps);
    }

    ~Pipeline() {
        Stop();
    }

    bool Start() {
        if (m_running.load()) return true;
        m_running.store(true);
        m_thread = std::thread(&Pipeline::RunLoop, this);
        return true;
    }

    void Stop() {
        m_running.store(false);
        if (m_thread.joinable()) m_thread.join();
        m_crisp.Stop();
    }

    void Reconfigure(const NlRuntimeConfig& rc) {
        if (rc.bitrateKbps > 0) {
            m_targetBitrateKbps.store(rc.bitrateKbps);
            m_bitrateDirty.store(true);
        }
        m_crispEnabled.store(rc.crispStaticEnabled != 0);
        if (rc.crispDelayMs > 0) m_crispDelayMs.store(rc.crispDelayMs);
        m_powerSaveEnabled.store(rc.powerSaveEnabled != 0);
        if (rc.powerSaveDelayMs > 0) m_powerSaveDelayMs.store(rc.powerSaveDelayMs);
        m_drawCursor.store(rc.drawCursor != 0);
        m_keyframeIntervalMs.store(rc.keyframeIntervalMs);
    }

    void ForceIdr() {
        m_forceIdr.store(true);
        m_forceCrispReset.store(true);
    }

    void GetStats(NlCoreStats& out) {
        std::lock_guard<std::mutex> lk(m_statsMutex);
        out = m_stats;
    }

private:
    void Log(int32_t level, const std::string& msg) {
        if (m_cbs.onLog) m_cbs.onLog(m_cbs.userData, level, msg.c_str());
    }

    bool InitBackend(std::string& outErr) {
        if (!m_capture.Initialize(m_cfg.deviceName, outErr)) {
            return false;
        }
        const uint32_t cw = m_capture.GetWidth();
        const uint32_t ch = m_capture.GetHeight();
        const uint32_t ow = (m_cfg.outputWidth > 0) ? static_cast<uint32_t>(m_cfg.outputWidth) : cw;
        const uint32_t oh = (m_cfg.outputHeight > 0) ? static_cast<uint32_t>(m_cfg.outputHeight) : ch;

        m_useNvenc = false;
        m_useMft = false;
        std::string encErr;
        if (m_nvenc.Initialize(
                m_capture.GetDevice(), m_capture.GetContext(),
                cw, ch, ow, oh, m_cfg.fps, m_targetBitrateKbps.load(), m_cfg.codec, encErr)) {
            m_useNvenc = true;
            Log(1, "Encoder initialized: " + m_nvenc.GetEncoderName());
        } else {
            Log(2, "NVENC unavailable (" + encErr + "), falling back to MFT.");
            std::string mftErr;
            if (m_mft.Initialize(
                    m_capture.GetDevice(), m_capture.GetContext(),
                    cw, ch, ow, oh, m_cfg.fps, m_targetBitrateKbps.load(), m_cfg.codec, mftErr)) {
                m_useMft = true;
                Log(1, "Encoder initialized: " + m_mft.GetEncoderName());
            } else if (m_cfg.codec == NL_CODEC_HEVC &&
                       m_mft.Initialize(
                           m_capture.GetDevice(), m_capture.GetContext(),
                           cw, ch, ow, oh, m_cfg.fps, m_targetBitrateKbps.load(), NL_CODEC_H264, mftErr)) {
                m_useMft = true;
                Log(1, "Encoder initialized (H.264 fallback): " + m_mft.GetEncoderName());
            } else {
                outErr = "All encoders failed. NVENC: " + encErr + " | MFT: " + mftErr;
                return false;
            }
        }

        // Create staging texture for static crisp PNG snapshots
        m_crispStaging.Reset();
        D3D11_TEXTURE2D_DESC sd{};
        sd.Width = cw;
        sd.Height = ch;
        sd.MipLevels = 1;
        sd.ArraySize = 1;
        sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        sd.SampleDesc.Count = 1;
        sd.Usage = D3D11_USAGE_STAGING;
        sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        m_capture.GetDevice()->CreateTexture2D(&sd, nullptr, &m_crispStaging);

        // Create cached last-frame texture on capture device so we can re-encode on ForceIDR / idle crisp
        m_lastFrameTex.Reset();
        D3D11_TEXTURE2D_DESC td{};
        td.Width = cw;
        td.Height = ch;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        m_capture.GetDevice()->CreateTexture2D(&td, nullptr, &m_lastFrameTex);
        m_hasLastFrame = false;

        {
            std::lock_guard<std::mutex> lk(m_statsMutex);
            m_stats.captureWidth = static_cast<int32_t>(cw);
            m_stats.captureHeight = static_cast<int32_t>(ch);
            m_stats.outputWidth = static_cast<int32_t>(ow & ~1u);
            m_stats.outputHeight = static_cast<int32_t>(oh & ~1u);
            m_stats.usingCrossAdapterBridge = m_useNvenc && m_nvenc.IsCrossAdapterBridge() ? 1 : 0;
            m_stats.activeCodec = m_useNvenc ? m_nvenc.GetCodec() : m_mft.GetCodec();
            m_stats.currentBitrateKbps = static_cast<uint32_t>(m_targetBitrateKbps.load());
            const std::string& nm = m_useNvenc ? m_nvenc.GetEncoderName() : m_mft.GetEncoderName();
            strncpy_s(m_stats.encoderName, nm.c_str(), _TRUNCATE);
        }
        return true;
    }

    void RunLoop() {
        timeBeginPeriod(1);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);

        m_crisp.Start([this](const uint8_t* data, uint32_t size, uint32_t seq, uint16_t w, uint16_t h) {
            {
                std::lock_guard<std::mutex> lk(m_statsMutex);
                m_stats.crispFrames++;
            }
            if (m_cbs.onCrispFrame) m_cbs.onCrispFrame(m_cbs.userData, data, size, seq, w, h);
        });

        std::string err;
        if (!InitBackend(err)) {
            Log(3, "Pipeline init failed: " + err);
            m_running.store(false);
            timeEndPeriod(1);
            return;
        }

        const double frameIntervalUs = 1000000.0 / static_cast<double>(std::max(1, m_cfg.fps));
        uint64_t nextTickUs = NowUs();
        uint64_t lastChangeUs = NowUs();
        uint64_t lastIdrUs = NowUs();
        uint64_t statsWindowStartUs = NowUs();
        uint32_t capCountWin = 0;
        uint32_t encCountWin = 0;
        double capMsSum = 0.0;
        double encMsSum = 0.0;
        uint32_t frameSeq = 1;
        bool crispSentForCurrentStatic = false;
        bool inIdlePowerSave = false;

        while (m_running.load()) {
            const uint64_t tickStartUs = NowUs();

            // Apply runtime bitrate change without restarting encoder
            if (m_bitrateDirty.exchange(false)) {
                int32_t br = m_targetBitrateKbps.load();
                bool ok = m_useNvenc ? m_nvenc.ReconfigureBitrate(br) : m_mft.ReconfigureBitrate(br);
                if (ok) {
                    std::lock_guard<std::mutex> lk(m_statsMutex);
                    m_stats.currentBitrateKbps = static_cast<uint32_t>(br);
                }
            }

            bool gotFrame = false;
            bool needReinit = false;
            CapturedFrame cap{};
            uint64_t c0 = NowUs();
            bool ok = m_capture.AcquireFrame(8, m_drawCursor.load(), gotFrame, cap, needReinit);
            double capMs = static_cast<double>(NowUs() - c0) / 1000.0;

            if (!ok || needReinit) {
                Log(2, "DXGI duplication lost, reinitializing...");
                m_capture.Shutdown();
                m_nvenc.Shutdown();
                m_mft.Shutdown();
                Sleep(150);
                if (!m_running.load()) break;
                if (!InitBackend(err)) {
                    Log(3, "Reinit failed: " + err);
                    Sleep(300);
                } else {
                    m_forceIdr.store(true);
                    crispSentForCurrentStatic = false;
                    lastChangeUs = NowUs();
                }
                continue;
            }

            if (gotFrame && cap.texture) {
                capCountWin++;
                capMsSum += capMs;
                m_capture.GetContext()->CopyResource(m_lastFrameTex.Get(), cap.texture);
                m_hasLastFrame = true;
                m_capture.ReleaseFrame();

                if (cap.hadDirtyContent || cap.pointerChanged) {
                    lastChangeUs = NowUs();
                    crispSentForCurrentStatic = false;
                    inIdlePowerSave = false;
                    m_crisp.CancelPending(frameSeq);
                }
            }

            if (m_forceCrispReset.exchange(false)) {
                crispSentForCurrentStatic = false;
            }

            const uint64_t nowUs = NowUs();
            const uint64_t idleMs = (nowUs > lastChangeUs) ? (nowUs - lastChangeUs) / 1000 : 0;
            const bool wantForceIdr = m_forceIdr.exchange(false);
            const int32_t gopMs = m_keyframeIntervalMs.load();
            const bool periodicIdr = (gopMs > 0) && ((nowUs - lastIdrUs) / 1000 >= static_cast<uint64_t>(gopMs));

            // Check static crisp PNG trigger (150ms idle in Code/Text mode)
            if (m_hasLastFrame && m_crispEnabled.load() && !crispSentForCurrentStatic &&
                idleMs >= static_cast<uint64_t>(m_crispDelayMs.load()) && m_crispStaging) {
                m_capture.GetContext()->CopyResource(m_crispStaging.Get(), m_lastFrameTex.Get());
                D3D11_MAPPED_SUBRESOURCE mapped{};
                if (SUCCEEDED(m_capture.GetContext()->Map(m_crispStaging.Get(), 0, D3D11_MAP_READ, 0, &mapped))) {
                    const uint32_t crispSeq = frameSeq++;
                    m_crisp.Submit(crispSeq, m_capture.GetWidth(), m_capture.GetHeight(),
                                   mapped.RowPitch, static_cast<const uint8_t*>(mapped.pData));
                    m_capture.GetContext()->Unmap(m_crispStaging.Get(), 0);
                    crispSentForCurrentStatic = true;
                }
            }

            // Decide whether to encode a video frame on this tick.
            // Skip duplicate static video frames once idle >= 50ms so we don't overwrite the 150ms crisp PNG
            // with redundant 4:2:0 frames between 150ms and powerSaveDelayMs (300ms).
            const bool powerSaveActive = m_powerSaveEnabled.load() &&
                idleMs >= static_cast<uint64_t>(m_powerSaveDelayMs.load()) &&
                !wantForceIdr && !periodicIdr &&
                (!m_crispEnabled.load() || crispSentForCurrentStatic);
            const bool skipDuplicateStatic = m_powerSaveEnabled.load() &&
                !gotFrame && !wantForceIdr && !periodicIdr &&
                idleMs >= 50;

            bool shouldEncode = m_hasLastFrame && (gotFrame || wantForceIdr || periodicIdr || (!powerSaveActive && !skipDuplicateStatic));
            if (powerSaveActive) {
                inIdlePowerSave = true;
                shouldEncode = false;
                std::lock_guard<std::mutex> lk(m_statsMutex);
                m_stats.skippedStaticTicks++;
                m_stats.isIdlePowerSave = 1;
            } else if (skipDuplicateStatic) {
                inIdlePowerSave = false;
                shouldEncode = false;
                std::lock_guard<std::mutex> lk(m_statsMutex);
                m_stats.skippedStaticTicks++;
            } else {
                inIdlePowerSave = false;
            }

            if (shouldEncode && (!inIdlePowerSave)) {
                EncodedPacket pkt{};
                double encMs = 0.0;
                bool encOk = m_useNvenc
                    ? m_nvenc.Encode(m_lastFrameTex.Get(), wantForceIdr || periodicIdr, pkt, encMs)
                    : m_mft.Encode(m_lastFrameTex.Get(), wantForceIdr || periodicIdr, pkt, encMs);

                if (encOk && !pkt.data.empty()) {
                    encCountWin++;
                    encMsSum += encMs;
                    if (pkt.isKeyframe) lastIdrUs = nowUs;
                    if (m_cbs.onEncodedFrame) {
                        m_cbs.onEncodedFrame(
                            m_cbs.userData,
                            pkt.data.data(),
                            static_cast<uint32_t>(pkt.data.size()),
                            frameSeq,
                            tickStartUs,
                            pkt.isKeyframe ? 1 : 0,
                            pkt.codec);
                    }
                    frameSeq++;
                }
            }

            // Update stats every 500ms
            const uint64_t winElapsedUs = nowUs - statsWindowStartUs;
            if (winElapsedUs >= 500000) {
                const double sec = static_cast<double>(winElapsedUs) / 1000000.0;
                std::lock_guard<std::mutex> lk(m_statsMutex);
                m_stats.captureFps = capCountWin / sec;
                m_stats.encodeFps = encCountWin / sec;
                m_stats.avgCaptureMs = capCountWin > 0 ? (capMsSum / capCountWin) : 0.0;
                m_stats.avgEncodeMs = encCountWin > 0 ? (encMsSum / encCountWin) : 0.0;
                m_stats.encodedFrames += encCountWin;
                m_stats.isIdlePowerSave = inIdlePowerSave ? 1 : 0;
                statsWindowStartUs = nowUs;
                capCountWin = 0;
                encCountWin = 0;
                capMsSum = 0.0;
                encMsSum = 0.0;
            }

            // Precise frame pacing
            nextTickUs += static_cast<uint64_t>(frameIntervalUs);
            uint64_t afterUs = NowUs();
            if (nextTickUs > afterUs) {
                uint64_t remainMs = (nextTickUs - afterUs) / 1000;
                if (remainMs > 1) Sleep(static_cast<DWORD>(remainMs - 1));
                while (NowUs() < nextTickUs && m_running.load()) {
                    YieldProcessor();
                }
            } else if (afterUs - nextTickUs > 50000) {
                nextTickUs = afterUs;
            }
        }

        m_crisp.Stop();
        m_crispStaging.Reset();
        m_lastFrameTex.Reset();
        m_nvenc.Shutdown();
        m_mft.Shutdown();
        m_capture.Shutdown();
        timeEndPeriod(1);
    }

    NlConfig m_cfg{};
    NlCallbacks m_cbs{};
    std::atomic<bool> m_running{ false };
    std::thread m_thread;

    std::atomic<bool> m_crispEnabled{ true };
    std::atomic<int32_t> m_crispDelayMs{ 150 };
    std::atomic<bool> m_powerSaveEnabled{ true };
    std::atomic<int32_t> m_powerSaveDelayMs{ 300 };
    std::atomic<bool> m_drawCursor{ true };
    std::atomic<int32_t> m_targetBitrateKbps{ 45000 };
    std::atomic<bool> m_bitrateDirty{ false };
    std::atomic<bool> m_forceIdr{ false };
    std::atomic<bool> m_forceCrispReset{ false };
    std::atomic<int32_t> m_keyframeIntervalMs{ 0 };

    DxgiCapture m_capture;
    NvencEncoder m_nvenc;
    MftEncoder m_mft;
    StaticCrispEncoder m_crisp;
    ComPtr<ID3D11Texture2D> m_lastFrameTex;
    ComPtr<ID3D11Texture2D> m_crispStaging;
    bool m_hasLastFrame = false;
    bool m_useNvenc = false;
    bool m_useMft = false;

    std::mutex m_statsMutex;
    NlCoreStats m_stats{};
};

} // namespace nl

// C API exports
extern "C" {

NL_API int32_t nl_enumerate_monitors(NlMonitorInfo* outMonitors, int32_t maxCount) {
    auto list = nl::DxgiCapture::EnumerateMonitors();
    if (!outMonitors || maxCount <= 0) return static_cast<int32_t>(list.size());
    int32_t count = std::min<int32_t>(maxCount, static_cast<int32_t>(list.size()));
    for (int32_t i = 0; i < count; ++i) {
        NlMonitorInfo m{};
        strncpy_s(m.deviceName, list[i].deviceName.c_str(), _TRUNCATE);
        strncpy_s(m.friendlyName, list[i].friendlyName.c_str(), _TRUNCATE);
        m.left = list[i].left;
        m.top = list[i].top;
        m.width = list[i].width;
        m.height = list[i].height;
        m.refreshHz = list[i].refreshHz;
        m.isPrimary = list[i].isPrimary ? 1 : 0;
        m.adapterVendorId = list[i].adapterVendorId;
        outMonitors[i] = m;
    }
    return count;
}

NL_API NlHandle nl_create(const NlConfig* cfg, NlCallbacks callbacks) {
    if (!cfg) return nullptr;
    return new nl::Pipeline(*cfg, callbacks);
}

NL_API int32_t nl_start(NlHandle handle) {
    if (!handle) return 0;
    return static_cast<nl::Pipeline*>(handle)->Start() ? 1 : 0;
}

NL_API void nl_stop(NlHandle handle) {
    if (handle) static_cast<nl::Pipeline*>(handle)->Stop();
}

NL_API void nl_destroy(NlHandle handle) {
    delete static_cast<nl::Pipeline*>(handle);
}

NL_API int32_t nl_reconfigure(NlHandle handle, const NlRuntimeConfig* cfg) {
    if (!handle || !cfg) return 0;
    static_cast<nl::Pipeline*>(handle)->Reconfigure(*cfg);
    return 1;
}

NL_API void nl_force_idr(NlHandle handle) {
    if (handle) static_cast<nl::Pipeline*>(handle)->ForceIdr();
}

NL_API int32_t nl_get_stats(NlHandle handle, NlCoreStats* outStats) {
    if (!handle || !outStats) return 0;
    static_cast<nl::Pipeline*>(handle)->GetStats(*outStats);
    return 1;
}

NL_API uint64_t nl_now_us(void) {
    return nl::NowUs();
}

} // extern "C"
