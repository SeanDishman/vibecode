package com.vibecode.mobile.data

import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyInfo
import android.security.keystore.KeyPermanentlyInvalidatedException
import android.security.keystore.KeyProperties
import android.security.keystore.StrongBoxUnavailableException
import android.security.keystore.UserNotAuthenticatedException
import com.vibecode.mobile.BuildConfig
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec

/** The phone's keys were wiped by the OS (the screen lock was removed). Only a fresh setup can replace them. */
class KeysInvalidatedException(cause: Throwable) : java.io.IOException(
    "This phone's keys were reset (the screen lock was changed or removed). Set the phone up with the server again.", cause)

/** How the keys are protected, for the security panel. */
data class KeySecurity(val hardware: Boolean, val strongBox: Boolean, val userAuth: Boolean)

/**
 * The phone's two identities, both P-256 keys generated inside Android Keystore and never exportable:
 *
 *  - the DEVICE key signs the VIBECODE-VPS handshake transcript - it is what the server checks before it will run
 *    anything at all;
 *  - the SSH key opens the tunnel, and the server's authorized_keys pins it to "forward to the VibeCode port only".
 *
 * Release builds require TEE or StrongBox backing, and both keys are bound to the user: they only sign within an hour
 * of the phone being unlocked with its screen lock or a strong biometric. A stolen phone that is locked cannot open a
 * connection, and malware without the user present cannot either.
 */
object DeviceKeys {
    private const val DEVICE_ALIAS = "vibecode.vps.device.v1"
    private const val SSH_ALIAS = "vibecode.vps.ssh.v1"
    private const val AUTH_WINDOW_SECONDS = 60 * 60

    val device: EcSigner = KeystoreSigner(DEVICE_ALIAS)
    val ssh: EcSigner = KeystoreSigner(SSH_ALIAS)

    private fun store() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    fun exists(): Boolean = store().let { it.containsAlias(DEVICE_ALIAS) && it.containsAlias(SSH_ALIAS) }

    /** Creates both keys if they are missing. Existing keys are kept: the server already trusts them. */
    @Synchronized
    fun ensure() {
        val store = store()
        for (alias in listOf(DEVICE_ALIAS, SSH_ALIAS)) {
            if (!store.containsAlias(alias)) generate(alias)
            requireHardware(alias)
        }
    }

    /** Fresh keys - used when setting up a new server, so a phone never reuses an identity another server knew. */
    @Synchronized
    fun regenerate() {
        reset()
        ensure()
    }

    @Synchronized
    fun reset() {
        val store = store()
        for (alias in listOf(DEVICE_ALIAS, SSH_ALIAS)) runCatching { store.deleteEntry(alias) }
    }

    fun security(): KeySecurity {
        val info = runCatching { keyInfo(DEVICE_ALIAS) }.getOrNull() ?: return KeySecurity(false, false, false)
        @Suppress("DEPRECATION")
        val hardware = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            info.securityLevel == KeyProperties.SECURITY_LEVEL_TRUSTED_ENVIRONMENT || info.securityLevel == KeyProperties.SECURITY_LEVEL_STRONGBOX
        } else info.isInsideSecureHardware
        val strongBox = Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && info.securityLevel == KeyProperties.SECURITY_LEVEL_STRONGBOX
        return KeySecurity(hardware, strongBox, info.isUserAuthenticationRequired)
    }

    private fun generate(alias: String) {
        // Strongest available first: StrongBox + user-bound, then TEE + user-bound. A debug build on an emulator with
        // no screen lock may fall back to an unbound key so it can be exercised at all; release builds never do.
        val attempts = buildList {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) add(true to true)
            add(false to true)
            if (BuildConfig.DEBUG) add(false to false)
        }
        var last: Exception? = null
        for ((strongBox, userAuth) in attempts) {
            try {
                KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                    initialize(spec(alias, strongBox, userAuth))
                }.generateKeyPair()
                return
            } catch (e: Exception) {
                if (e is StrongBoxUnavailableException || e is java.security.GeneralSecurityException ||
                    e is IllegalStateException || e is java.security.ProviderException) {
                    last = e
                    runCatching { store().deleteEntry(alias) }
                } else throw e
            }
        }
        throw IllegalStateException(
            "This phone could not create a protected key. Set a screen lock (PIN, pattern or password) and try again.", last)
    }

    private fun spec(alias: String, strongBox: Boolean, userAuth: Boolean): KeyGenParameterSpec =
        KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256)
            .apply {
                if (strongBox && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) setIsStrongBoxBacked(true)
                if (userAuth) {
                    setUserAuthenticationRequired(true)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        setUserAuthenticationParameters(AUTH_WINDOW_SECONDS,
                            KeyProperties.AUTH_BIOMETRIC_STRONG or KeyProperties.AUTH_DEVICE_CREDENTIAL)
                    } else {
                        @Suppress("DEPRECATION")
                        setUserAuthenticationValidityDurationSeconds(AUTH_WINDOW_SECONDS)
                    }
                    // Adding a fingerprint must not silently cut the phone off from its server.
                    setInvalidatedByBiometricEnrollment(false)
                }
            }
            .build()

    private fun keyInfo(alias: String): KeyInfo {
        val entry = store().getEntry(alias, null) as KeyStore.PrivateKeyEntry
        return KeyFactory.getInstance(entry.privateKey.algorithm, "AndroidKeyStore").getKeySpec(entry.privateKey, KeyInfo::class.java)
    }

    @Suppress("DEPRECATION")
    private fun requireHardware(alias: String) {
        val info = keyInfo(alias)
        val hardware = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            info.securityLevel == KeyProperties.SECURITY_LEVEL_TRUSTED_ENVIRONMENT || info.securityLevel == KeyProperties.SECURITY_LEVEL_STRONGBOX
        } else info.isInsideSecureHardware
        check(hardware || BuildConfig.DEBUG) { "This phone has no hardware-backed key store, so VibeCode cannot protect its keys." }
    }

    private class KeystoreSigner(private val alias: String) : EcSigner {
        private fun entry(): KeyStore.PrivateKeyEntry =
            store().getEntry(alias, null) as? KeyStore.PrivateKeyEntry
                ?: throw KeysInvalidatedException(IllegalStateException("missing key $alias"))

        override val publicKey: ECPublicKey get() = entry().certificate.publicKey as ECPublicKey

        override fun sign(data: ByteArray): ByteArray = try {
            Signature.getInstance("SHA256withECDSA").run {
                initSign(entry().privateKey)
                update(data)
                sign()
            }
        } catch (e: UserNotAuthenticatedException) {
            throw UnlockRequiredException(e)
        } catch (e: KeyPermanentlyInvalidatedException) {
            throw KeysInvalidatedException(e)
        }
    }
}
