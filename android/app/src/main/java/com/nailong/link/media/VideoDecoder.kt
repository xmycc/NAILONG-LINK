package com.nailong.link.media

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * Hardware low-latency HEVC / H.264 MediaCodec decoder tuned for Snapdragon 870 (Adreno 650 VPU).
 * Renders straight to SurfaceView with zero-copy, KEY_LOW_LATENCY=1, and immediate output release.
 */
class VideoDecoder(
    private val surface: Surface,
    private val width: Int,
    private val height: Int,
    private val isH264: Boolean,
    private val onFirstFrameRendered: () -> Unit
) {
    private data class InputItem(val data: ByteArray, val ptsUs: Long, val isKeyframe: Boolean)

    private var codec: MediaCodec? = null
    private val running = AtomicBoolean(false)
    private val queue = LinkedBlockingQueue<InputItem>(8)
    private var workerThread: Thread? = null
    private var hasRenderedFirst = false

    private val renderedFramesWin = AtomicLong(0)
    private val decodeMsSumUs = AtomicLong(0)
    private var statsWindowStartMs = System.currentTimeMillis()

    @Volatile var currentFps: Double = 0.0
        private set
    @Volatile var avgDecodeMs: Double = 0.0
        private set

    fun start() {
        if (running.getAndSet(true)) return
        val mime = if (isH264) MediaFormat.MIMETYPE_VIDEO_AVC else MediaFormat.MIMETYPE_VIDEO_HEVC
        codec = createLowLatencyCodec(mime, width, height, surface)
        workerThread = Thread({ decodeLoop() }, "NailongVideoDecoder").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }
    }

    fun submitFrame(data: ByteArray, captureTsUs: Long, isKeyframe: Boolean) {
        if (!running.get()) return
        // Always drop stale queued non-keyframes so latency never accumulates
        while (queue.size >= 2) {
            val head = queue.peek()
            if (head != null && !head.isKeyframe) {
                queue.poll()
            } else {
                break
            }
        }
        queue.offer(InputItem(data, captureTsUs, isKeyframe))
    }

    fun stop() {
        if (!running.getAndSet(false)) return
        queue.clear()
        runCatching { workerThread?.join(500) }
        workerThread = null
        runCatching {
            codec?.stop()
            codec?.release()
        }
        codec = null
    }

    private fun createLowLatencyCodec(mime: String, w: Int, h: Int, surface: Surface): MediaCodec {
        val c = MediaCodec.createDecoderByType(mime)
        val attempts = listOf(
            // Attempt 1: Android standard low-latency + Qualcomm vendor low-latency key (best on Snapdragon 870)
            {
                val f = MediaFormat.createVideoFormat(mime, w, h)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
                f.setInteger(MediaFormat.KEY_OPERATING_RATE, 60)
                f.setInteger(MediaFormat.KEY_PRIORITY, 0) // Real-time
                f.setInteger("vendor.qti-ext-dec-low-latency.enable", 1)
                f
            },
            // Attempt 2: Standard low-latency only
            {
                val f = MediaFormat.createVideoFormat(mime, w, h)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
                f.setInteger(MediaFormat.KEY_PRIORITY, 0)
                f
            },
            // Attempt 3: Clean baseline MediaFormat
            {
                MediaFormat.createVideoFormat(mime, w, h)
            }
        )

        var lastErr: Exception? = null
        for (builder in attempts) {
            try {
                c.configure(builder(), surface, null, 0)
                c.start()
                return c
            } catch (e: Exception) {
                lastErr = e
                runCatching { c.reset() }
            }
        }
        throw IllegalStateException("Failed to configure MediaCodec for $mime ${w}x$h", lastErr)
    }

    private fun decodeLoop() {
        val info = MediaCodec.BufferInfo()
        val submitTimes = HashMap<Long, Long>()

        while (running.get()) {
            val c = codec ?: break
            try {
                // Feed input
                val item = queue.poll(4, TimeUnit.MILLISECONDS)
                if (item != null) {
                    val inIdx = c.dequeueInputBuffer(5000)
                    if (inIdx >= 0) {
                        val buf = c.getInputBuffer(inIdx)
                        if (buf != null) {
                            buf.clear()
                            if (item.data.size <= buf.remaining()) {
                                buf.put(item.data)
                                submitTimes[item.ptsUs] = System.nanoTime()
                                c.queueInputBuffer(
                                    inIdx, 0, item.data.size, item.ptsUs,
                                    if (item.isKeyframe) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                                )
                            } else {
                                c.queueInputBuffer(inIdx, 0, 0, 0, 0)
                            }
                        }
                    }
                }

                // Drain ALL ready output buffers immediately (render latest frame with zero buffering!)
                var outIdx = c.dequeueOutputBuffer(info, 0)
                while (outIdx >= 0) {
                    val startNs = submitTimes.remove(info.presentationTimeUs)
                    if (startNs != null) {
                        decodeMsSumUs.addAndGet((System.nanoTime() - startNs) / 1000L)
                    }
                    c.releaseOutputBuffer(outIdx, true)
                    renderedFramesWin.incrementAndGet()
                    if (!hasRenderedFirst) {
                        hasRenderedFirst = true
                        onFirstFrameRendered()
                    }
                    outIdx = c.dequeueOutputBuffer(info, 0)
                }

                val nowMs = System.currentTimeMillis()
                val elapsed = nowMs - statsWindowStartMs
                if (elapsed >= 500L) {
                    val cnt = renderedFramesWin.getAndSet(0)
                    val decUs = decodeMsSumUs.getAndSet(0)
                    currentFps = cnt * 1000.0 / elapsed.toDouble()
                    avgDecodeMs = if (cnt > 0) (decUs / 1000.0) / cnt.toDouble() else 0.0
                    statsWindowStartMs = nowMs
                }
            } catch (_: Throwable) {
                if (!running.get()) break
            }
        }
    }
}
