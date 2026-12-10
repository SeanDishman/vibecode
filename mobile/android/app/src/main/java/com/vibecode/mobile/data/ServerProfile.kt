package com.vibecode.mobile.data

import org.json.JSONObject

/**
 * Everything the phone keeps about its server. None of it is secret - the SSH password is used once during setup and
 * never stored, and both private keys live in the hardware keystore - but it is still kept encrypted (SecureStore),
 * because the two pins are what stop anyone else's machine from posing as this one.
 */
data class ServerProfile(
    val host: String,
    val sshPort: Int,
    /** The account the tunnel logs in as: the one the user typed at setup. */
    val sshUser: String,
    /** SSH host key recorded (and confirmed by the user) at setup. */
    val hostKey: HostKeyPin,
    /** The server's VIBECODE-VPS identity key (SPKI, base64), received over the confirmed SSH session. */
    val serverKey: String,
    val serverPort: Int,
    val name: String,
    /** The account the agents run as on the server - "vibecode" when installed by root. */
    val serviceUser: String,
    val installedVersion: String,
    val installedAt: Long,
) {
    val serverKeyBytes: ByteArray get() = serverKey.fromBase64()
    val address: String get() = if (sshPort == 22) host else "$host:$sshPort"

    fun toJson(): JSONObject = JSONObject()
        .put("host", host).put("sshPort", sshPort).put("sshUser", sshUser)
        .put("hostKeyType", hostKey.type).put("hostKey", hostKey.key)
        .put("serverKey", serverKey).put("serverPort", serverPort).put("name", name)
        .put("serviceUser", serviceUser).put("installedVersion", installedVersion).put("installedAt", installedAt)

    companion object {
        fun from(o: JSONObject) = ServerProfile(
            host = o.getString("host"),
            sshPort = o.optInt("sshPort", 22),
            sshUser = o.getString("sshUser"),
            hostKey = HostKeyPin(o.getString("hostKeyType"), o.getString("hostKey")),
            serverKey = o.getString("serverKey"),
            serverPort = o.getInt("serverPort"),
            name = o.optString("name").ifBlank { o.getString("host") },
            serviceUser = o.optString("serviceUser"),
            installedVersion = o.optString("installedVersion"),
            installedAt = o.optLong("installedAt"),
        )
    }
}

/** A VPS address as typed: host or IPv4/IPv6 literal, optionally with an SSH port. */
data class ServerAddress(val host: String, val port: Int = 22) {
    companion object {
        fun parse(input: String, defaultPort: Int = 22): ServerAddress {
            var raw = input.trim().removePrefix("ssh://")
            require(raw.isNotEmpty()) { "Enter the server's IP address or hostname." }
            raw = raw.substringAfter('@')   // "root@1.2.3.4" pasted from a provider's dashboard
            val (host, port) = when {
                raw.startsWith('[') -> {
                    val end = raw.indexOf(']')
                    require(end > 1) { "That IPv6 address is missing its closing ]." }
                    val h = raw.substring(1, end)
                    val p = raw.substring(end + 1).removePrefix(":").ifBlank { null }
                    h to p
                }
                raw.count { it == ':' } > 1 -> raw to null                                  // bare IPv6
                ':' in raw -> raw.substringBefore(':') to raw.substringAfter(':')
                else -> raw to null
            }
            require(host.isNotBlank() && host.none { it.isWhitespace() || it in "/?#\\@\"'" }) {
                "Enter just the IP address or hostname, like 203.0.113.10."
            }
            val portNumber = port?.let { it.toIntOrNull() ?: throw IllegalArgumentException("The port must be a number.") } ?: defaultPort
            require(portNumber in 1..65535) { "The port must be between 1 and 65535." }
            return ServerAddress(host, portNumber)
        }
    }
}
