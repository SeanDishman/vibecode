package com.vibecode.mobile.data

import android.content.Context

/**
 * The "ML-KEM layer" switch: when on, every connection to the PC also runs an ML-KEM-768 key exchange (FIPS 203,
 * post-quantum) beside the P-256 one, and the AES-256-GCM keys come from both secrets. Off by default because a PC
 * running an older VibeCode refuses the new handshake. Not secret, so a plain preferences file holds it.
 */
object PostQuantumSetting {
    private const val FILE = "vibecode.settings"
    private const val KEY = "mlkem_layer"

    @Volatile
    var enabled: Boolean = false
        private set

    fun load(context: Context) {
        enabled = context.getSharedPreferences(FILE, Context.MODE_PRIVATE).getBoolean(KEY, false)
    }

    fun set(context: Context, on: Boolean) {
        context.getSharedPreferences(FILE, Context.MODE_PRIVATE).edit().putBoolean(KEY, on).apply()
        enabled = on
    }
}
