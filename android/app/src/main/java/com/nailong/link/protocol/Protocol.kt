package com.nailong.link.protocol

import java.io.DataInputStream
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

object Protocol {
    const val MAX_CONTROL_PAYLOAD = 16 * 1024 * 1024
    const val UDP_PLAIN_HEADER_SIZE = 24

    // TCP Control message types
    const val MSG_SERVER_CHALLENGE: Byte = 0x00
    const val MSG_HELLO_AUTH: Byte = 0x01
    const val MSG_AUTH_RESULT: Byte = 0x02
    const val MSG_CONFIG_CHANGE: Byte = 0x10
    const val MSG_KEYFRAME_REQ: Byte = 0x11
    const val MSG_PING: Byte = 0x12
    const val MSG_PONG: Byte = 0x13
    const val MSG_INPUT_EVENT: Byte = 0x20
    const val MSG_CLIPBOARD_SYNC: Byte = 0x21
    const val MSG_STATIC_CRISP_FRAME: Byte = 0x30
    const val MSG_STATS_FEEDBACK: Byte = 0x40
    const val MSG_SERVER_STATS: Byte = 0x41
    const val MSG_DISCONNECT: Byte = 0x50

    // UDP media types
    const val MEDIA_VIDEO: Int = 1
    const val MEDIA_AUDIO_OPUS: Int = 2
    const val MEDIA_VIDEO_FEC: Int = 3
    const val MEDIA_KEEPALIVE: Int = 4
    const val MEDIA_NACK: Int = 5

    // UDP flags
    const val FLAG_KEYFRAME: Int = 1 shl 0
    const val FLAG_CODEC_H264: Int = 1 shl 1
    const val FLAG_END_OF_FRAME: Int = 1 shl 2
    const val FLAG_FEC_ENABLED: Int = 1 shl 3

    data class ControlFrame(val type: Byte, val payload: ByteArray)

    data class UdpHeader(
        val mediaType: Int,
        val flags: Int,
        val fragIndex: Int,
        val fragCount: Int,
        val groupId: Int,
        val frameSeq: Long,
        val captureTimestampUs: Long,
        val payloadLen: Int
    ) {
        val isKeyframe: Boolean get() = (flags and FLAG_KEYFRAME) != 0
        val isH264: Boolean get() = (flags and FLAG_CODEC_H264) != 0
        val isEndOfFrame: Boolean get() = (flags and FLAG_END_OF_FRAME) != 0
        val isFecEnabled: Boolean get() = (flags and FLAG_FEC_ENABLED) != 0
    }

    fun writeControlFrame(out: OutputStream, type: Byte, payload: ByteArray) {
        val header = ByteArray(5)
        ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN).putInt(payload.size).put(type)
        out.write(header)
        if (payload.isNotEmpty()) out.write(payload)
        out.flush()
    }

    fun readControlFrame(input: InputStream): ControlFrame? {
        val dis = if (input is DataInputStream) input else DataInputStream(input)
        val header = ByteArray(5)
        try {
            dis.readFully(header)
        } catch (_: EOFException) {
            return null
        }
        val bb = ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN)
        val len = bb.int
        val type = bb.get()
        if (len < 0 || len > MAX_CONTROL_PAYLOAD) {
            throw IllegalStateException("Invalid control payload length: $len")
        }
        val payload = ByteArray(len)
        if (len > 0) dis.readFully(payload)
        return ControlFrame(type, payload)
    }

    fun writeUdpHeader(
        dst: ByteArray,
        mediaType: Int,
        flags: Int,
        fragIndex: Int,
        fragCount: Int,
        groupId: Int,
        frameSeq: Long,
        captureTimestampUs: Long,
        payloadLen: Int
    ) {
        val bb = ByteBuffer.wrap(dst, 0, UDP_PLAIN_HEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
        bb.put(mediaType.toByte())
        bb.put(flags.toByte())
        bb.putShort(fragIndex.toShort())
        bb.putShort(fragCount.toShort())
        bb.putShort(groupId.toShort())
        bb.putInt(frameSeq.toInt())
        bb.putLong(captureTimestampUs)
        bb.putInt(payloadLen)
    }

    fun readUdpHeader(src: ByteArray): UdpHeader {
        val bb = ByteBuffer.wrap(src, 0, UDP_PLAIN_HEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
        val mt = bb.get().toInt() and 0xFF
        val fl = bb.get().toInt() and 0xFF
        val fi = bb.short.toInt() and 0xFFFF
        val fc = bb.short.toInt() and 0xFFFF
        val gid = bb.short.toInt() and 0xFFFF
        val seq = bb.int.toLong() and 0xFFFFFFFFL
        val ts = bb.long
        val len = bb.int
        return UdpHeader(mt, fl, fi, fc, gid, seq, ts, len)
    }

    fun buildMouseMove(xNorm: Int, yNorm: Int): ByteArray {
        val b = ByteArray(5)
        ByteBuffer.wrap(b).order(ByteOrder.BIG_ENDIAN)
            .put(1.toByte())
            .putShort(xNorm.coerceIn(0, 65535).toShort())
            .putShort(yNorm.coerceIn(0, 65535).toShort())
        return b
    }

    fun buildMouseButton(button: Int, down: Boolean, xNorm: Int, yNorm: Int): ByteArray {
        val b = ByteArray(7)
        ByteBuffer.wrap(b).order(ByteOrder.BIG_ENDIAN)
            .put(2.toByte())
            .put(button.toByte())
            .put(if (down) 1.toByte() else 0.toByte())
            .putShort(xNorm.coerceIn(0, 65535).toShort())
            .putShort(yNorm.coerceIn(0, 65535).toShort())
        return b
    }

    fun buildMouseWheel(deltaX: Int, deltaY: Int, xNorm: Int, yNorm: Int): ByteArray {
        val b = ByteArray(9)
        ByteBuffer.wrap(b).order(ByteOrder.BIG_ENDIAN)
            .put(3.toByte())
            .putShort(deltaX.coerceIn(-32768, 32767).toShort())
            .putShort(deltaY.coerceIn(-32768, 32767).toShort())
            .putShort(xNorm.coerceIn(0, 65535).toShort())
            .putShort(yNorm.coerceIn(0, 65535).toShort())
        return b
    }

    fun buildKeyCombo(mods: Int, vk: Int, action: Int = 2): ByteArray {
        val b = ByteArray(5)
        ByteBuffer.wrap(b).order(ByteOrder.BIG_ENDIAN)
            .put(4.toByte())
            .put(mods.toByte())
            .putShort(vk.toShort())
            .put(action.toByte())
        return b
    }

    fun buildUnicodeText(text: String): ByteArray {
        val utf8 = text.toByteArray(Charsets.UTF_8)
        val b = ByteArray(3 + utf8.size)
        ByteBuffer.wrap(b).order(ByteOrder.BIG_ENDIAN)
            .put(5.toByte())
            .putShort(utf8.size.toShort())
            .put(utf8)
        return b
    }

    fun mapTouchToNormalized(
        touchX: Float, touchY: Float,
        viewW: Float, viewH: Float,
        streamW: Int, streamH: Int
    ): Pair<Int, Int>? {
        if (viewW <= 0f || viewH <= 0f || streamW <= 0 || streamH <= 0) return null
        val viewAspect = viewW / viewH
        val streamAspect = streamW.toFloat() / streamH.toFloat()
        val drawW: Float
        val drawH: Float
        val offX: Float
        val offY: Float
        if (viewAspect > streamAspect) {
            drawH = viewH
            drawW = drawH * streamAspect
            offX = (viewW - drawW) / 2f
            offY = 0f
        } else {
            drawW = viewW
            drawH = drawW / streamAspect
            offX = 0f
            offY = (viewH - drawH) / 2f
        }
        val nx = ((touchX - offX) / drawW).coerceIn(0f, 1f)
        val ny = ((touchY - offY) / drawH).coerceIn(0f, 1f)
        return Pair((nx * 65535f).toInt(), (ny * 65535f).toInt())
    }
}
