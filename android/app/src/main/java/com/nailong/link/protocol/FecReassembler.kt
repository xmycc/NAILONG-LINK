package com.nailong.link.protocol

import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Reassembles fragmented UDP video frames and recovers any single dropped fragment per FEC group
 * using XOR parity matching NailongLink.Host XorFec.cs.
 */
class FecReassembler(
    private val maxPendingFrames: Int = 4,
    private val onFrameComplete: (data: ByteArray, frameSeq: Long, captureTsUs: Long, isKeyframe: Boolean, isH264: Boolean) -> Unit,
    private val onFrameDropped: (frameSeq: Long) -> Unit
) {
    private class FecGroup(val startIdx: Int, val count: Int, val parity: ByteArray)

    private class PendingFrame(
        val frameSeq: Long,
        val totalFrags: Int,
        val captureTsUs: Long,
        val isKeyframe: Boolean,
        val isH264: Boolean
    ) {
        val shards = arrayOfNulls<ByteArray>(totalFrags)
        var receivedCount = 0
        val fecGroups = HashMap<Int, FecGroup>()
        val createdAtMs = System.currentTimeMillis()

        fun addShard(idx: Int, data: ByteArray): Boolean {
            if (idx !in 0 until totalFrags) return false
            if (shards[idx] == null) {
                shards[idx] = data
                receivedCount++
            }
            return receivedCount == totalFrags
        }

        fun tryRecoverWithFec(): Boolean {
            var recoveredAny = false
            for (g in fecGroups.values) {
                var missingIdx = -1
                var missingCount = 0
                for (i in g.startIdx until (g.startIdx + g.count).coerceAtMost(totalFrags)) {
                    if (shards[i] == null) {
                        missingIdx = i
                        missingCount++
                    }
                }
                if (missingCount == 1 && missingIdx >= 0) {
                    val rec = recoverShard(shards, g.startIdx, g.count, missingIdx, g.parity)
                    if (rec != null) {
                        shards[missingIdx] = rec
                        receivedCount++
                        recoveredAny = true
                    }
                }
            }
            return recoveredAny
        }

        fun assemble(): ByteArray {
            var totalLen = 0
            for (s in shards) totalLen += s?.size ?: 0
            val out = ByteArray(totalLen)
            var off = 0
            for (s in shards) {
                if (s != null) {
                    System.arraycopy(s, 0, out, off, s.size)
                    off += s.size
                }
            }
            return out
        }
    }

    private val pending = LinkedHashMap<Long, PendingFrame>()
    private var lastCompletedSeq: Long = -1L
    var receivedFrames: Long = 0L
        private set
    var droppedFrames: Long = 0L
        private set
    var fecRecoveredCount: Long = 0L
        private set

    fun pushPacket(hdr: Protocol.UdpHeader, payload: ByteArray) {
        if (hdr.frameSeq <= lastCompletedSeq && lastCompletedSeq - hdr.frameSeq < 10000L) {
            return // Ignore late packet from already-completed/skipped frame
        }

        var frame = pending[hdr.frameSeq]
        if (hdr.mediaType == Protocol.MEDIA_VIDEO) {
            if (frame == null) {
                if (hdr.fragCount <= 0 || hdr.fragCount > 4096) return
                frame = PendingFrame(hdr.frameSeq, hdr.fragCount, hdr.captureTimestampUs, hdr.isKeyframe, hdr.isH264)
                pending[hdr.frameSeq] = frame
            }
            val complete = frame.addShard(hdr.fragIndex, payload)
            if (!complete) {
                if (frame.tryRecoverWithFec()) fecRecoveredCount++
            }
            if (frame.receivedCount == frame.totalFrags) {
                emitFrame(frame)
            } else {
                evictOldFrames()
            }
        } else if (hdr.mediaType == Protocol.MEDIA_VIDEO_FEC) {
            if (frame != null) {
                frame.fecGroups[hdr.groupId] = FecGroup(hdr.fragIndex, hdr.fragCount, payload)
                if (frame.tryRecoverWithFec()) fecRecoveredCount++
                if (frame.receivedCount == frame.totalFrags) {
                    emitFrame(frame)
                }
            }
        }
    }

    private fun emitFrame(frame: PendingFrame) {
        // Drop any older incomplete frames (chase latest frame for minimum latency!)
        val iter = pending.entries.iterator()
        while (iter.hasNext()) {
            val e = iter.next()
            if (e.key < frame.frameSeq) {
                droppedFrames++
                iter.remove()
                onFrameDropped(e.key)
            }
        }
        pending.remove(frame.frameSeq)
        lastCompletedSeq = frame.frameSeq
        receivedFrames++
        onFrameComplete(frame.assemble(), frame.frameSeq, frame.captureTsUs, frame.isKeyframe, frame.isH264)
    }

    private fun evictOldFrames() {
        while (pending.size > maxPendingFrames) {
            val oldest = pending.entries.firstOrNull() ?: break
            pending.remove(oldest.key)
            droppedFrames++
            onFrameDropped(oldest.key)
        }
    }

    fun reset() {
        pending.clear()
        lastCompletedSeq = -1L
    }

    companion object {
        fun recoverShard(
            allShards: Array<ByteArray?>,
            startIdx: Int,
            count: Int,
            missingIdx: Int,
            parityPayload: ByteArray
        ): ByteArray? {
            if (parityPayload.size < 2) return null
            val xorLen = ByteBuffer.wrap(parityPayload, 0, 2).order(ByteOrder.BIG_ENDIAN).short.toInt() and 0xFFFF
            val maxLen = parityPayload.size - 2
            val recovered = ByteArray(maxLen)
            System.arraycopy(parityPayload, 2, recovered, 0, maxLen)

            var origLen = xorLen
            val end = (startIdx + count).coerceAtMost(allShards.size)
            for (i in startIdx until end) {
                if (i == missingIdx) continue
                val s = allShards[i] ?: return null
                origLen = origLen xor s.size
                for (b in s.indices) {
                    recovered[b] = (recovered[b].toInt() xor s[b].toInt()).toByte()
                }
            }
            if (origLen < 0 || origLen > recovered.size) return null
            return if (origLen == recovered.size) recovered else recovered.copyOf(origLen)
        }
    }
}
