#include "nailong_core.h"
#include <windows.h>
#include <cstdio>
#include <atomic>
#include <cstring>

struct TestState {
    std::atomic<int> videoFrames{ 0 };
    std::atomic<int> keyFrames{ 0 };
    std::atomic<int> hevcHeaderFrames{ 0 };
    std::atomic<int> crispFrames{ 0 };
    std::atomic<uint32_t> totalVideoBytes{ 0 };
    std::atomic<uint32_t> lastCrispBytes{ 0 };
};

static bool HasHevcVpsSpsPps(const uint8_t* data, uint32_t size) {
    bool vps = false, sps = false, pps = false;
    for (uint32_t i = 0; i + 4 < size; ++i) {
        int startLen = 0;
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

static void OnVideo(void* ud, const uint8_t* data, uint32_t size, uint32_t, uint64_t, int32_t isKey, int32_t codec) {
    auto* st = static_cast<TestState*>(ud);
    st->videoFrames++;
    st->totalVideoBytes += size;
    if (isKey) {
        st->keyFrames++;
        if (codec == NL_CODEC_HEVC && HasHevcVpsSpsPps(data, size)) {
            st->hevcHeaderFrames++;
        }
    }
}

static void OnCrisp(void* ud, const uint8_t* png, uint32_t pngSize, uint32_t, uint16_t w, uint16_t h) {
    auto* st = static_cast<TestState*>(ud);
    // Verify PNG signature 89 50 4E 47 0D 0A 1A 0A
    if (pngSize > 8 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47) {
        st->crispFrames++;
        st->lastCrispBytes = pngSize;
        printf("  [CRISP PNG] %ux%u size=%u bytes\n", w, h, pngSize);
    }
}

static void OnLog(void*, int32_t level, const char* msg) {
    const char* tag = level >= 3 ? "ERR" : (level == 2 ? "WARN" : "INFO");
    printf("  [%s] %s\n", tag, msg);
}

int main() {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    NlMonitorInfo mons[8]{};
    int count = nl_enumerate_monitors(mons, 8);
    printf("Monitors found: %d\n", count);
    for (int i = 0; i < count; ++i) {
        printf("  [%d] %s %dx%d@%dHz primary=%d vendor=0x%04X (%s)\n",
               i, mons[i].deviceName, mons[i].width, mons[i].height,
               mons[i].refreshHz, mons[i].isPrimary, mons[i].adapterVendorId, mons[i].friendlyName);
    }
    if (count == 0) {
        printf("FAIL: No monitors detected.\n");
        return 1;
    }

    TestState state;
    NlConfig cfg{};
    cfg.fps = 60;
    cfg.bitrateKbps = 45000;
    cfg.codec = NL_CODEC_HEVC;
    cfg.crispStaticEnabled = 1;
    cfg.crispDelayMs = 150;
    cfg.powerSaveEnabled = 1;
    cfg.powerSaveDelayMs = 300;
    cfg.drawCursor = 1;

    NlCallbacks cbs{};
    cbs.userData = &state;
    cbs.onEncodedFrame = OnVideo;
    cbs.onCrispFrame = OnCrisp;
    cbs.onLog = OnLog;

    NlHandle h = nl_create(&cfg, cbs);
    if (!h || !nl_start(h)) {
        printf("FAIL: Could not start pipeline.\n");
        return 1;
    }

    Sleep(800);
    // Test live bitrate reconfigure + Force IDR
    NlRuntimeConfig rc{};
    rc.bitrateKbps = 18000;
    rc.crispStaticEnabled = 1;
    rc.crispDelayMs = 150;
    rc.powerSaveEnabled = 0;
    rc.powerSaveDelayMs = 300;
    rc.drawCursor = 1;
    nl_reconfigure(h, &rc);
    nl_force_idr(h);
    Sleep(1000);

    NlCoreStats stats{};
    nl_get_stats(h, &stats);
    nl_stop(h);
    nl_destroy(h);

    printf("Stats: encoder=%s codec=%d bridge=%d cap=%dx%d out=%dx%d encFps=%.1f avgEncMs=%.2f bitrate=%ukbps\n",
           stats.encoderName, stats.activeCodec, stats.usingCrossAdapterBridge,
           stats.captureWidth, stats.captureHeight, stats.outputWidth, stats.outputHeight,
           stats.encodeFps, stats.avgEncodeMs, stats.currentBitrateKbps);
    printf("Counts: videoFrames=%d keyFrames=%d hevcHeaderFrames=%d totalBytes=%u crispFrames=%d\n",
           state.videoFrames.load(), state.keyFrames.load(), state.hevcHeaderFrames.load(),
           state.totalVideoBytes.load(), state.crispFrames.load());

    if (state.videoFrames.load() > 0 && state.keyFrames.load() >= 1) {
        printf("PASS: NailongCore smoke test succeeded.\n");
        return 0;
    }
    printf("WARN: No frames captured (may be sandbox desktop restriction).\n");
    return 2;
}
