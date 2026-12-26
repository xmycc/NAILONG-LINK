package com.nailong.link.crypto

import android.content.Context
import android.util.Base64
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import java.security.spec.X509EncodedKeySpec
import java.util.UUID

/**
 * Stores a persistent ECDSA P-256 device identity used for TOFU pairing and challenge-response auth.
 * Uses app-private SharedPreferences with standard JCA EC keys (100% reliable on HarmonyOS 4.2).
 */
class DeviceIdentity(context: Context) {
    private val prefs = context.getSharedPreferences("nailong_identity", Context.MODE_PRIVATE)

    val deviceId: String
    val keyPair: KeyPair
    val pubKeySpkiB64: String
    val fingerprintHex: String

    init {
        deviceId = prefs.getString("device_id", null) ?: UUID.randomUUID().toString().also {
            prefs.edit().putString("device_id", it).apply()
        }

        val savedPriv = prefs.getString("priv_pkcs8", null)
        val savedPub = prefs.getString("pub_spki", null)
        keyPair = if (savedPriv != null && savedPub != null) {
            runCatching {
                val kf = KeyFactory.getInstance("EC")
                val priv = kf.generatePrivate(PKCS8EncodedKeySpec(Base64.decode(savedPriv, Base64.NO_WRAP)))
                val pub = kf.generatePublic(X509EncodedKeySpec(Base64.decode(savedPub, Base64.NO_WRAP)))
                KeyPair(pub, priv)
            }.getOrElse { generateAndSave() }
        } else {
            generateAndSave()
        }

        val spki = keyPair.public.encoded
        pubKeySpkiB64 = Base64.encodeToString(spki, Base64.NO_WRAP)
        fingerprintHex = sha256Hex(spki)
    }

    fun signNonce(nonce: ByteArray): String {
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(keyPair.private)
        sig.update(nonce)
        return Base64.encodeToString(sig.sign(), Base64.NO_WRAP)
    }

    private fun generateAndSave(): KeyPair {
        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"))
        val kp = kpg.generateKeyPair()
        prefs.edit()
            .putString("priv_pkcs8", Base64.encodeToString(kp.private.encoded, Base64.NO_WRAP))
            .putString("pub_spki", Base64.encodeToString(kp.public.encoded, Base64.NO_WRAP))
            .apply()
        return kp
    }

    companion object {
        fun sha256Hex(bytes: ByteArray): String {
            val md = MessageDigest.getInstance("SHA-256").digest(bytes)
            val sb = StringBuilder(md.size * 2)
            for (b in md) sb.append(String.format("%02X", b))
            return sb.toString()
        }
    }
}
