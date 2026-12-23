package com.karthik.pcremote

import android.content.Context
import android.util.Base64
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import java.security.spec.X509EncodedKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

object CryptoManager {
    private const val PREFS_NAME = "pc_remote_identity"
    private const val KEY_PHONE_ID = "phone_id"
    private const val KEY_PRIV_PKCS8 = "priv_pkcs8"
    private const val KEY_PUB_SPKI = "pub_spki"

    private val MAGIC = byteArrayOf(0x42, 0x44)
    private const val VERSION: Byte = 0x01
    private val HKDF_INFO = "backdoor-remote-v1".toByteArray(Charsets.UTF_8)

    const val CHANNEL_HANDSHAKE: Byte = 0x01
    const val CHANNEL_CONTROL: Byte = 0x02
    const val CHANNEL_SCREEN: Byte = 0x03
    const val CHANNEL_CAMERA: Byte = 0x04
    const val CHANNEL_FILE: Byte = 0x05

    const val ROLE_PC: Byte = 0x01
    const val ROLE_PHONE: Byte = 0x02

    private val random = SecureRandom()

    data class Identity(
        val phoneId: String,
        val privateKey: PrivateKey,
        val publicSpkiBase64: String
    )

    data class UnpackedFrame(
        val channel: Byte,
        val senderRole: Byte,
        val payload: ByteArray
    )

    data class ScreenFrame(
        val width: Int,
        val height: Int,
        val codec: Byte,
        val timestampMs: Long,
        val imageBytes: ByteArray
    )

    fun getOrCreateIdentity(context: Context): Identity {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val existingId = prefs.getString(KEY_PHONE_ID, null)
        val existingPriv = prefs.getString(KEY_PRIV_PKCS8, null)
        val existingPub = prefs.getString(KEY_PUB_SPKI, null)

        if (existingId != null && existingPriv != null && existingPub != null) {
            val privBytes = Base64.decode(existingPriv, Base64.NO_WRAP)
            val kf = KeyFactory.getInstance("EC")
            val priv = kf.generatePrivate(PKCS8EncodedKeySpec(privBytes))
            return Identity(existingId, priv, existingPub)
        }

        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"), random)
        val kp = kpg.generateKeyPair()

        val phoneId = "phone-" + randomBytes(4).joinToString("") { "%02x".format(it) }
        val privB64 = Base64.encodeToString(kp.private.encoded, Base64.NO_WRAP)
        val pubB64 = Base64.encodeToString(kp.public.encoded, Base64.NO_WRAP)

        prefs.edit()
            .putString(KEY_PHONE_ID, phoneId)
            .putString(KEY_PRIV_PKCS8, privB64)
            .putString(KEY_PUB_SPKI, pubB64)
            .apply()

        return Identity(phoneId, kp.private, pubB64)
    }

    fun randomBytes(count: Int): ByteArray = ByteArray(count).also { random.nextBytes(it) }

    fun signBase64(privateKey: PrivateKey, data: ByteArray): String {
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(privateKey, random)
        sig.update(data)
        return Base64.encodeToString(sig.sign(), Base64.NO_WRAP)
    }

    fun verifyBase64(publicSpkiBase64: String, data: ByteArray, sigBase64: String): Boolean {
        return try {
            val pubBytes = Base64.decode(publicSpkiBase64, Base64.NO_WRAP)
            val pubKey = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(pubBytes))
            val sig = Signature.getInstance("SHA256withECDSA")
            sig.initVerify(pubKey)
            sig.update(data)
            sig.verify(Base64.decode(sigBase64, Base64.NO_WRAP))
        } catch (_: Exception) {
            false
        }
    }

    fun createEphemeralEcdh(): Pair<KeyPair, String> {
        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"), random)
        val kp = kpg.generateKeyPair()
        val pubB64 = Base64.encodeToString(kp.public.encoded, Base64.NO_WRAP)
        return kp to pubB64
    }

    fun deriveSessionKey(
        localPrivate: PrivateKey,
        peerSpkiBase64: String,
        clientNonce: ByteArray,
        serverNonce: ByteArray
    ): ByteArray {
        val peerBytes = Base64.decode(peerSpkiBase64, Base64.NO_WRAP)
        val peerPub = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(peerBytes))

        val ka = KeyAgreement.getInstance("ECDH")
        ka.init(localPrivate)
        ka.doPhase(peerPub, true)
        val sharedSecret = ka.generateSecret()

        val salt = ByteArray(clientNonce.size + serverNonce.size)
        System.arraycopy(clientNonce, 0, salt, 0, clientNonce.size)
        System.arraycopy(serverNonce, 0, salt, clientNonce.size, serverNonce.size)

        return hkdfSha256(sharedSecret, salt, HKDF_INFO, 32)
    }

    private fun hkdfSha256(ikm: ByteArray, salt: ByteArray, info: ByteArray, outLen: Int): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(salt, "HmacSHA256"))
        val prk = mac.doFinal(ikm)

        mac.init(SecretKeySpec(prk, "HmacSHA256"))
        val out = ByteArray(outLen)
        var t = ByteArray(0)
        var offset = 0
        var counter = 1
        while (offset < outLen) {
            mac.reset()
            mac.update(t)
            mac.update(info)
            mac.update(counter.toByte())
            t = mac.doFinal()
            val copyLen = minOf(t.size, outLen - offset)
            System.arraycopy(t, 0, out, offset, copyLen)
            offset += copyLen
            counter++
        }
        return out
    }

    fun packPlaintext(channel: Byte, senderRole: Byte, payload: ByteArray): ByteArray {
        val frame = ByteArray(17 + payload.size)
        frame[0] = MAGIC[0]
        frame[1] = MAGIC[1]
        frame[2] = VERSION
        frame[3] = channel
        frame[4] = senderRole
        System.arraycopy(payload, 0, frame, 17, payload.size)
        return frame
    }

    fun packEncrypted(channel: Byte, senderRole: Byte, sessionKey: ByteArray, plaintext: ByteArray): ByteArray {
        val nonce = randomBytes(12)
        val aad = byteArrayOf(MAGIC[0], MAGIC[1], VERSION, channel, senderRole)

        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(sessionKey, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(aad)
        val cipherAndTag = cipher.doFinal(plaintext)

        val frame = ByteArray(17 + cipherAndTag.size)
        System.arraycopy(aad, 0, frame, 0, 5)
        System.arraycopy(nonce, 0, frame, 5, 12)
        System.arraycopy(cipherAndTag, 0, frame, 17, cipherAndTag.size)
        return frame
    }

    fun tryUnpack(frame: ByteArray, sessionKey: ByteArray?): UnpackedFrame? {
        if (frame.size < 17 || frame[0] != MAGIC[0] || frame[1] != MAGIC[1] || frame[2] != VERSION) {
            return null
        }

        val channel = frame[3]
        val senderRole = frame[4]

        if (channel == CHANNEL_HANDSHAKE) {
            return UnpackedFrame(channel, senderRole, frame.copyOfRange(17, frame.size))
        }

        if (sessionKey == null || frame.size < 17 + 16) return null

        return try {
            val aad = frame.copyOfRange(0, 5)
            val nonce = frame.copyOfRange(5, 17)
            val cipherAndTag = frame.copyOfRange(17, frame.size)

            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(sessionKey, "AES"), GCMParameterSpec(128, nonce))
            cipher.updateAAD(aad)
            val plain = cipher.doFinal(cipherAndTag)
            UnpackedFrame(channel, senderRole, plain)
        } catch (_: Exception) {
            null
        }
    }

    data class FileChunk(
        val transferId: String,
        val offset: Long,
        val isLast: Boolean,
        val data: ByteArray
    )

    fun packFileChunk(transferId: String, offset: Long, isLast: Boolean, chunk: ByteArray, length: Int = chunk.size): ByteArray {
        val idBytes = transferId.toByteArray(Charsets.UTF_8)
        val out = ByteArray(1 + idBytes.size + 8 + 1 + length)
        val bb = ByteBuffer.wrap(out).order(ByteOrder.BIG_ENDIAN)
        bb.put(idBytes.size.toByte())
        bb.put(idBytes)
        bb.putLong(offset)
        bb.put(if (isLast) 1 else 0)
        System.arraycopy(chunk, 0, out, 1 + idBytes.size + 9, length)
        return out
    }

    fun parseFileChunk(payload: ByteArray): FileChunk? {
        if (payload.size < 10) return null
        val idLen = payload[0].toInt() and 0xFF
        if (payload.size < 1 + idLen + 9) return null
        val id = String(payload, 1, idLen, Charsets.UTF_8)
        val bb = ByteBuffer.wrap(payload, 1 + idLen, 9).order(ByteOrder.BIG_ENDIAN)
        val offset = bb.long
        val isLast = bb.get().toInt() != 0
        val data = payload.copyOfRange(1 + idLen + 9, payload.size)
        return FileChunk(id, offset, isLast, data)
    }

    fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    fun decryptAesGcmBase64(key32: ByteArray, b64: String): ByteArray? {
        return try {
            val raw = Base64.decode(b64.trim(), Base64.DEFAULT)
            if (raw.size < 12 + 16) return null
            val nonce = raw.copyOfRange(0, 12)
            val cipherAndTag = raw.copyOfRange(12, raw.size)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key32, "AES"), GCMParameterSpec(128, nonce))
            cipher.doFinal(cipherAndTag)
        } catch (_: Exception) {
            null
        }
    }

    fun parseScreenPayload(payload: ByteArray): ScreenFrame? {
        if (payload.size < 14) return null
        val bb = ByteBuffer.wrap(payload).order(ByteOrder.BIG_ENDIAN)
        val w = bb.short.toInt() and 0xFFFF
        val h = bb.short.toInt() and 0xFFFF
        val codec = bb.get()
        val ts = bb.long
        val img = payload.copyOfRange(13, payload.size)
        return ScreenFrame(w, h, codec, ts, img)
    }
}
