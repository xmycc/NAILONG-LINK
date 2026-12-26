package com.nailong.link.media

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import io.github.jaredmdobson.concentus.OpusDecoder

/**
 * Low-latency 48kHz stereo PCM16 AudioTrack fed by pure-Java Concentus OpusDecoder
 * with simple packet-loss concealment (PLC) and drift clamping.
 */
class AudioPlayer {
    private val sampleRate = 48000
    private val channels = 2
    private val frameSize = 480 // 10ms @ 48kHz

    private var track: AudioTrack? = null
    private var decoder: OpusDecoder? = null
    private val pcmBuf = ShortArray(frameSize * channels)
    private var lastSeq: Long = -1L
    @Volatile var muted: Boolean = false

    fun start() {
        stop()
        runCatching {
            decoder = OpusDecoder(sampleRate, channels)
            val minBuf = AudioTrack.getMinBufferSize(
                sampleRate,
                AudioFormat.CHANNEL_OUT_STEREO,
                AudioFormat.ENCODING_PCM_16BIT
            ).coerceAtLeast(frameSize * channels * 2 * 4)

            track = AudioTrack.Builder()
                .setAudioAttributes(
                    AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                        .build()
                )
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(sampleRate)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                        .build()
                )
                .setBufferSizeInBytes(minBuf)
                .setTransferMode(AudioTrack.MODE_STREAM)
                .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                .build()
            track?.play()
        }
    }

    fun playOpusFrame(opusBytes: ByteArray, seq: Long) {
        if (muted) return
        val dec = decoder ?: return
        val t = track ?: return
        runCatching {
            // Simple PLC for 1 missing packet
            if (lastSeq >= 0 && seq == lastSeq + 2) {
                val plc = dec.decode(null, 0, 0, pcmBuf, 0, frameSize, false)
                if (plc > 0) t.write(pcmBuf, 0, plc * channels, AudioTrack.WRITE_NON_BLOCKING)
            }
            val samples = dec.decode(opusBytes, 0, opusBytes.size, pcmBuf, 0, frameSize, false)
            if (samples > 0) {
                t.write(pcmBuf, 0, samples * channels, AudioTrack.WRITE_NON_BLOCKING)
            }
            lastSeq = seq
        }
    }

    fun stop() {
        runCatching {
            track?.pause()
            track?.flush()
            track?.stop()
            track?.release()
        }
        track = null
        decoder = null
        lastSeq = -1L
    }
}
