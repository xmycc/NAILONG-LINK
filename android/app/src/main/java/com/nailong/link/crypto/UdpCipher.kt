package com.nailong.link.crypto

import java.nio.ByteBuffer
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Per-packet AES-256-GCM UDP cipher matching NailongLink.Host UdpMediaTransport.cs.
 * Datagram layout: [8 bytes BE counter][ciphertext][16 bytes GCM tag]
 * Nonce (12 bytes): [4 bytes salt][8 bytes BE counter]
 * AAD: the 8 bytes BE counter
 */
class UdpCipher(key32: ByteArray, salt4: ByteArray) {
    private val keySpec = SecretKeySpec(key32.copyOf(), "AES")
    private val salt = salt4.copyOf()
    private val encLock = Any()
    private val decLock = Any()
    private val encCipher = Cipher.getInstance("AES/GCM/NoPadding")
    private val decCipher = Cipher.getInstance("AES/GCM/NoPadding")
    private var sendCounter: Long = 1L

    fun encrypt(plain: ByteArray, plainOffset: Int = 0, plainLength: Int = plain.size): ByteArray {
        synchronized(encLock) {
            val counter = sendCounter++
            val counterBytes = ByteArray(8)
            ByteBuffer.wrap(counterBytes).putLong(counter)

            val nonce = ByteArray(12)
            System.arraycopy(salt, 0, nonce, 0, 4)
            System.arraycopy(counterBytes, 0, nonce, 4, 8)

            encCipher.init(Cipher.ENCRYPT_MODE, keySpec, GCMParameterSpec(128, nonce))
            encCipher.updateAAD(counterBytes)
            val cipherWithTag = encCipher.doFinal(plain, plainOffset, plainLength)

            val out = ByteArray(8 + cipherWithTag.size)
            System.arraycopy(counterBytes, 0, out, 0, 8)
            System.arraycopy(cipherWithTag, 0, out, 8, cipherWithTag.size)
            return out
        }
    }

    fun decrypt(datagram: ByteArray, length: Int = datagram.size): ByteArray? {
        if (length < 8 + 24 + 16) return null
        return synchronized(decLock) {
            try {
                val nonce = ByteArray(12)
                System.arraycopy(salt, 0, nonce, 0, 4)
                System.arraycopy(datagram, 0, nonce, 4, 8)

                decCipher.init(Cipher.DECRYPT_MODE, keySpec, GCMParameterSpec(128, nonce))
                decCipher.updateAAD(datagram, 0, 8)
                decCipher.doFinal(datagram, 8, length - 8)
            } catch (_: Throwable) {
                null
            }
        }
    }
}
