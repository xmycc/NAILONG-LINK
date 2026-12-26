#pragma once
#include <cstdint>
#include <vector>
#include <mutex>
#include <condition_variable>
#include <thread>
#include <atomic>
#include <functional>

namespace nl {

// Background worker that encodes a raw BGRA 1:1 desktop frame to lossless RGB PNG
// using Windows Imaging Component (WIC). Used in Code/Text mode after 150ms idle
// so Snapdragon 870 receives true 4:4:4 razor-sharp text despite lacking HW 4:4:4 decode.
class StaticCrispEncoder {
public:
    using Callback = std::function<void(const uint8_t* pngData, uint32_t pngSize, uint32_t frameSeq, uint16_t width, uint16_t height)>;

    StaticCrispEncoder() = default;
    ~StaticCrispEncoder();

    void Start(Callback cb);
    void Stop();

    // Submit a raw BGRA frame copy for lossless PNG encoding. Cancels any older pending job.
    void Submit(uint32_t frameSeq, uint32_t width, uint32_t height, uint32_t rowPitch, const uint8_t* bgraData);
    void CancelPending(uint32_t minNewSeq);

private:
    struct Job {
        uint32_t frameSeq = 0;
        uint32_t width = 0;
        uint32_t height = 0;
        std::vector<uint8_t> bgra; // tightly packed width*height*4
    };

    void WorkerLoop();
    static bool EncodePngWic(uint32_t width, uint32_t height, const std::vector<uint8_t>& bgra, std::vector<uint8_t>& outPng);

    Callback m_cb;
    std::thread m_thread;
    std::mutex m_mutex;
    std::condition_variable m_cv;
    bool m_running = false;
    bool m_hasJob = false;
    Job m_job;
    std::atomic<uint32_t> m_latestAllowedSeq{ 0 };
};

} // namespace nl
