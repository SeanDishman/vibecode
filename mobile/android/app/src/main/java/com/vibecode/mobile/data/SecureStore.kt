package com.vibecode.mobile.data

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Where the server profile lives on the phone: one AES-256-GCM sealed blob in private preferences, under a key that
 * never leaves Android Keystore. The profile holds no secrets of its own - the pins in it are what matter, and GCM
 * stops anyone from quietly swapping them for an impostor's.
 */
class SecureStore(context: Context) {

    private val prefs = context.getSharedPreferences("vibecode.server", Context.MODE_PRIVATE)

    init {
        // Settings left by an early desktop pairing that kept its own preferences file and key. Nothing reads them.
        // Never delete DeviceIdentity's key here: it is the live key a PC-built app signs every request with. Deleting it on each start left the saved token signed by a key the PC never saw, so
        // the first restart after pairing (an update, a reboot, Android closing the app) locked the phone out.
        context.getSharedPreferences("vibecode.pairing", Context.MODE_PRIVATE).edit().clear().apply()
        runCatching { keyStore().deleteEntry("vibecode.pairing.key") }
    }

    fun load(): ServerProfile? {
        val stored = prefs.getString(KEY_SEALED, null) ?: return null
        return runCatching { ServerProfile.from(JSONObject(decrypt(stored) ?: return null)) }.getOrNull()
    }

    fun save(profile: ServerProfile) {
        check(prefs.edit().clear().putString(KEY_SEALED, encrypt(profile.toJson().toString())).commit()) {
            "The phone could not save the server details."
        }
    }

    /** The desktop this phone set up with: device token and PC identity, sealed like everything else here. */
    fun loadPairing(): DesktopPairing? {
        val stored = prefs.getString(KEY_PAIRING, null) ?: return null
        return decrypt(stored)?.let { runCatching { DesktopPairing.from(org.json.JSONObject(it)) }.getOrNull() }
    }

    fun savePairing(pairing: DesktopPairing) {
        check(prefs.edit().putString(KEY_PAIRING, encrypt(pairing.toJson().toString())).commit()) {
            "Could not save this phone's pairing."
        }
    }

    fun clear() {
        prefs.edit().clear().commit()
        runCatching { keyStore().deleteEntry(KEY_ALIAS) }
    }

    // ---------------- keystore-backed AES-GCM ----------------

    private fun keyStore() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    private fun secretKey(): SecretKey {
        val store = keyStore()
        (store.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            runCatching { return generateKey(strongBox = true) }
            runCatching { store.deleteEntry(KEY_ALIAS) }
        }
        return generateKey(strongBox = false)
    }

    private fun generateKey(strongBox: Boolean): SecretKey {
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        val spec = KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .apply { if (strongBox && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) setIsStrongBoxBacked(true) }
            .build()
        generator.init(spec)
        return generator.generateKey()
    }

    private fun encrypt(plain: String): String {
        val cipher = Cipher.getInstance(TRANSFORMATION).apply { init(Cipher.ENCRYPT_MODE, secretKey()) }
        val sealed = cipher.doFinal(plain.toByteArray())
        return Base64.encodeToString(cipher.iv + sealed, Base64.NO_WRAP)
    }

    private fun decrypt(stored: String): String? = runCatching {
        val payload = Base64.decode(stored, Base64.NO_WRAP)
        require(payload.size >= GCM_NONCE_BYTES + 16)
        val cipher = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.DECRYPT_MODE, secretKey(), GCMParameterSpec(128, payload.copyOfRange(0, GCM_NONCE_BYTES)))
        }
        String(cipher.doFinal(payload, GCM_NONCE_BYTES, payload.size - GCM_NONCE_BYTES))
    }.getOrNull()

    private companion object {
        const val KEY_ALIAS = "vibecode.server.key"
        const val KEY_SEALED = "sealed_server_v1"
        const val KEY_PAIRING = "sealed_desktop_v1"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val GCM_NONCE_BYTES = 12
    }
}
