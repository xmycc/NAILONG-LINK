#pragma once
#include <stdint.h>

#ifdef _WIN32
  #ifdef NAILONG_CORE_EXPORTS
    #define NL_API __declspec(dllexport)
  #else
    #define NL_API __declspec(dllimport)
  #endif
#else
  #define NL_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef void* NlHandle;

// Video codec selection
typedef enum NlCodec {
    NL_CODEC_HEVC = 0,
    NL_CODEC_H264 = 1
} NlCodec;

// Monitor info returned by nl_enumerate_monitors
typedef struct NlMonitorInfo {
    char deviceName[64];     // e.g. "\\.\DISPLAY1"
    char friendlyName[128];  // e.g. "NVIDIA GeForce RTX 5060 Laptop GPU"
    int32_t left;
    int32_t top;
    int32_t width;
    int32_t height;
    int32_t refreshHz;
    int32_t isPrimary;
    uint32_t adapterVendorId; // 0x10DE = NVIDIA, 0x8086 = Intel, 0x1002 = AMD
} NlMonitorInfo;

typedef struct NlConfig {
    char deviceName[64];        // empty = primary monitor
    int32_t outputWidth;        // 0 = native capture width
    int32_t outputHeight;       // 0 = native capture height
    int32_t fps;                // default 60
    int32_t bitrateKbps;        // default 45000
    int32_t codec;              // NlCodec
    int32_t crispStaticEnabled; // 1 = emit 1:1 PNG after crispDelayMs unchanged
    int32_t crispDelayMs;       // default 150
    int32_t powerSaveEnabled;   // 1 = pause video after powerSaveDelayMs unchanged
    int32_t powerSaveDelayMs;   // default 300
    int32_t drawCursor;         // 1 = composite hardware cursor into frame
} NlConfig;

typedef struct NlRuntimeConfig {
    int32_t bitrateKbps;
    int32_t crispStaticEnabled;
    int32_t crispDelayMs;
    int32_t powerSaveEnabled;
    int32_t powerSaveDelayMs;
    int32_t drawCursor;
    int32_t keyframeIntervalMs; // 0 = infinite GOP (only on demand)
} NlRuntimeConfig;

typedef struct NlCoreStats {
    double captureFps;
    double encodeFps;
    double avgCaptureMs;
    double avgEncodeMs;
    uint64_t encodedFrames;
    uint64_t crispFrames;
    uint64_t skippedStaticTicks;
    uint32_t currentBitrateKbps;
    int32_t captureWidth;
    int32_t captureHeight;
    int32_t outputWidth;
    int32_t outputHeight;
    int32_t isIdlePowerSave;
    int32_t usingCrossAdapterBridge;
    int32_t activeCodec;        // NlCodec
    char encoderName[64];       // e.g. "NVENC HEVC (RTX 5060)"
} NlCoreStats;

typedef void (*NlEncodedFrameCallback)(
    void* userData,
    const uint8_t* data,
    uint32_t size,
    uint32_t frameSeq,
    uint64_t captureTimestampUs,
    int32_t isKeyframe,
    int32_t codec
);

typedef void (*NlCrispFrameCallback)(
    void* userData,
    const uint8_t* pngData,
    uint32_t pngSize,
    uint32_t frameSeq,
    uint16_t width,
    uint16_t height
);

typedef void (*NlLogCallback)(
    void* userData,
    int32_t level, // 0=debug, 1=info, 2=warn, 3=error
    const char* message
);

typedef struct NlCallbacks {
    void* userData;
    NlEncodedFrameCallback onEncodedFrame;
    NlCrispFrameCallback onCrispFrame;
    NlLogCallback onLog;
} NlCallbacks;

NL_API int32_t nl_enumerate_monitors(NlMonitorInfo* outMonitors, int32_t maxCount);
NL_API NlHandle nl_create(const NlConfig* cfg, NlCallbacks callbacks);
NL_API int32_t nl_start(NlHandle handle);
NL_API void nl_stop(NlHandle handle);
NL_API void nl_destroy(NlHandle handle);
NL_API int32_t nl_reconfigure(NlHandle handle, const NlRuntimeConfig* cfg);
NL_API void nl_force_idr(NlHandle handle);
NL_API int32_t nl_get_stats(NlHandle handle, NlCoreStats* outStats);
NL_API uint64_t nl_now_us(void);

#ifdef __cplusplus
}
#endif
