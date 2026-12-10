# VibeCode server (runs on your VPS)

The phone app bundles these two files as assets and installs them on a Linux VPS over SSH. You never copy them by
hand: in the app you enter the VPS address, SSH user and password, confirm the SSH host-key fingerprint, and it does
the rest.

| File | What it is |
|---|---|
| `payload/vps/install.sh` | Installer/uninstaller the app uploads and runs over SSH. Safe to re-run. |
| `payload/vps/vibecode-server.js` | The server. One file, no npm dependencies, run by the installed Node. |
| `test/server.test.js` | End-to-end tests: real process, sockets and crypto, scripted Claude CLI. |
| `test/fake-claude.js` | Stand-in for the Claude Code CLI (stream-json + control protocol) used by the tests. |
| `test/client.js` | A minimal phone-side client for the tests. |

## What the installer changes

- Logged in as root, it creates a `vibecode` user to run the agents. A
  non-root login with sudo runs them as that login user. Either way it adds a systemd unit named
  `vibecode-server-<service user>`.
- Installs git, curl and ca-certificates from the distro if they're missing.
- Installs Node.js (official build, checksum-verified) into `~/.vibecode-server/node` if there's no Node 18+.
- Installs Claude Code with Anthropic's own installer, for the service user.
- Adds one line to the SSH login user's `~/.ssh/authorized_keys`:
  `command="/bin/false",no-pty,…,permitopen="127.0.0.1:<port>"`. That key can only forward to the server's local
  port, nothing else.

The SSH password is used once, for the install, and is never stored on the phone or the server.

## Security model

- The server listens on `127.0.0.1` only (port 47820, or the next free port up to 47829). The phone reaches it
  through the SSH tunnel above. That tunnel key is generated in the phone's hardware keystore.
- Inside the tunnel every record is AES-256-GCM. Keys come from a fresh P-256 ECDH per connection, through
  HKDF-SHA256 over the handshake transcript.
- The server proves itself with its identity key. The phone pinned that key over SSH at install time.
- The phone proves itself by signing the transcript with its device key. The private key never leaves the
  phone's keystore; the server only holds public keys, in `devices.json`.
- Until a connection presents a valid signature from an enrolled device key, nothing runs: no request is parsed,
  no chat starts, no prompt is sent.
- Release builds of the app refuse to run without a hardware-backed (TEE/StrongBox) keystore. Both keys only sign
  within an hour of the phone being unlocked.

## Updating the server

Bump `const VERSION` in `vibecode-server.js`. When the app connects to an older server with no chat running, it
sends the bundled script over the encrypted channel. The server checks the SHA-256 and runs `node --check`, then
swaps the file and restarts (systemd restarts it on exit 75). The Server screen also has an
"Update server to vX" button.

A server must already contain the self-update fix from 1.0.1 to accept an update. Builds before 1.0.1 checked a
`.js.new` temp file, and modern Node refuses to `--check` that extension, so they reject every update. Re-run setup
from the phone to reinstall those.

## Tests

```
node --test --test-concurrency=1 server/test/server.test.js
```

The suite runs on Windows and Linux. The Android project's `ServerInteropTest` runs the Kotlin client against this
server. `SshInstallIntegrationTest` installs over real SSH when `VIBECODE_TEST_SSH=user:password@host:port` is set;
run it with `gradlew :app:testDebugUnitTest --rerun`, because the env var isn't a Gradle input.
