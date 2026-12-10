package com.vibecode.mobile

import android.app.ActivityManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.asSharedFlow

/**
 * Ten minutes of staying connected after the user leaves the app.
 *
 * Android freezes an app within seconds of it leaving the screen, and lets the phone sleep once the screen is off. The
 * SSH session to the relay, and with it the way to the PC, used to die as soon as the user looked away, so every return
 * paid for a fresh connection: 20 to 30 seconds on mobile data. While the app is out of sight, [KeepAliveService] keeps it
 * running as a foreground service with the CPU awake. The polls and the session's keepalives carry on, so coming back
 * is instant. If the user has not come back after [WINDOW_MS], the app closes as if swiped away, and the connection
 * closes with it.
 */
object KeepAlive {
    const val WINDOW_MS = 10 * 60_000L

    /** When the app closes, on the [SystemClock.elapsedRealtime] clock; 0 while it is in sight or closing anyway. */
    @Volatile var deadline = 0L
        private set

    private val _expired = MutableSharedFlow<Unit>(extraBufferCapacity = 1)

    /** The window ran out with the app still out of sight: the activity closes itself. */
    val expired: SharedFlow<Unit> = _expired.asSharedFlow()

    /** The user left the app. Each departure starts a fresh ten minutes. */
    fun appHidden(context: Context) {
        deadline = SystemClock.elapsedRealtime() + WINDOW_MS
        try {
            ContextCompat.startForegroundService(context, Intent(context, KeepAliveService::class.java))
        } catch (_: Exception) {
            // Android refused the foreground service: the app goes into the background like any other, as it used to.
            deadline = 0L
        }
    }

    /** The user is back, or the app is closing: nothing more to keep. */
    fun stop() {
        deadline = 0L
        KeepAliveService.running?.update()
    }

    internal fun expire() {
        deadline = 0L
        _expired.tryEmit(Unit)
    }
}

/** See [KeepAlive]. Started when the app leaves the screen; it stops itself when the user comes back or time is up. */
class KeepAliveService : Service() {
    private val handler = Handler(Looper.getMainLooper())
    private val tick = Runnable { update() }
    private var wakeLock: PowerManager.WakeLock? = null
    private var inForeground = false

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        running = this
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Always first, even when the user is already back: Android ends an app whose service was started this way and
        // then stopped without ever going to the foreground.
        if (goForeground()) update() else stopSelf()
        return START_NOT_STICKY
    }

    /** Reads the deadline again: carry on, close the app because time is up, or just stop because the user is back. */
    fun update() {
        if (!inForeground) return   // onStartCommand goes to the foreground first, then looks
        handler.removeCallbacks(tick)
        val deadline = KeepAlive.deadline
        val left = deadline - SystemClock.elapsedRealtime()
        when {
            deadline == 0L -> finish()
            left <= 0L -> { KeepAlive.expire(); finish() }
            else -> {
                // A Handler's clock stops while the CPU sleeps, so the wake lock is what makes the ten minutes real ones.
                awake(left + 5_000L)
                handler.postDelayed(tick, left)
            }
        }
    }

    /** Swiped away from Recents while it was being kept: the user closed it, so stop keeping it. */
    override fun onTaskRemoved(rootIntent: Intent?) {
        KeepAlive.stop()
        super.onTaskRemoved(rootIntent)
    }

    /** Android 15's daily allowance for this kind of service ran out. Stop being foreground (it has to, within seconds)
     *  and leave the app to Android's ordinary background rules. */
    override fun onTimeout(startId: Int, fgsType: Int) {
        finish()
    }

    override fun onDestroy() {
        handler.removeCallbacks(tick)
        sleep()
        if (running === this) running = null
        super.onDestroy()
    }

    private fun goForeground(): Boolean = try {
        val type = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC else 0
        ServiceCompat.startForeground(this, NOTIFICATION_ID, notification(), type)
        inForeground = true
        true
    } catch (_: Exception) {
        false
    }

    private fun finish() {
        handler.removeCallbacks(tick)
        sleep()
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        inForeground = false
        stopSelf()
    }

    private fun awake(ms: Long) {
        val lock = wakeLock ?: (getSystemService(Context.POWER_SERVICE) as PowerManager)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "VibeCode:keepalive")
            .apply { setReferenceCounted(false) }
            .also { wakeLock = it }
        lock.acquire(ms)   // replaces the previous timeout, so it lasts exactly as long as the window
    }

    private fun sleep() {
        wakeLock?.let { if (it.isHeld) it.release() }
        wakeLock = null
    }

    private fun notification(): Notification {
        val manager = getSystemService(NotificationManager::class.java)
        if (manager.getNotificationChannel(CHANNEL) == null) {
            manager.createNotificationChannel(NotificationChannel(CHANNEL, "Staying connected", NotificationManager.IMPORTANCE_LOW).apply {
                description = "Shown while VibeCode keeps its connection to your PC for a few minutes after you leave it."
                setShowBadge(false)
            })
        }
        val left = (KeepAlive.deadline - SystemClock.elapsedRealtime()).coerceAtLeast(0L)
        return NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_stat_vibecode)
            .setContentTitle("Staying connected to your PC")
            .setContentText("VibeCode closes after 10 minutes in the background. Tap to go back.")
            // The countdown to the close, kept by the system's clock.
            .setWhen(System.currentTimeMillis() + left)
            .setShowWhen(true)
            .setUsesChronometer(true)
            .setChronometerCountDown(true)
            .setOngoing(true)
            .setSilent(true)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setContentIntent(openApp())
            .build()
    }

    /** Tapping it brings the app's own task forward. It uses the intent that task was started with, because a launch
     *  that differs from it (the installer's "Open" adds the package name) would put a second copy of the app on top. */
    private fun openApp(): PendingIntent {
        val base = runCatching { getSystemService(ActivityManager::class.java).appTasks.firstOrNull()?.taskInfo?.baseIntent }.getOrNull()
        val intent = Intent(base ?: Intent(this, MainActivity::class.java).setAction(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER))
            .setFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        return PendingIntent.getActivity(this, 0, intent, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
    }

    companion object {
        private const val CHANNEL = "keepalive"
        private const val NOTIFICATION_ID = 1

        /** The live service, so [KeepAlive.stop] can tell it at once. Only touched on the main thread. */
        internal var running: KeepAliveService? = null
            private set
    }
}
