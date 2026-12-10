package com.vibecode.mobile.data

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.os.Build
import android.util.Base64
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.withContext
import java.io.File
import java.io.IOException
import java.security.MessageDigest

/**
 * The phone app keeping itself up to date, when the PC has it switched on (Phone window > Developer).
 *
 * Asks the PC - through the relay server, like every other request - whether a newer app is ready for this phone,
 * downloads the copy the PC built for it, checks its size and SHA-256, and hands it to Android's package installer.
 * That copy is the new app with this phone's own enrolment slot, signed with the same key as this one, so Android
 * installs it as an update and the phone stays paired. A file signed any other way is refused by Android itself.
 *
 * On Android 12 and later an app may update itself without a prompt once the user has allowed installs from it;
 * otherwise Android shows its own "Update this app?" screen, which [confirm] hands to the activity.
 */
object AppUpdater {
    /** Android's confirmation screen, waiting for the activity to show it: it can only start while the app is visible. */
    val confirm = MutableStateFlow<Intent?>(null)

    /** Why Android did not install an update, for the notice line; null once shown. */
    val failure = MutableStateFlow<String?>(null)

    private const val MAX_BYTES = 200L * 1024 * 1024
    private val Sha256 = Regex("[0-9a-f]{64}")

    /** Checks with the PC and, when it has an update for this phone, downloads and installs it. Returns a line for the
     *  user once an install has started, or null when there is nothing to do. */
    suspend fun run(context: Context, client: VpsClient, build: String): String? {
        val check = client.appUpdate(build)
        if (!check.optBoolean("available")) return null
        val target = check.optString("build")
        val size = check.optLong("size")
        val sha = check.optString("sha256")
        if (target.isBlank() || target == build || size !in 1..MAX_BYTES || !sha.matches(Sha256)) return null

        val file = File(context.cacheDir, "vibecode-update.apk")
        withContext(Dispatchers.IO) {
            file.delete()
            val digest = MessageDigest.getInstance("SHA-256")
            file.outputStream().use { out ->
                var offset = 0L
                while (offset < size) {
                    val piece = client.appUpdateChunk(target, offset)
                    if (piece.optLong("offset") != offset || piece.optLong("size") != size)
                        throw IOException("The PC changed the update while it was downloading.")
                    val data = Base64.decode(piece.optString("data"), Base64.DEFAULT)
                    if (data.isEmpty() || offset + data.size > size) throw IOException("The update did not arrive whole.")
                    out.write(data)
                    digest.update(data)
                    offset += data.size
                }
            }
            val got = digest.digest().joinToString("") { "%02x".format(it) }
            if (got != sha) {
                file.delete()
                throw IOException("The update did not arrive intact.")
            }
            try { install(context, file) } finally { file.delete() }
        }
        return "Updating VibeCode to the PC's new version…"
    }

    private fun install(context: Context, apk: File) {
        val installer = context.packageManager.packageInstaller
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
            setAppPackageName(context.packageName)
            // An app updating itself may skip the prompt on Android 12+, once installs from it are allowed.
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S)
                setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED)
        }
        val id = installer.createSession(params)
        installer.openSession(id).use { session ->
            session.openWrite("base.apk", 0, apk.length()).use { out ->
                apk.inputStream().use { it.copyTo(out) }
                session.fsync(out)
            }
            // Mutable: the installer adds the outcome to this intent.
            val flags = PendingIntent.FLAG_UPDATE_CURRENT or
                (if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) PendingIntent.FLAG_MUTABLE else 0)
            val outcome = Intent(context, UpdateReceiver::class.java).setPackage(context.packageName)
            session.commit(PendingIntent.getBroadcast(context, id, outcome, flags).intentSender)
        }
    }
}

/** Where Android reports on the update: a confirmation screen to show, or why it failed. On success the app restarts
 *  on the new version, so there is nothing to do here. */
class UpdateReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)) {
            PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                val screen = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU)
                    intent.getParcelableExtra(Intent.EXTRA_INTENT, Intent::class.java)
                else @Suppress("DEPRECATION") intent.getParcelableExtra(Intent.EXTRA_INTENT)
                AppUpdater.confirm.value = screen?.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            PackageInstaller.STATUS_SUCCESS -> Unit
            else -> AppUpdater.failure.value =
                intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)?.takeIf { it.isNotBlank() }
                    ?: "Android did not install it."
        }
    }
}
