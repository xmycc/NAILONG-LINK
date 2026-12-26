package com.nailong.link

import com.nailong.link.crypto.UdpCipher
import com.nailong.link.protocol.FecReassembler
import com.nailong.link.protocol.Protocol
import com.nailong.link.ui.VirtualKeyboardHelper
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom

class ProtocolTest {
    @Test
    fun udpCipher_roundTripsAndRejectsTamper() {
        val rng = SecureRandom()
        val key = ByteArray(32).also(rng::nextBytes)
        val salt = ByteArray(4).also(rng::nextBytes)
        val plain = ByteArray(Protocol.UDP_PLAIN_HEADER_SIZE + 64)
        Protocol.writeUdpHeader(plain, Protocol.MEDIA_VIDEO, Protocol.FLAG_KEYFRAME or Protocol.FLAG_END_OF_FRAME, 0, 1, 3, 77L, 987654L, 64)

        val cipher = UdpCipher(key, salt)
        val enc = cipher.encrypt(plain)
        val dec = cipher.decrypt(enc)
        assertNotNull(dec)
        assertArrayEquals(plain, dec)

        val hdr = Protocol.readUdpHeader(dec!!)
        assertEquals(Protocol.MEDIA_VIDEO, hdr.mediaType)
        assertEquals(77L, hdr.frameSeq)
        assertEquals(987654L, hdr.captureTimestampUs)
        assertEquals(true, hdr.isKeyframe)

        enc[10] = (enc[10].toInt() xor 0xFF).toByte()
        assertNull(cipher.decrypt(enc))
    }

    @Test
    fun xorFec_recoversSingleMissingShard() {
        val rng = SecureRandom()
        val shards = arrayOf(
            ByteArray(1000).also(rng::nextBytes),
            ByteArray(1000).also(rng::nextBytes),
            ByteArray(623).also(rng::nextBytes)
        )
        var xorLen = 0
        val maxLen = 1000
        val parity = ByteArray(2 + maxLen)
        for (s in shards) {
            xorLen = xorLen xor s.size
            for (i in s.indices) parity[2 + i] = (parity[2 + i].toInt() xor s[i].toInt()).toByte()
        }
        ByteBuffer.wrap(parity, 0, 2).order(ByteOrder.BIG_ENDIAN).putShort(xorLen.toShort())

        for (drop in shards.indices) {
            val rx = arrayOfNulls<ByteArray>(shards.size)
            for (i in shards.indices) if (i != drop) rx[i] = shards[i]
            val rec = FecReassembler.recoverShard(rx, 0, shards.size, drop, parity)
            assertNotNull(rec)
            assertArrayEquals(shards[drop], rec)
        }
    }

    @Test
    fun touchMapping_accountsForLetterbox() {
        // 16:9 view displaying 16:10 stream => centered horizontally
        val center = Protocol.mapTouchToNormalized(960f, 540f, 1920f, 1080f, 2560, 1600)
        assertNotNull(center)
        assertEquals(32767.0, center!!.first.toDouble(), 5.0)
        assertEquals(32767.0, center.second.toDouble(), 5.0)
    }

    @Test
    fun virtualKeyboard_mapsCharsAndBuildsKeyCombo() {
        assertEquals(0x53, VirtualKeyboardHelper.mapCharWithModifiersToVk('s'))
        assertEquals(0x53, VirtualKeyboardHelper.mapCharWithModifiersToVk('S'))
        assertEquals(0x31, VirtualKeyboardHelper.mapCharWithModifiersToVk('1'))
        assertEquals(0x20, VirtualKeyboardHelper.mapCharWithModifiersToVk(' '))
        assertEquals(0xBD, VirtualKeyboardHelper.mapCharWithModifiersToVk('-'))
        assertNull(VirtualKeyboardHelper.mapCharWithModifiersToVk('中'))

        val combo = Protocol.buildKeyCombo(VirtualKeyboardHelper.MOD_CTRL or VirtualKeyboardHelper.MOD_SHIFT, 0x53, 2)
        assertEquals(5, combo.size)
        assertEquals(4.toByte(), combo[0])
        assertEquals((VirtualKeyboardHelper.MOD_CTRL or VirtualKeyboardHelper.MOD_SHIFT).toByte(), combo[1])
        assertEquals(0x00.toByte(), combo[2])
        assertEquals(0x53.toByte(), combo[3])
        assertEquals(2.toByte(), combo[4])
    }
}
