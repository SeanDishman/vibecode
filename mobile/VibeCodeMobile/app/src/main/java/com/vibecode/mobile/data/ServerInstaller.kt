package com.vibecode.mobile.data

import com.jcraft.jsch.Session
import org.json.JSONObject
import java.io.IOException

/** What the installer reports while it runs. */
sealed interface InstallProgress {
    data class Step(val id: String, val text: String) : InstallProgress
    data class Line(val text: String) : InstallProgress
    data class Warning(val text: String) : InstallProgress
}

/** The installer's final ::result line. */
data class InstallResult(
    val port: Int,
    val serverKey: String,
    val serviceUser: String,
    val sshUser: String,
    val version: String,
    val node: String,
    val claude: String,
    val service: String,
    val forwarding: String,
    val hostname: String,
    val distro: String,
    val firstInstall: Boolean,
) {
    companion object {
        fun from(o: JSONObject) = InstallResult(
            port = o.optInt("port"),
            serverKey = o.optString("serverKey"),
            serviceUser = o.optString("serviceUser"),
            sshUser = o.optString("sshUser"),
            version = o.optString("version"),
            node = o.optString("node"),
            claude = o.optString("claude"),
            service = o.optString("service"),
            forwarding = o.optString("forwarding"),
            hostname = o.optString("hostname"),
            distro = o.optString("distro"),
            firstInstall = o.optBoolean("firstInstall"),
        )
    }
}

class InstallFailedException(message: String, val log: List<String>) : IOException(message)

/** The two files the phone ships to the server: the installer and the server it installs. */
class ServerPayload(val installer: ByteArray, val server: ByteArray) {
    /** The VERSION constant inside the bundled server, so the app can tell when the installed one is older. */
    val serverVersion: String by lazy {
        Regex("""const VERSION = '([0-9.]+)'""").find(String(server, Charsets.UTF_8))?.groupValues?.get(1) ?: "0"
    }
}

/**
 * Installs (or re-installs, or removes) the VibeCode server over an already-authenticated SSH session.
 *
 * The phone only ever hands the server PUBLIC keys: [deviceKey] (proves this phone inside the encrypted channel) and
 * [sshKeyLine] (opens the tunnel). The private halves stay in the phone's keystore.
 */
class ServerInstaller(private val payload: ServerPayload) {
    private val dir = ".vibecode-install"

    fun install(
        session: Session,
        deviceKey: ByteArray,
        sshKeyLine: String,
        deviceName: String,
        sudoPassword: CharArray?,
        onProgress: (InstallProgress) -> Unit,
    ): InstallResult {
        onProgress(InstallProgress.Step("upload", "Uploading the installer"))
        SshClient.upload(session, "$dir/install.sh", payload.installer)
        SshClient.upload(session, "$dir/vibecode-server.js", payload.server)
        val args = buildString {
            append("--device-key ").append(SshClient.quote(deviceKey.toBase64()))
            append(" --device-name ").append(SshClient.quote(deviceName.filter { it.isLetterOrDigit() || it in " ._()-" }.take(60)))
            append(" --ssh-key ").append(SshClient.quote(sshKeyLine))
            if (sudoPassword != null) append(" --sudo-stdin")
        }
        val o = run(session, args, sudoPassword, onProgress)
        return InstallResult.from(o)
    }

    fun uninstall(session: Session, sudoPassword: CharArray?, onProgress: (InstallProgress) -> Unit) {
        onProgress(InstallProgress.Step("upload", "Uploading the installer"))
        SshClient.upload(session, "$dir/install.sh", payload.installer)
        SshClient.upload(session, "$dir/vibecode-server.js", payload.server)
        run(session, "--uninstall" + if (sudoPassword != null) " --sudo-stdin" else "", sudoPassword, onProgress)
    }

    private fun run(session: Session, args: String, sudoPassword: CharArray?, onProgress: (InstallProgress) -> Unit): JSONObject {
        val log = mutableListOf<String>()
        var result: JSONObject? = null
        var error: String? = null
        // Minimal images (Alpine) ship without bash; it is the one thing the installer cannot install for itself.
        val command = "command -v bash >/dev/null 2>&1 || { command -v apk >/dev/null 2>&1 && apk add --no-cache bash >/dev/null 2>&1; }; " +
            "bash ~/$dir/install.sh $args 2>&1; rc=\$?; rm -rf ~/$dir; exit \$rc"
        val stdin = sudoPassword?.let { (String(it) + "\n").toByteArray() }
        val exit = SshClient.exec(session, command, stdin) { raw ->
            val line = raw.trimEnd()
            when {
                line.startsWith("::step ") -> {
                    val rest = line.removePrefix("::step ")
                    onProgress(InstallProgress.Step(rest.substringBefore(' '), rest.substringAfter(' ', "")))
                }
                line.startsWith("::warn ") -> onProgress(InstallProgress.Warning(line.removePrefix("::warn ")))
                line.startsWith("::error ") -> error = line.removePrefix("::error ")
                line.startsWith("::result ") -> result = runCatching { JSONObject(line.removePrefix("::result ")) }.getOrNull()
                line.isNotBlank() -> { log += line; if (log.size > 400) log.removeAt(0); onProgress(InstallProgress.Line(line)) }
            }
        }
        val o = result
        if (o != null && o.optBoolean("ok")) return o
        throw InstallFailedException(error ?: "The installer stopped (exit $exit). ${log.takeLast(3).joinToString(" ")}".trim(), log)
    }
}
