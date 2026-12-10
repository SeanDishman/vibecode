#!/bin/bash
# VibeCode server installer. The phone app uploads this next to vibecode-server.js over SSH and runs it.
#
#   bash install.sh --device-key <base64 SPKI> --device-name <name> --ssh-key "<authorized_keys key>" [--sudo-stdin]
#   bash install.sh --uninstall [--sudo-stdin]
#
# Progress goes to stdout as "::step <id> <text>" lines, a failure as "::error <text>", and the outcome as one
# "::result <json>" line, so the app can show live progress without parsing anything else. Safe to re-run: it keeps
# the server's identity key (other phones have it pinned), the chats, and every project.
#
# What it changes on the machine, and nothing else:
#   - as root: a "vibecode" user to run the agents, and a systemd unit
#   - git/curl/ca-certificates from the distro if they are missing
#   - Node.js (official build, checksum-verified) inside ~/.vibecode-server/node if no Node >= 18 is installed
#   - Claude Code via Anthropic's own installer, for the service user
#   - one line in the login user's ~/.ssh/authorized_keys that only allows forwarding to the server's local port
set -u
umask 077

STEP=""
step() { STEP="$1"; shift; echo "::step $STEP $*"; }
info() { echo "  $*"; }
warn() { echo "::warn $*"; }
die() { echo "::error ${STEP:+[$STEP] }$*"; exit 1; }
trap 'rc=$?; [ $rc -ne 0 ] && [ $rc -ne 1 ] && echo "::error ${STEP:+[$STEP] }failed (exit $rc) near line $LINENO"' EXIT

DEVICE_KEY=""; DEVICE_NAME="Phone"; SSH_KEY=""; SUDO_STDIN=0; UNINSTALL=0; PORT=""; SERVER_NAME=""
while [ $# -gt 0 ]; do
  case "$1" in
    --device-key) DEVICE_KEY="$2"; shift 2 ;;
    --device-name) DEVICE_NAME="$2"; shift 2 ;;
    --ssh-key) SSH_KEY="$2"; shift 2 ;;
    --port) PORT="$2"; shift 2 ;;
    --name) SERVER_NAME="$2"; shift 2 ;;
    --sudo-stdin) SUDO_STDIN=1; shift ;;
    --uninstall) UNINSTALL=1; shift ;;
    *) die "unknown option $1" ;;
  esac
done

HERE="$(cd "$(dirname "$0")" && pwd)"
SUDO_PASS=""
if [ "$SUDO_STDIN" = 1 ]; then IFS= read -r SUDO_PASS || true; fi

LOGIN_USER="$(id -un)"
LOGIN_HOME="$HOME"
IS_ROOT=0; [ "$(id -u)" = 0 ] && IS_ROOT=1

# ---------------------------------------------------------------------------------------------------------------
step detect "Looking at this server"
OS="$(uname -s)"; ARCH="$(uname -m)"
[ "$OS" = Linux ] || die "This installer supports Linux servers only (found $OS)."
DISTRO="$( (. /etc/os-release 2>/dev/null && echo "${PRETTY_NAME:-$ID}") || echo Linux)"
info "$DISTRO, $ARCH, logged in as $LOGIN_USER"
HAS_SYSTEMD=0; [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1 && HAS_SYSTEMD=1
MUSL=0; { ldd --version 2>&1 | grep -qi musl || [ -f /lib/libc.musl-x86_64.so.1 ] || [ -f /lib/libc.musl-aarch64.so.1 ]; } && MUSL=1

CAN_ROOT=0
as_root() {
  if [ "$IS_ROOT" = 1 ]; then "$@"
  elif [ -n "$SUDO_PASS" ]; then printf '%s\n' "$SUDO_PASS" | sudo -S -p '' "$@"
  else sudo -n "$@"
  fi
}
if [ "$IS_ROOT" = 1 ]; then CAN_ROOT=1
elif command -v sudo >/dev/null 2>&1; then
  if [ -n "$SUDO_PASS" ] && printf '%s\n' "$SUDO_PASS" | sudo -S -p '' true 2>/dev/null; then CAN_ROOT=1
  elif sudo -n true 2>/dev/null; then CAN_ROOT=1
  fi
fi
[ "$CAN_ROOT" = 1 ] && info "administrator access: yes" || info "administrator access: no (installing for $LOGIN_USER only)"

# Which account runs the server and the agents, and the systemd unit that belongs to it (one per account, so two
# people's installs on one machine never overwrite each other).
if [ "$IS_ROOT" = 1 ]; then SVC_USER=vibecode; else SVC_USER="$LOGIN_USER"; fi
UNIT="vibecode-server-$SVC_USER"

as_svc() {
  # Runs a command line as the service user, with that user's own HOME (runuser alone would keep root's, and every
  # ~ below would then point into /root).
  if [ "$(id -un)" = "$SVC_USER" ]; then bash -c "cd \"\$HOME\" && $1"; return; fi
  local h; h="$(getent passwd "$SVC_USER" | cut -d: -f6)"
  if command -v runuser >/dev/null 2>&1; then
    runuser -u "$SVC_USER" -- env HOME="$h" USER="$SVC_USER" LOGNAME="$SVC_USER" bash -c "cd \"\$HOME\" && $1"
  else
    su -s /bin/bash "$SVC_USER" -c "export HOME='$h' USER='$SVC_USER' LOGNAME='$SVC_USER'; cd \"\$HOME\" && $1"
  fi
}

# ---------------------------------------------------------------------------------------------------------------
if [ "$UNINSTALL" = 1 ]; then
  step uninstall "Removing the VibeCode server (your projects stay)"
  if id "$SVC_USER" >/dev/null 2>&1; then SVC_HOME="$(getent passwd "$SVC_USER" | cut -d: -f6)"; else SVC_HOME="$LOGIN_HOME"; fi
  if [ "$CAN_ROOT" = 1 ] && [ -f /etc/systemd/system/$UNIT.service ]; then
    as_root systemctl disable --now "$UNIT" >/dev/null 2>&1 || true
    as_root rm -f /etc/systemd/system/$UNIT.service
    as_root systemctl daemon-reload >/dev/null 2>&1 || true
  fi
  as_svc 'systemctl --user disable --now vibecode-server >/dev/null 2>&1; rm -f ~/.config/systemd/user/vibecode-server.service; (crontab -l 2>/dev/null | grep -v "vibecode-server.js") | crontab - 2>/dev/null; pkill -f "vibecode-server.js serve" 2>/dev/null; true' || true
  as_svc 'rm -rf ~/.vibecode-server' || true
  if [ -f "$LOGIN_HOME/.ssh/authorized_keys" ]; then
    grep -v 'vibecode-phone' "$LOGIN_HOME/.ssh/authorized_keys" > "$LOGIN_HOME/.ssh/authorized_keys.vc" || true
    cat "$LOGIN_HOME/.ssh/authorized_keys.vc" > "$LOGIN_HOME/.ssh/authorized_keys"; rm -f "$LOGIN_HOME/.ssh/authorized_keys.vc"
  fi
  echo "::result {\"ok\":true,\"uninstalled\":true}"
  trap - EXIT
  exit 0
fi

[ -n "$DEVICE_KEY" ] || die "missing --device-key"
[ -n "$SSH_KEY" ] || die "missing --ssh-key"
echo "$DEVICE_KEY" | grep -Eq '^[A-Za-z0-9+/=]{80,200}$' || die "the device key is malformed"
echo "$SSH_KEY" | grep -Eq '^ecdsa-sha2-nistp256 [A-Za-z0-9+/=]{100,200}$' || die "the SSH key is malformed"
DEVICE_NAME="$(printf '%s' "$DEVICE_NAME" | tr -cd 'A-Za-z0-9 ._()-' | cut -c1-60)"
[ -f "$HERE/vibecode-server.js" ] || die "vibecode-server.js was not uploaded next to the installer"

# ---------------------------------------------------------------------------------------------------------------
step packages "Checking system tools"
need=""
command -v curl >/dev/null 2>&1 || command -v wget >/dev/null 2>&1 || need="$need curl"
command -v git >/dev/null 2>&1 || need="$need git"
command -v tar >/dev/null 2>&1 || need="$need tar"
[ -d /etc/ssl/certs ] || need="$need ca-certificates"
if [ -n "$need" ]; then
  [ "$CAN_ROOT" = 1 ] || die "Missing tools:$need. Ask the server's administrator to install them, or log in as root."
  info "installing:$need"
  if command -v apt-get >/dev/null 2>&1; then
    # Fresh cloud images run unattended-upgrades at boot; wait for its dpkg lock instead of failing on it.
    as_root env DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 update -qq || warn "apt-get update failed"
    as_root env DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -qq $need ca-certificates || die "apt-get could not install:$need"
  elif command -v dnf >/dev/null 2>&1; then as_root dnf install -y -q $need ca-certificates || die "dnf could not install:$need"
  elif command -v yum >/dev/null 2>&1; then as_root yum install -y -q $need ca-certificates || die "yum could not install:$need"
  elif command -v apk >/dev/null 2>&1; then as_root apk add --no-cache $need ca-certificates bash || die "apk could not install:$need"
  elif command -v pacman >/dev/null 2>&1; then as_root pacman -Sy --noconfirm $need ca-certificates || die "pacman could not install:$need"
  elif command -v zypper >/dev/null 2>&1; then as_root zypper -n install $need ca-certificates || die "zypper could not install:$need"
  else die "No supported package manager to install:$need"
  fi
fi
fetch() { if command -v curl >/dev/null 2>&1; then curl -fsSL --retry 3 "$1"; else wget -qO- "$1"; fi; }
fetch_to() { if command -v curl >/dev/null 2>&1; then curl -fsSL --retry 3 -o "$2" "$1"; else wget -qO "$2" "$1"; fi; }

# ---------------------------------------------------------------------------------------------------------------
step user "Preparing the account that runs your agents"
if [ "$IS_ROOT" = 1 ]; then
  if ! id "$SVC_USER" >/dev/null 2>&1; then
    if command -v useradd >/dev/null 2>&1; then useradd -m -s /bin/bash "$SVC_USER" || die "could not create the $SVC_USER user"
    else adduser -D -s /bin/bash "$SVC_USER" || die "could not create the $SVC_USER user"
    fi
    info "created user $SVC_USER (Claude Code will not run its agents as root)"
  else info "using existing user $SVC_USER"
  fi
fi
SVC_HOME="$(getent passwd "$SVC_USER" 2>/dev/null | cut -d: -f6)"; [ -n "$SVC_HOME" ] || SVC_HOME="$LOGIN_HOME"
DATA="$SVC_HOME/.vibecode-server"
as_svc "mkdir -p ~/.vibecode-server ~/projects && chmod 700 ~/.vibecode-server" || die "cannot create $DATA"

# ---------------------------------------------------------------------------------------------------------------
step node "Installing Node.js"
NODE=""
node_ok() { [ -x "$1" ] && v="$("$1" -p 'process.versions.node.split(".")[0]' 2>/dev/null)" && [ "${v:-0}" -ge 18 ]; }
for c in "$DATA/node/bin/node" /usr/local/bin/node /usr/bin/node "$(command -v node 2>/dev/null || true)"; do
  if [ -n "$c" ] && node_ok "$c"; then NODE="$c"; break; fi
done
if [ -n "$NODE" ]; then info "found Node $("$NODE" -v) at $NODE"
else
  case "$ARCH" in x86_64|amd64) NA=x64 ;; aarch64|arm64) NA=arm64 ;; armv7l) NA=armv7l ;; *) die "No Node.js build for $ARCH" ;; esac
  [ "$MUSL" = 1 ] && NA="$NA-musl"
  # Current Node builds link libatomic, which minimal cloud images leave out. Add it when we can.
  if [ "$CAN_ROOT" = 1 ] && ! { ldconfig -p 2>/dev/null | grep -q 'libatomic.so.1'; } && [ ! -e /usr/lib/x86_64-linux-gnu/libatomic.so.1 ]; then
    info "adding libatomic (needed by current Node.js builds)"
    if command -v apt-get >/dev/null 2>&1; then as_root env DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -qq libatomic1 >/dev/null 2>&1 \
      || { as_root env DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 update -qq >/dev/null 2>&1; as_root env DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -qq libatomic1 >/dev/null 2>&1; } || true
    elif command -v dnf >/dev/null 2>&1; then as_root dnf install -y -q libatomic >/dev/null 2>&1 || true
    elif command -v yum >/dev/null 2>&1; then as_root yum install -y -q libatomic >/dev/null 2>&1 || true
    elif command -v apk >/dev/null 2>&1; then as_root apk add --no-cache libatomic libstdc++ >/dev/null 2>&1 || true
    elif command -v zypper >/dev/null 2>&1; then as_root zypper -n install libatomic1 >/dev/null 2>&1 || true
    fi
  fi
  INDEX="$(fetch https://nodejs.org/dist/index.json)" || die "cannot reach nodejs.org"
  # Newest build of each LTS line for this machine, newest line first. If a build will not run here (an old glibc,
  # a library we could not add), the next older line is tried instead of giving up.
  CANDIDATES="$(printf '%s\n' "$INDEX" | grep '"lts":"' | grep "\"linux-$NA\"" | sed 's/.*"version":"\(v[0-9.]*\)".*/\1/' \
    | awk -F. '!seen[$1]++' | head -4)"
  [ -n "$CANDIDATES" ] || die "nodejs.org lists no LTS build for linux-$NA"
  TMP="$(mktemp -d)"; chmod 755 "$TMP"
  for VER in $CANDIDATES; do
    TARBALL="node-$VER-linux-$NA.tar.gz"
    info "downloading $TARBALL"
    fetch_to "https://nodejs.org/dist/$VER/$TARBALL" "$TMP/$TARBALL" || { warn "download of $VER failed"; continue; }
    fetch_to "https://nodejs.org/dist/$VER/SHASUMS256.txt" "$TMP/SHASUMS256.txt" || { warn "checksum download for $VER failed"; continue; }
    WANT="$(grep " $TARBALL\$" "$TMP/SHASUMS256.txt" | cut -d' ' -f1)"
    GOT="$(sha256sum "$TMP/$TARBALL" | cut -d' ' -f1)"
    [ -n "$WANT" ] && [ "$WANT" = "$GOT" ] || die "Node.js $VER checksum did not match - not installing it"
    chmod 644 "$TMP/$TARBALL"
    as_svc "rm -rf ~/.vibecode-server/node && mkdir -p ~/.vibecode-server/node && tar -xzf '$TMP/$TARBALL' -C ~/.vibecode-server/node --strip-components=1" || die "could not unpack Node.js"
    rm -f "$TMP/$TARBALL"
    if node_ok "$DATA/node/bin/node"; then NODE="$DATA/node/bin/node"; break; fi
    warn "Node $VER does not run here ($("$DATA/node/bin/node" -v 2>&1 | head -1)); trying an older line"
  done
  rm -rf "$TMP"
  [ -n "$NODE" ] || die "no Node.js build runs on this server"
  info "installed Node $("$NODE" -v)"
fi
NODE_BIN="$(dirname "$NODE")"

# ---------------------------------------------------------------------------------------------------------------
step claude "Installing Claude Code"
CLAUDE="$SVC_HOME/.local/bin/claude"
if [ -x "$CLAUDE" ]; then info "Claude Code $(as_svc "~/.local/bin/claude --version" 2>/dev/null | head -1) is already installed"
else
  MEM_KB="$(awk '/MemAvailable/ {print $2}' /proc/meminfo 2>/dev/null || echo 0)"
  [ "${MEM_KB:-0}" -gt 0 ] && [ "$MEM_KB" -lt 400000 ] && warn "only $((MEM_KB / 1024)) MB of free memory; Claude Code needs about 512 MB to install"
  if as_svc "curl -fsSL https://claude.ai/install.sh -o ~/.vibecode-server/claude-install.sh && bash ~/.vibecode-server/claude-install.sh </dev/null" 2>&1 | grep -v '^\s*$' | sed 's/^/  /' | tail -n 12; then :; fi
  as_svc "rm -f ~/.vibecode-server/claude-install.sh" || true
  if [ ! -x "$CLAUDE" ]; then
    info "the native installer did not finish; trying npm instead"
    as_svc "PATH='$NODE_BIN':\$PATH npm install -g --prefix ~/.vibecode-server/npm @anthropic-ai/claude-code >/dev/null 2>&1" || true
    if [ -x "$DATA/npm/bin/claude" ]; then as_svc "mkdir -p ~/.local/bin && ln -sf ~/.vibecode-server/npm/bin/claude ~/.local/bin/claude"; fi
  fi
  [ -x "$CLAUDE" ] || die "Claude Code could not be installed. Check that this server can reach claude.ai."
  info "installed $(as_svc "~/.local/bin/claude --version" 2>/dev/null | head -1)"
fi
CLAUDE_VERSION="$(as_svc "~/.local/bin/claude --version" 2>/dev/null | head -1 | cut -d' ' -f1)"

# ---------------------------------------------------------------------------------------------------------------
step server "Installing the VibeCode server"
install -m 0644 "$HERE/vibecode-server.js" /tmp/vibecode-server.$$.js 2>/dev/null || cp "$HERE/vibecode-server.js" /tmp/vibecode-server.$$.js
chmod 644 /tmp/vibecode-server.$$.js
as_svc "cp /tmp/vibecode-server.$$.js ~/.vibecode-server/vibecode-server.js && chmod 700 ~/.vibecode-server/vibecode-server.js" || die "could not install the server script"
rm -f /tmp/vibecode-server.$$.js
"$NODE" --check "$DATA/vibecode-server.js" 2>/dev/null || as_svc "'$NODE' --check ~/.vibecode-server/vibecode-server.js" || die "the server script does not run on Node $("$NODE" -v)"

FIRST_INSTALL=0; as_svc "test -f ~/.vibecode-server/config.json" || FIRST_INSTALL=1
if [ "$FIRST_INSTALL" = 1 ] && [ -z "$PORT" ]; then
  # A free port in the private range; 47820 unless something already sits there.
  for p in 47820 47821 47822 47823 47824 47825 47826 47827 47828 47829; do
    if ! "$NODE" -e "const s=require('net').connect($p,'127.0.0.1');s.on('connect',()=>process.exit(0));s.on('error',()=>process.exit(1))" 2>/dev/null; then PORT=$p; break; fi
  done
  [ -n "$PORT" ] || die "no free local port between 47820 and 47829"
fi
INIT_ARGS="init --workspace ~/projects"
[ -n "$PORT" ] && INIT_ARGS="$INIT_ARGS --port $PORT"
[ -n "$SERVER_NAME" ] && INIT_ARGS="$INIT_ARGS --name '$(printf '%s' "$SERVER_NAME" | tr -cd 'A-Za-z0-9 ._-')'"
INFO="$(as_svc "'$NODE' ~/.vibecode-server/vibecode-server.js $INIT_ARGS")" || die "the server could not initialise"
PORT="$(printf '%s' "$INFO" | sed -n 's/.*"port":\([0-9]*\).*/\1/p')"
SERVER_KEY="$(printf '%s' "$INFO" | sed -n 's/.*"serverKey":"\([^"]*\)".*/\1/p')"
[ -n "$PORT" ] && [ -n "$SERVER_KEY" ] || die "the server did not report its key"
as_svc "'$NODE' ~/.vibecode-server/vibecode-server.js add-device --key '$DEVICE_KEY' --name '$DEVICE_NAME'" >/dev/null || die "could not register this phone"
info "registered this phone's public key (its private key never leaves the phone)"

# ---------------------------------------------------------------------------------------------------------------
step ssh "Authorising the phone's tunnel key"
mkdir -p "$LOGIN_HOME/.ssh" && chmod 700 "$LOGIN_HOME/.ssh"
AK="$LOGIN_HOME/.ssh/authorized_keys"
touch "$AK" && chmod 600 "$AK"
KEY_BODY="$(printf '%s' "$SSH_KEY" | cut -d' ' -f2)"
# The key can open one thing: a tunnel to the server's own port on this machine. No shell, no commands, no PTY.
# Tagged with the device key's fingerprint, so removing the phone on the server can remove this line too.
DEV_FP="$(printf '%s' "$DEVICE_KEY" | base64 -d 2>/dev/null | sha256sum | cut -c1-16)"
LINE="command=\"/bin/false\",no-agent-forwarding,no-X11-forwarding,no-pty,permitopen=\"127.0.0.1:$PORT\" $SSH_KEY vibecode-phone:$(printf '%s' "$DEVICE_NAME" | tr ' ' '_'):$DEV_FP"
{ grep -vF "$KEY_BODY" "$AK" || true; echo "$LINE"; } > "$AK.vc" && cat "$AK.vc" > "$AK" && rm -f "$AK.vc"
FORWARDING="unknown"
if [ "$CAN_ROOT" = 1 ] && command -v sshd >/dev/null 2>&1; then
  FORWARDING="$(as_root sshd -T 2>/dev/null | awk 'tolower($1)=="allowtcpforwarding"{print $2}' | head -1)"
  [ -n "$FORWARDING" ] || FORWARDING="unknown"
fi
case "$FORWARDING" in no|remote) warn "this server's SSH has AllowTcpForwarding $FORWARDING, which blocks the phone's tunnel" ;; esac

# ---------------------------------------------------------------------------------------------------------------
step service "Starting the server"
SERVICE=""
EXEC="$NODE $DATA/vibecode-server.js serve"
SVC_PATH="$SVC_HOME/.local/bin:$NODE_BIN:/usr/local/bin:/usr/bin:/bin"
if [ "$HAS_SYSTEMD" = 1 ] && [ "$CAN_ROOT" = 1 ]; then
  UNIT_TEXT="[Unit]
Description=VibeCode server (phone access to Claude Code)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=$SVC_USER
WorkingDirectory=$SVC_HOME
Environment=HOME=$SVC_HOME
Environment=PATH=$SVC_PATH
ExecStart=$EXEC
Restart=always
RestartSec=2
TimeoutStopSec=15

[Install]
WantedBy=multi-user.target"
  printf '%s\n' "$UNIT_TEXT" > /tmp/vibecode-server.service.$$
  chmod 644 /tmp/vibecode-server.service.$$
  as_root install -m 0644 /tmp/vibecode-server.service.$$ /etc/systemd/system/$UNIT.service || die "could not write the systemd unit"
  rm -f /tmp/vibecode-server.service.$$
  as_root systemctl daemon-reload || die "systemctl daemon-reload failed"
  as_root systemctl enable "$UNIT" >/dev/null 2>&1 || warn "could not enable the service at boot"
  as_root systemctl restart "$UNIT" || die "the service would not start: $(as_root journalctl -u "$UNIT" -n 5 --no-pager 2>/dev/null | tail -3)"
  SERVICE="systemd"
elif [ "$HAS_SYSTEMD" = 1 ] && as_svc "systemctl --user show-environment >/dev/null 2>&1"; then
  as_svc "mkdir -p ~/.config/systemd/user && cat > ~/.config/systemd/user/vibecode-server.service <<'UNIT'
[Unit]
Description=VibeCode server (phone access to Claude Code)

[Service]
Environment=PATH=$SVC_PATH
ExecStart=$EXEC
Restart=always
RestartSec=2

[Install]
WantedBy=default.target
UNIT
systemctl --user daemon-reload && systemctl --user enable vibecode-server >/dev/null 2>&1; systemctl --user restart vibecode-server" || die "the user service would not start"
  if loginctl enable-linger "$SVC_USER" >/dev/null 2>&1; then SERVICE="systemd-user"
  else SERVICE="systemd-user-nolinger"; warn "could not enable lingering: the server stops when $SVC_USER has no SSH session open"
  fi
else
  DETACH="nohup"; command -v setsid >/dev/null 2>&1 && DETACH="setsid nohup"
  as_svc "pkill -f 'vibecode-server.js serve' 2>/dev/null; sleep 1; $DETACH env PATH='$SVC_PATH' $EXEC >/dev/null 2>&1 < /dev/null &" || die "could not start the server"
  if as_svc "command -v crontab >/dev/null 2>&1"; then
    as_svc "(crontab -l 2>/dev/null | grep -v 'vibecode-server.js'; echo '@reboot env PATH=$SVC_PATH $EXEC >/dev/null 2>&1') | crontab -" && SERVICE="cron" || SERVICE="manual"
  else SERVICE="manual"; warn "no systemd or cron: the server will not restart after a reboot"
  fi
fi

# Wait until it actually answers on its port.
up=0
for i in $(seq 1 30); do
  if "$NODE" -e "const s=require('net').connect($PORT,'127.0.0.1');s.on('connect',()=>process.exit(0));s.on('error',()=>process.exit(1))" 2>/dev/null; then up=1; break; fi
  sleep 1
done
[ "$up" = 1 ] || die "the server did not start listening on port $PORT"
info "listening on 127.0.0.1:$PORT ($SERVICE)"

VERSION="$("$NODE" "$DATA/vibecode-server.js" version 2>/dev/null || echo unknown)"
HOSTNAME_="$(hostname 2>/dev/null || echo server)"
echo "::result {\"ok\":true,\"port\":$PORT,\"serverKey\":\"$SERVER_KEY\",\"serviceUser\":\"$SVC_USER\",\"sshUser\":\"$LOGIN_USER\",\"version\":\"$VERSION\",\"node\":\"$("$NODE" -v)\",\"claude\":\"$CLAUDE_VERSION\",\"service\":\"$SERVICE\",\"forwarding\":\"$FORWARDING\",\"hostname\":\"$HOSTNAME_\",\"distro\":\"$(printf '%s' "$DISTRO" | tr -d '"\\')\",\"firstInstall\":$( [ "$FIRST_INSTALL" = 1 ] && echo true || echo false )}"
trap - EXIT
exit 0
