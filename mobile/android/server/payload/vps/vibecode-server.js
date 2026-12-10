#!/usr/bin/env node
/*
 * VibeCode server - runs on your VPS and lets the VibeCode phone app drive Claude Code there.
 *
 * Security model, in one place:
 *   - The server listens on 127.0.0.1 only. The phone reaches it through an SSH tunnel whose key lives in the
 *     phone's hardware keystore and is pinned in authorized_keys to "forward to this port, nothing else".
 *   - Inside the tunnel every byte is AES-256-GCM. Each connection does a fresh P-256 ECDH, keys come from
 *     HKDF-SHA256 over the whole handshake transcript, and each direction has its own key and nonce counter.
 *   - The server proves itself with its identity key (the phone pinned the public half over SSH at install time).
 *   - The phone proves itself by signing the transcript with its device key. The private half never leaves the
 *     phone's keystore; this server only ever holds public keys, in devices.json.
 *   - Until a connection has presented a valid signature from an enrolled device key, NOTHING is executed: no
 *     request is parsed, no chat is started, no prompt is sent. A failed proof closes the socket.
 *
 * No npm dependencies on purpose: it is uploaded as this one file and run with whatever Node is installed.
 */
'use strict';

const crypto = require('crypto');
const net = require('net');
const fs = require('fs');
const fsp = require('fs/promises');
const path = require('path');
const os = require('os');
const { spawn, execFile } = require('child_process');
const readline = require('readline');

const VERSION = '1.0.2';
const PROTOCOL = 'VIBECODE-VPS/1';
const MAGIC = Buffer.from(PROTOCOL + '\n', 'ascii');            // 15 bytes, both hellos start with it
const SERVER_SIG_CONTEXT = Buffer.from(PROTOCOL + ' server auth\0', 'ascii');
const CLIENT_SIG_CONTEXT = Buffer.from(PROTOCOL + ' client auth\0', 'ascii');
const KEY_C2S = Buffer.from(PROTOCOL + ' c2s', 'ascii');
const KEY_S2C = Buffer.from(PROTOCOL + ' s2c', 'ascii');
const MAX_KEY_BYTES = 200;
const MAX_RECORD = 48 * 1024 * 1024;                              // ciphertext + tag
const HANDSHAKE_TIMEOUT_MS = 10_000;
const IDLE_TIMEOUT_MS = 120_000;
const MAX_UNAUTHENTICATED = 16;
const DEFAULT_PORT = 47820;
const TAIL_LIMIT = 300;                                           // transcript rows a phone sees
const STORE_LIMIT = 1500;                                         // rows kept on disk per chat
const CHANGE_LOG = 512;
const TEXT_CAP = 24_000;
const RESULT_CAP = 2_000;
const IDLE_SLEEP_MS = 15 * 60_000;                                // idle Claude processes are stopped, then resumed
const POLL_MAX_S = 30;

// ---------------------------------------------------------------------------------------------------------------
// arguments and paths
// ---------------------------------------------------------------------------------------------------------------

function parseArgs(argv) {
  const out = { _: [] };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a.startsWith('--')) {
      const eq = a.indexOf('=');
      if (eq > 0) out[a.slice(2, eq)] = a.slice(eq + 1);
      else if (i + 1 < argv.length && !argv[i + 1].startsWith('--')) out[a.slice(2)] = argv[++i];
      else out[a.slice(2)] = true;
    } else out._.push(a);
  }
  return out;
}

const ARGS = parseArgs(process.argv.slice(2));
const DATA = path.resolve(String(ARGS.data || process.env.VIBECODE_DATA || path.join(os.homedir(), '.vibecode-server')));
const P = {
  config: path.join(DATA, 'config.json'),
  identity: path.join(DATA, 'identity.pem'),
  devices: path.join(DATA, 'devices.json'),
  secrets: path.join(DATA, 'secrets.json'),
  chats: path.join(DATA, 'chats'),
  log: path.join(DATA, 'server.log'),
  script: path.join(DATA, 'vibecode-server.js'),
};

function readJson(file, fallback) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return fallback; }
}

/** Atomic and private: written to a temp file with 0600, fsynced, then renamed over the target. */
function writeJson(file, value) {
  const tmp = `${file}.${process.pid}.${crypto.randomBytes(4).toString('hex')}.tmp`;
  const fd = fs.openSync(tmp, 'w', 0o600);
  try {
    fs.writeSync(fd, JSON.stringify(value, null, 2));
    fs.fsyncSync(fd);
  } finally { fs.closeSync(fd); }
  fs.renameSync(tmp, file);
}

function ensureDir(dir) { fs.mkdirSync(dir, { recursive: true, mode: 0o700 }); }

// ---------------------------------------------------------------------------------------------------------------
// logging - connection and lifecycle events only. Never prompts, transcripts, tokens or keys.
// ---------------------------------------------------------------------------------------------------------------

const DEBUG = !!(ARGS.verbose || process.env.VIBECODE_VERBOSE);

function log(level, message) {
  const line = `${new Date().toISOString()} ${level} ${message}\n`;
  try {
    ensureDir(DATA);
    try {
      const size = fs.statSync(P.log).size;
      if (size > 5 * 1024 * 1024) fs.renameSync(P.log, P.log + '.1');
    } catch { /* no log yet */ }
    fs.appendFileSync(P.log, line, { mode: 0o600 });
  } catch { /* logging must never take the server down */ }
  if (ARGS.verbose || process.env.VIBECODE_VERBOSE) process.stderr.write(line);
}

// ---------------------------------------------------------------------------------------------------------------
// identity, devices, secrets
// ---------------------------------------------------------------------------------------------------------------

function spkiOf(keyObject) { return keyObject.export({ type: 'spki', format: 'der' }); }
function sha256(...parts) { const h = crypto.createHash('sha256'); for (const p of parts) h.update(p); return h.digest(); }
function fingerprint(spki) { return sha256(spki).toString('hex'); }

function loadOrCreateIdentity() {
  ensureDir(DATA);
  if (fs.existsSync(P.identity)) {
    const privateKey = crypto.createPrivateKey(fs.readFileSync(P.identity));
    return { privateKey, publicKey: crypto.createPublicKey(privateKey) };
  }
  const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  fs.writeFileSync(P.identity, privateKey.export({ type: 'pkcs8', format: 'pem' }), { mode: 0o600 });
  return { privateKey, publicKey };
}

/** Parses and validates a P-256 SPKI public key, or throws. */
function p256(spki) {
  if (!Buffer.isBuffer(spki) || spki.length === 0 || spki.length > MAX_KEY_BYTES) throw new Error('bad key length');
  const key = crypto.createPublicKey({ key: spki, format: 'der', type: 'spki' });
  if (key.asymmetricKeyType !== 'ec' || key.asymmetricKeyDetails?.namedCurve !== 'prime256v1') throw new Error('P-256 required');
  return key;
}

function loadDevices() {
  const list = readJson(P.devices, { devices: [] }).devices;
  return Array.isArray(list) ? list.filter(d => d && typeof d.key === 'string') : [];
}

function saveDevices(devices) { writeJson(P.devices, { devices }); }

function addDevice(keyB64, name) {
  const spki = Buffer.from(String(keyB64), 'base64');
  p256(spki);
  const fp = fingerprint(spki);
  const devices = loadDevices().filter(d => fingerprint(Buffer.from(d.key, 'base64')) !== fp);
  devices.push({ key: spki.toString('base64'), name: String(name || 'Phone').slice(0, 80), added: new Date().toISOString() });
  saveDevices(devices);
  return fp;
}

function loadSecrets() { return readJson(P.secrets, {}); }
function saveSecrets(s) { writeJson(P.secrets, s); }

function loadConfig() {
  const c = readJson(P.config, {});
  return {
    port: Number(c.port) || DEFAULT_PORT,
    host: typeof c.host === 'string' ? c.host : '127.0.0.1',
    workspace: c.workspace || path.join(os.homedir(), 'projects'),
    name: c.name || os.hostname(),
    defaultMode: MODES.includes(c.defaultMode) ? c.defaultMode : 'default',
  };
}

// ---------------------------------------------------------------------------------------------------------------
// the encrypted channel
// ---------------------------------------------------------------------------------------------------------------

function u16(n) { const b = Buffer.alloc(2); b.writeUInt16BE(n); return b; }
function nonce(seq) { const n = Buffer.alloc(12); n.writeBigUInt64BE(seq, 4); return n; }

/** Splits a TCP byte stream into the handshake hello and then length-prefixed records. */
class Reader {
  constructor() { this.buf = Buffer.alloc(0); }
  push(chunk) { this.buf = this.buf.length ? Buffer.concat([this.buf, chunk]) : chunk; }
  /** ClientHello: MAGIC | u16 len | ephemeral SPKI | 32 random. Returns null until complete. */
  hello() {
    if (this.buf.length < MAGIC.length + 2) return null;
    if (!this.buf.subarray(0, MAGIC.length).equals(MAGIC)) throw new Error('not a VibeCode client');
    const len = this.buf.readUInt16BE(MAGIC.length);
    if (len === 0 || len > MAX_KEY_BYTES) throw new Error('bad hello');
    const total = MAGIC.length + 2 + len + 32;
    if (this.buf.length < total) return null;
    const raw = this.buf.subarray(0, total);
    this.buf = this.buf.subarray(total);
    return { raw: Buffer.from(raw), eph: Buffer.from(raw.subarray(MAGIC.length + 2, MAGIC.length + 2 + len)) };
  }
  record() {
    if (this.buf.length < 4) return null;
    const len = this.buf.readUInt32BE(0);
    if (len < 17 || len > MAX_RECORD) throw new Error('bad record length');
    if (this.buf.length < 4 + len) return null;
    const header = Buffer.from(this.buf.subarray(0, 4));
    const body = Buffer.from(this.buf.subarray(4, 4 + len));
    this.buf = this.buf.subarray(4 + len);
    return { header, body };
  }
}

class Cipher {
  constructor(sendKey, recvKey) { this.sendKey = sendKey; this.recvKey = recvKey; this.sendSeq = 0n; this.recvSeq = 0n; }
  seal(plain) {
    const header = Buffer.alloc(4);
    header.writeUInt32BE(plain.length + 16);
    const c = crypto.createCipheriv('aes-256-gcm', this.sendKey, nonce(this.sendSeq++));
    c.setAAD(header);
    const body = Buffer.concat([c.update(plain), c.final(), c.getAuthTag()]);
    return Buffer.concat([header, body]);
  }
  open(header, body) {
    const d = crypto.createDecipheriv('aes-256-gcm', this.recvKey, nonce(this.recvSeq++));
    d.setAAD(header);
    d.setAuthTag(body.subarray(body.length - 16));
    return Buffer.concat([d.update(body.subarray(0, body.length - 16)), d.final()]);
  }
}

/**
 * Server half of the handshake. Pure function of its inputs so the test suite can drive it without sockets.
 * Returns the bytes to send back plus everything needed to continue.
 */
function serverHandshake(clientHelloRaw, clientEph, identity) {
  const clientKey = p256(clientEph);
  const eph = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const ephSpki = spkiOf(eph.publicKey);
  const random = crypto.randomBytes(32);
  const idSpki = spkiOf(identity.publicKey);
  const sh0 = Buffer.concat([MAGIC, u16(ephSpki.length), ephSpki, random, u16(idSpki.length), idSpki]);
  const sig = crypto.sign('sha256', Buffer.concat([SERVER_SIG_CONTEXT, clientHelloRaw, sh0]), identity.privateKey);
  const hello = Buffer.concat([sh0, u16(sig.length), sig]);
  const th = sha256(clientHelloRaw, hello);
  const shared = crypto.diffieHellman({ privateKey: eph.privateKey, publicKey: clientKey });
  const c2s = Buffer.from(crypto.hkdfSync('sha256', shared, th, KEY_C2S, 32));
  const s2c = Buffer.from(crypto.hkdfSync('sha256', shared, th, KEY_S2C, 32));
  shared.fill(0);
  return { hello, th, cipher: new Cipher(s2c, c2s) };
}

/** Checks the client's proof. Returns the matching enrolled device, or null. */
function verifyClient(auth, th, devices) {
  if (!auth || auth.t !== 'hello' || typeof auth.device !== 'string' || typeof auth.sig !== 'string') return null;
  let spki;
  try { spki = Buffer.from(auth.device, 'base64'); p256(spki); } catch { return null; }
  const fp = fingerprint(spki);
  const device = devices.find(d => { try { return fingerprint(Buffer.from(d.key, 'base64')) === fp; } catch { return false; } });
  if (!device) return null;
  let ok = false;
  try {
    ok = crypto.verify('sha256', Buffer.concat([CLIENT_SIG_CONTEXT, th]), p256(spki), Buffer.from(auth.sig, 'base64'));
  } catch { ok = false; }
  return ok ? { ...device, fingerprint: fp } : null;
}

// ---------------------------------------------------------------------------------------------------------------
// connections
// ---------------------------------------------------------------------------------------------------------------

const connections = new Set();
let unauthenticated = 0;

function startListener(config, identity) {
  const server = net.createServer(sock => acceptConnection(sock, identity));
  server.on('error', e => {
    log('ERROR', `listener: ${e.message}`);
    if (e.code === 'EADDRINUSE') {
      // Another copy (an update handing over, or a stray manual start). Retry briefly, then give up loudly.
      setTimeout(() => server.listen(config.port, config.host), 1000);
      if ((server._retries = (server._retries || 0) + 1) > 20) { log('ERROR', 'port stayed busy, exiting'); process.exit(1); }
    }
  });
  server.listen(config.port, config.host, () => log('INFO', `listening on ${config.host}:${config.port} (v${VERSION})`));
  return server;
}

function acceptConnection(sock, identity) {
  if (unauthenticated >= MAX_UNAUTHENTICATED) { sock.destroy(); return; }
  unauthenticated++;
  let authed = false;
  const conn = { sock, device: null, cipher: null, closed: false, waiters: new Set(), lastSeen: Date.now() };
  const reader = new Reader();
  let th = null;
  let state = 'hello';
  sock.setNoDelay(true);
  const handshakeTimer = setTimeout(() => close('handshake timeout'), HANDSHAKE_TIMEOUT_MS);
  let idleTimer = null;

  function close(reason) {
    if (conn.closed) return;
    conn.closed = true;
    clearTimeout(handshakeTimer);
    clearTimeout(idleTimer);
    if (!authed) unauthenticated--;
    connections.delete(conn);
    for (const w of conn.waiters) w.cancel();
    conn.waiters.clear();
    sock.destroy();
    if (reason && authed) log('INFO', `device ${conn.device.fingerprint.slice(0, 12)} disconnected: ${reason}`);
  }
  conn.close = close;

  function bumpIdle() {
    clearTimeout(idleTimer);
    idleTimer = setTimeout(() => close('idle'), IDLE_TIMEOUT_MS);
  }

  conn.send = obj => {
    if (conn.closed) return;
    try { sock.write(conn.cipher.seal(Buffer.from(JSON.stringify(obj), 'utf8'))); }
    catch (e) { close(`send failed: ${e.message}`); }
  };

  sock.on('data', chunk => {
    if (conn.closed || state === 'denied') return;
    try {
      reader.push(chunk);
      if (state === 'hello') {
        const hello = reader.hello();
        if (!hello) return;
        const hs = serverHandshake(hello.raw, hello.eph, identity);
        conn.cipher = hs.cipher;
        th = hs.th;
        sock.write(hs.hello);
        state = 'auth';
      }
      let rec;
      while (!conn.closed && (rec = reader.record())) {
        const plain = conn.cipher.open(rec.header, rec.body);
        let msg;
        try { msg = JSON.parse(plain.toString('utf8')); } catch { throw new Error('bad message'); }
        if (state === 'auth') {
          // The gate. Nothing below this line runs for a connection that has not proven a device key.
          const device = verifyClient(msg, th, loadDevices());
          if (!device) {
            state = 'denied';
            log('WARN', `rejected connection: no valid device proof`);
            conn.send({ t: 'denied', error: 'This phone is not authorised on this server. Set it up again with the SSH password.' });
            sock.end();
            setTimeout(() => close(), 200);
            return;
          }
          authed = true;
          unauthenticated--;
          clearTimeout(handshakeTimer);
          conn.device = device;
          conn.deviceName = String(msg.name || device.name || 'Phone').slice(0, 80);
          connections.add(conn);
          touchDevice(device.fingerprint);
          state = 'ready';
          bumpIdle();
          log('INFO', `device ${device.fingerprint.slice(0, 12)} (${device.name}) connected`);
          conn.send({ t: 'welcome', server: serverHello() });
          continue;
        }
        bumpIdle();
        conn.lastSeen = Date.now();
        handleMessage(conn, msg);
      }
    } catch (e) {
      log('WARN', `connection error: ${e.message}`);
      close('protocol error');
    }
  });
  sock.on('error', () => close());
  sock.on('close', () => close());
}

let deviceTouchTimer = null;
const deviceSeen = new Map();
function touchDevice(fp) {
  deviceSeen.set(fp, new Date().toISOString());
  if (deviceTouchTimer) return;
  deviceTouchTimer = setTimeout(() => {
    deviceTouchTimer = null;
    const devices = loadDevices();
    let changed = false;
    for (const d of devices) {
      const seen = deviceSeen.get(fingerprint(Buffer.from(d.key, 'base64')));
      if (seen && d.lastSeen !== seen) { d.lastSeen = seen; changed = true; }
    }
    if (changed) saveDevices(devices);
  }, 2000);
}

function handleMessage(conn, msg) {
  if (msg.t === 'ping') { conn.send({ t: 'pong', id: msg.id }); return; }
  if (msg.t !== 'req' || typeof msg.id !== 'number' || typeof msg.p !== 'string') return;
  const started = Date.now();
  Promise.resolve()
    .then(() => route(conn, String(msg.m || 'GET').toUpperCase(), msg.p, msg.b && typeof msg.b === 'object' ? msg.b : {}))
    .then(res => conn.send({ t: 'res', id: msg.id, s: res.s || 200, b: res.b ?? {} }))
    .catch(e => {
      const status = e.status || 500;
      if (status >= 500) log('ERROR', `${msg.m} ${msg.p.split('?')[0]} failed after ${Date.now() - started}ms: ${e.stack || e.message}`);
      conn.send({ t: 'res', id: msg.id, s: status, b: { error: e.publicMessage || e.message || 'failed' } });
    });
}

class HttpError extends Error {
  constructor(status, message) { super(message); this.status = status; this.publicMessage = message; }
}
const fail = (status, message) => { throw new HttpError(status, message); };

/** Waits for a change signal, the deadline, or the connection closing - whichever comes first. */
function waitFor(conn, signal, seconds) {
  return new Promise(resolve => {
    const ms = Math.max(0, Math.min(POLL_MAX_S, seconds)) * 1000;
    if (ms === 0) { resolve(false); return; }
    let done = false;
    const w = {
      cancel: () => finish(false),
    };
    const off = signal.on(() => finish(true));
    const timer = setTimeout(() => finish(false), ms);
    conn.waiters.add(w);
    function finish(changed) {
      if (done) return;
      done = true;
      clearTimeout(timer);
      off();
      conn.waiters.delete(w);
      resolve(changed);
    }
  });
}

class Signal {
  constructor() { this.listeners = new Set(); }
  on(fn) { this.listeners.add(fn); return () => this.listeners.delete(fn); }
  fire() { for (const fn of [...this.listeners]) { try { fn(); } catch { /* listener gone */ } } }
}

// ---------------------------------------------------------------------------------------------------------------
// routing
// ---------------------------------------------------------------------------------------------------------------

async function route(conn, method, rawPath, body) {
  const url = new URL(rawPath, 'http://vibecode.local');
  const p = url.pathname;
  const q = url.searchParams;
  const is = (m, path) => method === m && p === path;

  if (is('GET', '/api/server')) return { b: await serverInfo() };
  if (is('GET', '/api/chats')) return { b: await chatList(conn, intArg(q, 'v', -1), intArg(q, 'wait', 0)) };
  if (is('POST', '/api/chats/new')) return { b: await newChat(body) };
  if (is('GET', '/api/folders')) return { b: await folderList() };
  if (is('POST', '/api/folders/new')) return { b: await newFolder(body) };
  if (is('POST', '/api/folders/clone')) return { b: await cloneRepo(body) };
  if (is('GET', '/api/files')) return { b: await readFileForPhone(q.get('path') || '', q.get('cwd') || '') };
  if (is('GET', '/api/claude/status')) return { b: await claudeStatus(true) };
  if (is('POST', '/api/claude/login')) return { b: await claudeLoginStart(body) };
  if (is('POST', '/api/claude/login/code')) return { b: await claudeLoginCode(body) };
  if (is('POST', '/api/claude/login/cancel')) { cancelLogin(); return { b: { ok: true } }; }
  if (is('POST', '/api/claude/logout')) return { b: await claudeLogout() };
  if (is('POST', '/api/claude/apikey')) return { b: setClaudeSecret('anthropicApiKey', body.key) };
  if (is('POST', '/api/claude/token')) return { b: setClaudeSecret('oauthToken', body.token) };
  if (is('POST', '/api/claude/update')) return { b: await claudeUpdate() };
  if (is('GET', '/api/devices')) return { b: deviceList(conn) };
  if (is('POST', '/api/devices/remove')) return { b: removeDevice(conn, String(body.id || '')) };
  if (is('POST', '/api/unpair')) return { b: removeDevice(conn, conn.device.fingerprint.slice(0, 16)) };
  if (is('POST', '/api/server/update')) return { b: await selfUpdate(body) };
  if (is('POST', '/api/server/settings')) return { b: updateSettings(body) };

  const m = /^\/api\/chats\/([A-Za-z0-9_-]{1,64})(?:\/([a-z]+))?$/.exec(p);
  if (m) {
    const chat = chats.get(m[1]);
    if (!chat) fail(404, 'That chat is no longer on the server.');
    const action = m[2] || '';
    switch (`${method} ${action}`) {
      case 'GET messages': return { b: await chat.messages(conn, intArg(q, 'v', -1), intArg(q, 'wait', 0)) };
      case 'GET options': return { b: chat.options() };
      case 'POST send': return { b: chat.send(body) };
      case 'POST stop': chat.stop(); return { b: { ok: true } };
      case 'POST permission': return { b: chat.answerPermission(body) };
      case 'POST answer': return { b: chat.answerQuestion(body) };
      case 'POST plan': return { b: chat.decidePlan(body) };
      case 'POST model': return { b: chat.setModel(body.model ?? null) };
      case 'POST effort': return { b: chat.setEffort(body.effort ?? null) };
      case 'POST mode': return { b: chat.setMode(String(body.mode || '')) };
      case 'POST fast': return { b: chat.setFast(!!body.on) };
      case 'POST queue': return { b: chat.queueAction(Number(body.ord), String(body.action || '')) };
      case 'POST pin': chat.pinned = !chat.pinned; chat.changedMeta(); return { b: { pinned: chat.pinned } };
      case 'POST title': return { b: chat.rename(String(body.title || '')) };
      case 'POST close': chat.closeChat(); return { b: { ok: true } };
      case 'POST delete': chat.deleteChat(); return { b: { ok: true } };
      case 'POST compact': return { b: chat.send({ text: '/compact' + (body.instructions ? ' ' + body.instructions : '') }) };
      default: fail(404, 'unknown endpoint');
    }
  }
  fail(404, 'unknown endpoint');
}

function intArg(q, name, fallback) {
  const v = Number.parseInt(q.get(name) ?? '', 10);
  return Number.isFinite(v) ? v : fallback;
}

// ---------------------------------------------------------------------------------------------------------------
// server info, devices, settings
// ---------------------------------------------------------------------------------------------------------------

const startedAt = Date.now();
let CONFIG = null;
let IDENTITY = null;

function serverHello() {
  return { name: CONFIG.name, version: VERSION, protocol: PROTOCOL, user: os.userInfo().username, workspace: CONFIG.workspace };
}

function run(cmd, args, options = {}) {
  return new Promise(resolve => {
    execFile(cmd, args, { timeout: options.timeout || 20_000, maxBuffer: 8 * 1024 * 1024, env: options.env || process.env, cwd: options.cwd },
      (error, stdout, stderr) => resolve({ code: error ? (typeof error.code === 'number' ? error.code : 1) : 0, stdout: String(stdout || ''), stderr: String(stderr || ''), error }));
  });
}

async function diskFree(dir) {
  const r = await run('df', ['-kP', dir], { timeout: 5000 });
  const line = r.stdout.trim().split('\n')[1];
  if (!line) return null;
  const parts = line.split(/\s+/);
  return { totalKb: Number(parts[1]) || 0, freeKb: Number(parts[3]) || 0 };
}

async function serverInfo() {
  const claude = await claudeStatus(false);
  return {
    name: CONFIG.name,
    hostname: os.hostname(),
    version: VERSION,
    protocol: PROTOCOL,
    node: process.version,
    platform: `${os.type()} ${os.release()}`,
    distro: distroName(),
    arch: os.arch(),
    user: os.userInfo().username,
    home: os.homedir(),
    workspace: CONFIG.workspace,
    uptimeServer: Math.round((Date.now() - startedAt) / 1000),
    uptimeHost: Math.round(os.uptime()),
    load: os.loadavg().map(n => Math.round(n * 100) / 100),
    memTotal: os.totalmem(),
    memFree: os.freemem(),
    cpus: os.cpus().length,
    disk: await diskFree(os.homedir()),
    devices: loadDevices().length,
    chats: chats.size,
    running: [...chats.values()].filter(c => c.status === 'running').length,
    claude,
    defaultMode: CONFIG.defaultMode,
    systemd: !!process.env.INVOCATION_ID,
  };
}

function distroName() {
  try {
    const m = /^PRETTY_NAME="?([^"\n]+)"?/m.exec(fs.readFileSync('/etc/os-release', 'utf8'));
    return m ? m[1] : '';
  } catch { return ''; }
}

function deviceList(conn) {
  return {
    devices: loadDevices().map(d => {
      const fp = fingerprint(Buffer.from(d.key, 'base64'));
      return { id: fp.slice(0, 16), name: d.name, added: d.added, lastSeen: deviceSeen.get(fp) || d.lastSeen || null, current: fp === conn.device.fingerprint };
    }),
  };
}

function removeDevice(conn, id) {
  if (!/^[0-9a-f]{8,64}$/.test(id)) fail(400, 'bad device id');
  const devices = loadDevices();
  const keep = devices.filter(d => !fingerprint(Buffer.from(d.key, 'base64')).startsWith(id));
  if (keep.length === devices.length) fail(404, 'no such device');
  saveDevices(keep);
  for (const d of devices) {
    const fp = fingerprint(Buffer.from(d.key, 'base64'));
    if (fp.startsWith(id)) removeTunnelKey(fp);
  }
  log('INFO', `device ${id.slice(0, 12)} removed by ${conn.device.fingerprint.slice(0, 12)}`);
  // A revoked phone loses every open connection immediately, not at its next reconnect.
  for (const c of [...connections]) {
    if (c.device.fingerprint.startsWith(id)) {
      if (c === conn) setTimeout(() => { c.send({ t: 'bye', reason: 'revoked' }); c.close('revoked'); }, 100);
      else { c.send({ t: 'bye', reason: 'revoked' }); c.close('revoked'); }
    }
  }
  return { ok: true, remaining: keep.length };
}

/**
 * Drops the removed phone's tunnel key from authorized_keys when this server runs as the account it was installed
 * into (a non-root login). As root, the line sits in root's file, out of reach of this unprivileged service - it is
 * harmless there (it can only reach this port, and the phone that held it destroyed it) and uninstall removes it.
 */
function removeTunnelKey(fp) {
  const file = path.join(os.homedir(), '.ssh', 'authorized_keys');
  try {
    const text = fs.readFileSync(file, 'utf8');
    const tag = `:${fp.slice(0, 16)}`;
    const lines = text.split(/\n/);
    const keep = lines.filter(l => !(l.includes('vibecode-phone:') && l.trimEnd().endsWith(tag)));
    if (keep.length === lines.length) return;
    const tmp = `${file}.vibecode.${process.pid}`;
    fs.writeFileSync(tmp, keep.join(String.fromCharCode(10)), { mode: 0o600 });
    fs.renameSync(tmp, file);
    log('INFO', `removed tunnel key ${fp.slice(0, 12)} from authorized_keys`);
  } catch { /* not ours to edit, or no such file */ }
}

function updateSettings(body) {
  const cfg = readJson(P.config, {});
  if (typeof body.name === 'string' && body.name.trim()) cfg.name = body.name.trim().slice(0, 60);
  if (typeof body.defaultMode === 'string' && MODES.includes(body.defaultMode)) cfg.defaultMode = body.defaultMode;
  writeJson(P.config, cfg);
  CONFIG = loadConfig();
  return { ok: true };
}

// ---------------------------------------------------------------------------------------------------------------
// Claude Code: binary, auth, login
// ---------------------------------------------------------------------------------------------------------------

function claudePath() {
  const candidates = [
    process.env.VIBECODE_CLAUDE,
    path.join(os.homedir(), '.local', 'bin', 'claude'),
    path.join(DATA, 'npm', 'bin', 'claude'),
    '/usr/local/bin/claude',
    '/usr/bin/claude',
  ].filter(Boolean);
  for (const dir of (process.env.PATH || '').split(':')) if (dir) candidates.push(path.join(dir, 'claude'));
  for (const c of candidates) {
    try { fs.accessSync(c, fs.constants.X_OK); return c; } catch { /* next */ }
  }
  return null;
}

/** How to invoke the CLI. A .js override (the test suite's scripted CLI) runs under this same Node. */
function claudeCommand(args) {
  const bin = claudePath();
  if (!bin) return null;
  return bin.endsWith('.js') ? { cmd: process.execPath, args: [bin, ...args] } : { cmd: bin, args };
}

function runClaude(args, options = {}) {
  const c = claudeCommand(args);
  if (!c) return Promise.resolve({ code: 127, stdout: '', stderr: 'Claude Code is not installed', error: new Error('missing') });
  return run(c.cmd, c.args, { env: claudeEnv(), ...options });
}

/** Environment for every Claude process: inherited minus ambient credentials, plus the one the user chose here. */
function claudeEnv() {
  const env = { ...process.env };
  for (const k of ['ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'CLAUDE_CODE_OAUTH_TOKEN', 'ANTHROPIC_BASE_URL', 'CLAUDECODE',
    'CLAUDE_CODE_ENTRYPOINT', 'CLAUDE_CODE_SSE_PORT']) delete env[k];
  const s = loadSecrets();
  if (s.anthropicApiKey) env.ANTHROPIC_API_KEY = s.anthropicApiKey;
  else if (s.oauthToken) env.CLAUDE_CODE_OAUTH_TOKEN = s.oauthToken;
  const localBin = path.join(os.homedir(), '.local', 'bin');
  const nodeBin = path.dirname(process.execPath);
  env.PATH = [localBin, nodeBin, env.PATH || '/usr/local/bin:/usr/bin:/bin'].join(path.delimiter);
  env.BROWSER = '/bin/true';
  env.TERM = env.TERM || 'xterm-256color';
  return env;
}

let statusCache = null;
async function claudeStatus(fresh) {
  if (!fresh && statusCache && Date.now() - statusCache.at < 15_000) return statusCache.value;
  const bin = claudePath();
  const s = loadSecrets();
  let value;
  if (!bin) value = { installed: false, loggedIn: false, authMethod: 'none' };
  else {
    const [ver, st] = await Promise.all([
      runClaude(['--version'], { timeout: 15000 }),
      runClaude(['auth', 'status', '--json'], { timeout: 20000 }),
    ]);
    let parsed = {};
    try { parsed = JSON.parse(st.stdout); } catch { /* old CLI without auth status */ }
    value = {
      installed: true,
      version: (ver.stdout.trim().split(/\s+/)[0]) || '',
      loggedIn: parsed.loggedIn === true,
      authMethod: parsed.authMethod || (s.anthropicApiKey ? 'api_key' : s.oauthToken ? 'oauth_token' : 'none'),
      apiKeySource: parsed.apiKeySource || null,
      email: parsed.email || parsed.account?.email || null,
      subscription: parsed.subscriptionType || null,
      usingApiKey: !!s.anthropicApiKey,
      usingToken: !s.anthropicApiKey && !!s.oauthToken,
      loginExpiresAt: parsed.loginExpiresAt || null,
    };
  }
  statusCache = { at: Date.now(), value };
  return value;
}

let login = null;   // { id, proc, url, output, done, exitCode }

function cancelLogin() {
  if (login && !login.done) { try { login.proc.kill('SIGTERM'); } catch { /* gone */ } }
  login = null;
}

async function claudeLoginStart(body) {
  const c = claudeCommand(['auth', 'login', body.method === 'console' ? '--console' : '--claudeai']);
  if (!c) fail(409, 'Claude Code is not installed on this server.');
  cancelLogin();
  const proc = spawn(c.cmd, c.args, { env: claudeEnv(), stdio: ['pipe', 'pipe', 'pipe'], cwd: os.homedir() });
  const state = { id: crypto.randomBytes(8).toString('hex'), proc, url: null, output: '', done: false, exitCode: null, exited: new Signal(), urlSeen: new Signal() };
  login = state;
  const onData = d => {
    state.output = (state.output + d.toString('utf8')).slice(-20_000);
    const clean = state.output.replace(/\u001b\][^\u0007]*\u0007/g, '').replace(/\u001b\[[0-9;?]*[A-Za-z]/g, '');
    const m = /(https:\/\/[^\s"'<>]*oauth\/authorize[^\s"'<>]*)/.exec(clean);
    if (m && !state.url) { state.url = m[1]; state.urlSeen.fire(); }
  };
  proc.stdout.on('data', onData);
  proc.stderr.on('data', onData);
  proc.on('exit', code => { state.done = true; state.exitCode = code; state.exited.fire(); statusCache = null; });
  proc.on('error', () => { state.done = true; state.exitCode = -1; state.exited.fire(); });
  const deadline = Date.now() + 30_000;
  while (!state.url && !state.done && Date.now() < deadline) {
    await new Promise(r => { const off = state.urlSeen.on(r); const off2 = state.exited.on(r); setTimeout(() => { off(); off2(); r(); }, 500); });
  }
  if (!state.url) {
    cancelLogin();
    fail(502, 'Claude Code did not offer a sign-in link. ' + tailText(state.output));
  }
  return { loginId: state.id, url: state.url };
}

async function claudeLoginCode(body) {
  const code = String(body.code || '').trim();
  if (!login || login.id !== body.loginId || login.done) fail(409, 'That sign-in has expired. Start again.');
  if (!code || code.length > 2000 || /[\r\n]/.test(code)) fail(400, 'Paste the code exactly as the sign-in page shows it.');
  const state = login;
  state.proc.stdin.write(code + '\n');
  const deadline = Date.now() + 90_000;
  while (!state.done && Date.now() < deadline) {
    await new Promise(r => { const off = state.exited.on(r); setTimeout(() => { off(); r(); }, 500); });
  }
  if (!state.done) { cancelLogin(); fail(504, 'Claude Code did not finish signing in.'); }
  login = null;
  statusCache = null;
  const status = await claudeStatus(true);
  if (state.exitCode !== 0 || !status.loggedIn) {
    fail(400, 'Sign-in failed: ' + (tailText(state.output) || 'the code was not accepted.'));
  }
  restartIdleSessions();
  return { ok: true, status };
}

function tailText(text) {
  return String(text || '').replace(/\u001b\][^\u0007]*\u0007/g, '').replace(/\u001b\[[0-9;?]*[A-Za-z]/g, '')
    .split('\n').map(s => s.trim()).filter(s => s && !s.startsWith('http')).slice(-3).join(' ').slice(0, 400);
}

async function claudeLogout() {
  const s = loadSecrets();
  delete s.anthropicApiKey; delete s.oauthToken;
  saveSecrets(s);
  await runClaude(['auth', 'logout'], { timeout: 20000 });
  statusCache = null;
  restartIdleSessions();
  return { ok: true, status: await claudeStatus(true) };
}

function setClaudeSecret(name, value) {
  const s = loadSecrets();
  const v = value == null ? '' : String(value).trim();
  if (v && (v.length < 20 || v.length > 400 || /\s/.test(v))) fail(400, 'That does not look like a valid key.');
  if (name === 'anthropicApiKey' && v && !v.startsWith('sk-ant-')) fail(400, 'Anthropic API keys start with sk-ant-.');
  if (v) s[name] = v; else delete s[name];
  if (name === 'anthropicApiKey' && v) delete s.oauthToken;
  if (name === 'oauthToken' && v) delete s.anthropicApiKey;
  saveSecrets(s);
  statusCache = null;
  restartIdleSessions();
  return { ok: true };
}

async function claudeUpdate() {
  if (!claudePath()) fail(409, 'Claude Code is not installed on this server.');
  const r = await runClaude(['update'], { timeout: 300_000 });
  statusCache = null;
  return { ok: r.code === 0, output: (r.stdout + r.stderr).replace(/\u001b\[[0-9;?]*[A-Za-z]/g, '').trim().slice(-2000), status: await claudeStatus(true) };
}

/** New credentials only reach new processes; stop the idle ones so their next turn picks the change up. */
function restartIdleSessions() {
  for (const chat of chats.values()) if (chat.status !== 'running') chat.sleep('credentials changed');
}

// ---------------------------------------------------------------------------------------------------------------
// projects
// ---------------------------------------------------------------------------------------------------------------

async function folderList() {
  ensureDir(CONFIG.workspace);
  const seen = new Map();
  const add = async (cwd) => {
    if (seen.has(cwd)) return;
    try {
      const st = await fsp.stat(cwd);
      if (!st.isDirectory()) return;
      let git = false;
      try { await fsp.access(path.join(cwd, '.git')); git = true; } catch { /* not a repo */ }
      seen.set(cwd, { cwd, name: path.basename(cwd) || cwd, git, modified: st.mtimeMs });
    } catch { /* vanished */ }
  };
  for (const entry of await fsp.readdir(CONFIG.workspace, { withFileTypes: true }).catch(() => [])) {
    if (entry.isDirectory() && !entry.name.startsWith('.')) await add(path.join(CONFIG.workspace, entry.name));
  }
  for (const chat of chats.values()) await add(chat.cwd);
  const folders = [...seen.values()].sort((a, b) => b.modified - a.modified);
  const recent = [...chats.values()].sort((a, b) => b.updatedAt - a.updatedAt)[0];
  return {
    folders: folders.map(f => ({ cwd: f.cwd, name: f.name, git: f.git })),
    preferred: recent?.cwd || folders[0]?.cwd || '',
    defaultProvider: 'claude',
    root: CONFIG.workspace,
    providers: [{ id: 'claude', label: 'Claude', installed: !!claudePath() }],
  };
}

function safeFolderName(name) {
  const n = String(name || '').trim();
  if (!/^[A-Za-z0-9._ -]{1,80}$/.test(n) || n === '.' || n === '..' || n.startsWith('.')) {
    fail(400, 'Use letters, numbers, spaces, dots, dashes or underscores (no leading dot).');
  }
  return n;
}

async function newFolder(body) {
  const name = safeFolderName(body.name);
  const dir = path.join(CONFIG.workspace, name);
  try { await fsp.mkdir(dir, { recursive: false }); }
  catch (e) { if (e.code === 'EEXIST') fail(409, 'A folder with that name already exists.'); throw e; }
  if (body.git) await run('git', ['init', '-q'], { cwd: dir, timeout: 15000 });
  return { cwd: dir, name };
}

async function cloneRepo(body) {
  const url = String(body.url || '').trim();
  if (!/^(https?:\/\/|git@|ssh:\/\/)[^\s]+$/.test(url) || url.length > 500) fail(400, 'Enter an https:// or git@ repository URL.');
  let name = body.name ? safeFolderName(body.name) : (url.replace(/\.git$/, '').split(/[/:]/).pop() || 'repo');
  name = safeFolderName(name.replace(/[^A-Za-z0-9._-]/g, '-'));
  const dir = path.join(CONFIG.workspace, name);
  if (fs.existsSync(dir)) fail(409, `${name} already exists on the server.`);
  ensureDir(CONFIG.workspace);
  const env = { ...process.env, GIT_TERMINAL_PROMPT: '0', GIT_SSH_COMMAND: 'ssh -o BatchMode=yes -o StrictHostKeyChecking=accept-new' };
  const r = await run('git', ['clone', '--', url, dir], { env, timeout: 600_000 });
  if (r.code !== 0) {
    fs.rmSync(dir, { recursive: true, force: true });
    const reason = r.stderr.split('\n').map(s => s.trim()).filter(Boolean).slice(-2).join(' ');
    fail(400, `git clone failed: ${reason.replace(/https:\/\/[^@\s]+@/g, 'https://***@') || 'unknown error'}`);
  }
  return { cwd: dir, name };
}

// ---------------------------------------------------------------------------------------------------------------
// file viewer
// ---------------------------------------------------------------------------------------------------------------

async function readFileForPhone(file, cwd) {
  if (!file) fail(400, 'missing path');
  const base = cwd && path.isAbsolute(cwd) ? cwd : CONFIG.workspace;
  const full = path.resolve(base, file);
  // The phone is the owner, but there is no reason to hand the server's own private material back over the wire.
  const forbidden = [DATA, path.join(os.homedir(), '.ssh'), path.join(os.homedir(), '.claude', '.credentials.json')];
  if (forbidden.some(f => full === f || full.startsWith(f + path.sep))) fail(403, 'That file is private to the server.');
  let real;
  try { real = await fsp.realpath(full); } catch { fail(404, 'That file does not exist any more.'); }
  // Checked again on the resolved path, so a symlink inside a project cannot point back at those files.
  if (forbidden.some(f => real === f || real.startsWith(f + path.sep))) fail(403, 'That file is private to the server.');
  const st = await fsp.stat(real);
  if (!st.isFile()) fail(400, 'That is not a file.');
  const limit = 768 * 1024;
  const fh = await fsp.open(real, 'r');
  try {
    const buf = Buffer.alloc(Math.min(st.size, limit));
    await fh.read(buf, 0, buf.length, 0);
    const binary = buf.subarray(0, 8000).includes(0);
    return {
      path: full, name: path.basename(full), size: st.size, truncated: st.size > limit, binary,
      text: binary ? '' : buf.toString('utf8'), modified: st.mtimeMs,
    };
  } finally { await fh.close(); }
}

// ---------------------------------------------------------------------------------------------------------------
// self update - the phone ships the server it was built with and upgrades it over this channel
// ---------------------------------------------------------------------------------------------------------------

async function selfUpdate(body) {
  const script = Buffer.from(String(body.script || ''), 'base64');
  if (script.length < 1000 || script.length > 4 * 1024 * 1024) fail(400, 'bad script');
  if (sha256(script).toString('hex') !== String(body.sha256 || '').toLowerCase()) fail(400, 'checksum mismatch');
  const target = path.resolve(process.argv[1]);
  // The temp name must keep the .js extension: modern Node refuses to --check "x.js.new" (ERR_UNKNOWN_FILE_EXTENSION),
  // which made every update fail its syntax check.
  const tmp = path.join(path.dirname(target), `.update-${process.pid}.js`);
  await fsp.writeFile(tmp, script, { mode: 0o700 });
  const check = await run(process.execPath, ['--check', tmp], { timeout: 20000 });
  if (check.code !== 0) {
    await fsp.rm(tmp, { force: true });
    log('WARN', `rejected server update: ${tailText(check.stderr || check.stdout) || 'syntax check failed'}`);
    fail(400, 'the new server did not pass a syntax check');
  }
  await fsp.rename(tmp, target);
  log('INFO', `updated server script (${script.length} bytes); restarting`);
  setTimeout(() => restartSelf(), 400);
  return { ok: true, restarting: true };
}

function restartSelf() {
  for (const chat of chats.values()) chat.persistNow();
  if (process.env.INVOCATION_ID) process.exit(75);       // systemd: Restart=always brings us back
  // Not supervised by systemd: hand over to a fresh detached copy, which retries the port until we are gone.
  const child = spawn(process.execPath, process.argv.slice(1), { detached: true, stdio: 'ignore', env: process.env });
  child.unref();
  process.exit(0);
}

// ---------------------------------------------------------------------------------------------------------------
// chats
// ---------------------------------------------------------------------------------------------------------------

const MODES = ['auto', 'default', 'plan', 'acceptEdits'];
const MODE_LABELS = { auto: 'Auto', default: 'Ask', plan: 'Plan', acceptEdits: 'Accept edits' };
const EFFORT_LABELS = {
  low: ['Low', 'Quick answers, least thinking.'],
  medium: ['Medium', 'Balanced speed and depth.'],
  high: ['High', 'Thinks harder before acting.'],
  xhigh: ['Extra high', 'Deep reasoning for hard problems.'],
  max: ['Max', 'Maximum thinking budget.'],
};
const FALLBACK_MODELS = [
  { value: 'default', displayName: 'Default (recommended)', description: 'Claude Code picks the recommended model.', supportsFastMode: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'] },
  { value: 'opus', displayName: 'Opus', description: 'Opus 5.5 · complex coding and long agent work', supportsFastMode: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'] },
  { value: 'fable', displayName: 'Fable', description: 'Fable 5.2 · hardest, longest-running tasks', supportsFastMode: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'] },
  { value: 'sonnet', displayName: 'Sonnet', description: 'Sonnet 5.5 · everyday coding', supportsFastMode: false, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'] },
  { value: 'haiku', displayName: 'Haiku', description: 'Haiku 5.5 · fastest answers', supportsFastMode: false, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'] },
];

// Claude Code lists the verification-only Mythos rows with a blank description, so the phone showed a bare name. Each
// is the twin of the Fable with its version number, at the same API list price (input/output USD per million tokens,
// written the way Claude Code's own menu writes prices). Kept in step with the desktop's ClaudeModelCatalog.
const MODEL_DESCRIPTIONS = {
  'claude-mythos-5-2': "Fable 5.2's twin for verified organizations ($8/$40 per Mtok)",
  'claude-mythos-5-1': "Fable 5.1's twin for verified organizations ($10/$50 per Mtok)",
  'claude-mythos-5': "Fable 5's twin for verified organizations ($10/$50 per Mtok)",
};

/** The CLI's own description, or ours for a row it sent without one. Ids drop a "[1m]" tag and a snapshot date. */
function modelDescription(m) {
  if (m.description) return m.description;
  if (m.value === 'default') return '';
  for (const id of [m.resolvedModel, m.value]) {
    const key = String(id || '').trim().replace(/\[.*$/, '').replace(/-\d{8}$/, '').toLowerCase();
    if (MODEL_DESCRIPTIONS[key]) return MODEL_DESCRIPTIONS[key];
  }
  return '';
}

// VibeCode's own "auto" mode: the CLI runs in "default" and forwards every edit/command here; this policy lets the
// routine ones through and stops for anything that takes control of the machine.
const DANGEROUS = [
  /\brm\s+-[a-z]*[rf]/i, /\b(sudo|doas)\b/i, /\bsu\s/i, /\bdd\b/i, /\bmkfs/i, /\bfdisk\b/i, /\bparted\b/i,
  /\b(shutdown|reboot|halt|poweroff)\b/i, /\bsystemctl\s+(stop|disable|mask|poweroff|reboot)\b/i,
  /[|]\s*(sudo\s+)?(bash|sh|zsh|python[0-9.]*|node|perl|ruby)\b/i, /\bgit\s+push\b[^\n]*(--force\b|\s-f\b)/i,
  />\s*\/dev\/[sh]d/i, /\bof=\/dev\//i, /\bchmod\s+-R?\s*777\s+\//i, /\bchown\s+-R\s+\S+\s+\//i,
  /\b(terraform|pulumi|cdk)\s+destroy\b/i, /:\s*\(\s*\)\s*\{\s*:\s*\|/, /\b(mv|cp)\s+[^\n]*\s+\/(bin|boot|etc|usr|sys|lib)\b/i,
  /\b(iptables|ufw|firewall-cmd|nft)\b/i, /\buserdel\b|\bpasswd\b/i, /\bcrontab\s+-r\b/i, /\bkill(all)?\s+-9\s+(-1|1)\b/i,
];
const FILE_EDIT_TOOLS = new Set(['Edit', 'Write', 'MultiEdit', 'NotebookEdit']);
const HIDDEN_TOOLS = new Set(['TaskUpdate', 'TaskList', 'TaskGet', 'TaskOutput', 'TaskStop']);

const chats = new Map();
const listSignal = new Signal();
// Versions start somewhere random so a phone holding a number from before a restart can never mistake the new
// process's state for the one it already has.
const randomVersion = () => 1_000_000 + crypto.randomInt(900_000_000);
let listVersion = randomVersion();
let listJson = '';
let listTimer = null;

function scheduleList() {
  if (listTimer) return;
  listTimer = setTimeout(refreshList, 120);
}

/** Rebuilds the list snapshot now. Readers call it too, so a change is never hidden behind the debounce. */
function refreshList() {
  clearTimeout(listTimer);
  listTimer = null;
  const next = JSON.stringify(sortedChats().map(c => c.summary()));
  if (next !== listJson) { listJson = next; listVersion++; listSignal.fire(); }
}

function sortedChats() {
  return [...chats.values()].filter(c => c.status !== 'closed')
    .sort((a, b) => (b.pinned - a.pinned) || (b.updatedAt - a.updatedAt));
}

async function chatList(conn, clientVersion, wait) {
  refreshList();
  if (clientVersion === listVersion) await waitFor(conn, listSignal, wait);
  if (listTimer) refreshList();
  if (clientVersion === listVersion) return { version: listVersion, unchanged: true };
  return { version: listVersion, chats: JSON.parse(listJson) };
}

async function newChat(body) {
  const cwd = path.resolve(String(body.cwd || ''));
  try { if (!(await fsp.stat(cwd)).isDirectory()) throw new Error(); } catch { fail(400, 'That folder does not exist on the server.'); }
  const provider = String(body.provider || 'claude');
  if (provider !== 'claude') fail(400, 'Only Claude chats are available on this server so far.');
  if (!claudePath()) fail(409, 'Claude Code is not installed on this server yet. Open Server and reinstall.');
  const mode = MODES.includes(body.mode) ? body.mode : CONFIG.defaultMode;
  const chat = new Chat({
    id: crypto.randomBytes(9).toString('base64url'),
    title: String(body.title || '').trim().slice(0, 120),
    cwd, provider, mode,
    model: body.model ? String(body.model) : null,
    effort: body.effort ? String(body.effort) : null,
  });
  chats.set(chat.id, chat);
  chat.persistSoon();
  chat.startProcess();
  scheduleList();
  return { id: chat.id };
}

/** One line diff (LCS over lines, capped). Good enough to show what an edit does on a phone. */
function diffLines(oldText, newText) {
  const a = String(oldText || '').replace(/\r\n/g, '\n').split('\n');
  const b = String(newText || '').replace(/\r\n/g, '\n').split('\n');
  if (a.length > 400 || b.length > 400 || a.length * b.length > 60_000) {
    return [...a.map(t => ({ s: 'del', t })), ...b.map(t => ({ s: 'add', t }))].slice(0, 400);
  }
  const n = a.length, m = b.length;
  const dp = Array.from({ length: n + 1 }, () => new Uint16Array(m + 1));
  for (let i = n - 1; i >= 0; i--) for (let j = m - 1; j >= 0; j--) {
    dp[i][j] = a[i] === b[j] ? dp[i + 1][j + 1] + 1 : Math.max(dp[i + 1][j], dp[i][j + 1]);
  }
  const out = [];
  let i = 0, j = 0;
  while (i < n && j < m) {
    if (a[i] === b[j]) { out.push({ s: 'ctx', t: a[i] }); i++; j++; }
    else if (dp[i + 1][j] >= dp[i][j + 1]) out.push({ s: 'del', t: a[i++] });
    else out.push({ s: 'add', t: b[j++] });
  }
  while (i < n) out.push({ s: 'del', t: a[i++] });
  while (j < m) out.push({ s: 'add', t: b[j++] });
  // Long runs of unchanged context are noise on a phone; keep two lines either side of each change.
  const keep = new Array(out.length).fill(false);
  out.forEach((l, k) => { if (l.s !== 'ctx') for (let d = -2; d <= 2; d++) if (out[k + d]) keep[k + d] = true; });
  const trimmed = [];
  let skipped = false;
  out.forEach((l, k) => {
    if (keep[k]) { trimmed.push(l); skipped = false; }
    else if (!skipped) { trimmed.push({ s: 'ctx', t: '⋯' }); skipped = true; }
  });
  return trimmed.slice(0, 400).map(l => ({ s: l.s, t: l.t.length > 400 ? l.t.slice(0, 400) + '…' : l.t }));
}

function cap(text, max) {
  if (!text) return '';
  const s = String(text);
  return s.length <= max ? s : s.slice(0, max) + '\n… (truncated)';
}

function oneLine(text, max = 160) {
  return cap(String(text || '').replace(/\s+/g, ' ').trim(), max).replace(/\n… \(truncated\)$/, '…');
}

function str(v) { return typeof v === 'string' ? v : v == null ? '' : String(v); }

function toolSummary(name, input) {
  const i = input && typeof input === 'object' ? input : {};
  switch (name) {
    case 'Bash': return str(i.command) || str(i.description);
    case 'Read': case 'Write': case 'Edit': case 'MultiEdit': return str(i.file_path);
    case 'NotebookEdit': return str(i.notebook_path);
    case 'Grep': return str(i.pattern) + (i.path ? `  in ${i.path}` : '');
    case 'Glob': return str(i.pattern);
    case 'WebFetch': return str(i.url);
    case 'WebSearch': return str(i.query);
    case 'Task': case 'Agent': return str(i.description) || oneLine(i.prompt, 90);
    case 'TaskCreate': return str(i.subject);
    case 'TodoWrite': return `${Array.isArray(i.todos) ? i.todos.length : 0} items`;
    case 'ExitPlanMode': return 'proposed a plan';
    case 'AskUserQuestion': return (Array.isArray(i.questions) ? i.questions : []).map(q => str(q && q.question)).filter(Boolean).join(' · ');
    case 'Skill': case 'SlashCommand': return str(i.command) || str(i.skill);
    case 'Workflow': return str(i.name) || 'workflow';
    default: { const j = JSON.stringify(i); return j === '{}' ? '' : j; }
  }
}

function resultText(content) {
  if (typeof content === 'string') return content;
  if (Array.isArray(content)) {
    return content.map(b => b && b.type === 'text' ? str(b.text) : b && b.type === 'image' ? '[image]' : '').filter(Boolean).join('\n');
  }
  return content == null ? '' : JSON.stringify(content);
}

class Chat {
  constructor(o) {
    this.id = o.id;
    this.title = o.title || '';
    this.cwd = o.cwd;
    this.provider = o.provider || 'claude';
    this.mode = MODES.includes(o.mode) ? o.mode : 'default';
    this.model = o.model || null;
    this.effort = o.effort || null;
    this.fast = !!o.fast;
    this.pinned = !!o.pinned;
    this.sessionId = o.sessionId || null;
    this.createdAt = o.createdAt || Date.now();
    this.updatedAt = o.updatedAt || Date.now();
    this.items = Array.isArray(o.items) ? o.items : [];
    this.queue = Array.isArray(o.queue) ? o.queue : [];
    this.todos = Array.isArray(o.todos) ? o.todos : [];
    this.files = Array.isArray(o.files) ? o.files : [];
    this.usage = { in: Number(o.usage?.in) || 0, out: Number(o.usage?.out) || 0, cost: Number(o.usage?.cost) || 0 };
    this.models = Array.isArray(o.models) && o.models.length ? o.models : null;
    this.commands = Array.isArray(o.commands) ? o.commands : [];
    // Nothing runs until the phone asks: a restored chat waits, and resumes its Claude session on the next message.
    this.status = o.status === 'closed' ? 'closed' : 'sleeping';
    this.authNeeded = false;
    this.proc = null;
    this.version = randomVersion();
    this.changes = [];
    this.dirtyFrom = Infinity;
    this.signal = new Signal();
    this.publishTimer = null;
    this.persistTimer = null;
    this.idleTimer = null;
    this.tools = new Map();          // tool_use_id -> item (live session only)
    this.streams = new Map();        // stream key -> [item|null] by content index
    this.pending = new Map();        // permission request id -> item
    this.taskIds = new Map();        // tool_use_id -> task key
    this.tasks = new Map();          // task key -> todo
    this.taskSeq = 0;
    this.lastSent = null;
    this.interrupting = false;
    // A restored chat must never resurrect a card that was waiting on a process that no longer exists.
    for (const it of this.items) if (it.k === 'perm' && it.st === 'pending') it.st = 'cancelled';
    for (const it of this.items) { if (it.live) it.live = false; if (it.k === 'tool' && it.st === 'running') it.st = 'done'; }
    this.changes.push({ v: this.version, from: 0, start: this.windowStart() });
  }

  // ---- persistence ----

  toJSON() {
    return {
      id: this.id, title: this.title, cwd: this.cwd, provider: this.provider, mode: this.mode, model: this.model,
      effort: this.effort, fast: this.fast, pinned: this.pinned, sessionId: this.sessionId, createdAt: this.createdAt,
      updatedAt: this.updatedAt, items: this.items.slice(-STORE_LIMIT).map(it => wire(it)), queue: this.queue.map(q => ({ text: q.text })),
      todos: this.todos, files: this.files, usage: this.usage, models: this.models, commands: this.commands,
      status: this.status === 'closed' ? 'closed' : 'sleeping',
    };
  }

  persistSoon() {
    if (this.persistTimer) return;
    this.persistTimer = setTimeout(() => { this.persistTimer = null; this.persistNow(); }, 2000);
  }

  persistNow() {
    clearTimeout(this.persistTimer);
    this.persistTimer = null;
    try { ensureDir(P.chats); writeJson(path.join(P.chats, `${this.id}.json`), this.toJSON()); }
    catch (e) { log('ERROR', `persist ${this.id}: ${e.message}`); }
  }

  // ---- change tracking (drives the phone's incremental transcript fetch) ----

  dirty(index) {
    this.dirtyFrom = Math.min(this.dirtyFrom, Math.max(0, index));
    this.updatedAt = Date.now();
    this.schedulePublish();
  }

  dirtyItem(item) {
    const idx = this.items.lastIndexOf(item);
    this.dirty(idx < 0 ? this.items.length : idx);
  }

  dirtyTail() { this.dirty(this.items.length); }

  changedMeta() { this.dirtyTail(); scheduleList(); this.persistSoon(); }

  schedulePublish() {
    if (this.publishTimer) return;
    this.publishTimer = setTimeout(() => this.publish(), 90);
  }

  publish() {
    clearTimeout(this.publishTimer);
    this.publishTimer = null;
    if (this.dirtyFrom === Infinity) return;
    if (this.items.length > STORE_LIMIT + 200) {
      this.items.splice(0, this.items.length - STORE_LIMIT);
      this.dirtyFrom = 0;
      this.changes = [];
    }
    this.version++;
    this.changes.push({ v: this.version, from: this.dirtyFrom, start: this.windowStart() });
    if (this.changes.length > CHANGE_LOG) this.changes.splice(0, this.changes.length - CHANGE_LOG);
    this.dirtyFrom = Infinity;
    this.signal.fire();
    scheduleList();
    this.persistSoon();
  }

  windowStart() { return Math.max(0, this.wireLength() - TAIL_LIMIT); }

  tail() {
    const t = [];
    if (this.status === 'running' || this.status === 'starting' && this.lastSent) {
      const last = this.items[this.items.length - 1];
      t.push({ k: 'pending', quiet: !(last && last.live && last.k === 'assistant') });
    }
    this.queue.forEach((q, ord) => t.push({ k: 'queued', t: cap(q.text, TEXT_CAP), ord }));
    return t;
  }

  wireLength() { return this.items.length + this.tail().length; }

  wireItems(from) {
    const all = this.items.concat(this.tail());
    const start = Math.max(0, all.length - TAIL_LIMIT);
    let userOrd = 0;
    for (let i = 0; i < start; i++) if (all[i].k === 'user') userOrd++;
    const out = [];
    for (let i = start; i < all.length; i++) {
      const it = all[i];
      const ord = it.k === 'user' ? userOrd++ : it.ord;
      if (i - start < from) continue;
      out.push(wire(it, ord));
    }
    return { start, total: all.length - start, items: out };
  }

  async messages(conn, clientVersion, wait) {
    this.publish();
    if (clientVersion === this.version) await waitFor(conn, this.signal, wait);
    this.publish();
    if (clientVersion === this.version) return { version: this.version, unchanged: true };
    // Incremental only when the phone's version is one we still remember AND the visible window has not slid since;
    // anything else gets the whole window, which the phone treats as a fresh snapshot.
    let base = 0;
    const start = this.windowStart();
    const at = this.changes.find(c => c.v === clientVersion);
    if (at && at.start === start) {
      let min = Infinity;
      for (const c of this.changes) if (c.v > clientVersion) min = Math.min(min, c.from);
      if (Number.isFinite(min)) base = Math.max(0, min - start);
    }
    const w = this.wireItems(base);
    base = Math.min(base, w.total);
    return { version: this.version, total: w.total, base, chat: this.summary(), detail: this.detail(), items: w.items };
  }

  // ---- presentation ----

  summary() {
    let preview = '';
    for (let i = this.items.length - 1; i >= 0 && !preview; i--) {
      const it = this.items[i];
      if (it.k === 'assistant' || it.k === 'user') preview = oneLine(it.t, 160);
    }
    const attention = this.items.some(it => it.k === 'perm' && it.st === 'pending');
    const modelRow = this.modelRow();
    return {
      id: this.id,
      title: this.title || 'New chat',
      provider: this.provider,
      providerLabel: 'Claude',
      cwd: this.cwd,
      folder: path.basename(this.cwd) || this.cwd,
      status: this.status,
      working: this.status === 'running',
      queued: this.queue.length > 0,
      pinned: this.pinned,
      model: modelRow?.displayName || this.model || 'Default',
      attention,
      messages: this.items.length,
      preview,
      mode: this.mode,
      modeLabel: MODE_LABELS[this.mode] || this.mode,
      effort: this.effort,
      fast: this.fast,
      canFast: !!modelRow?.supportsFastMode,
      interrupt: this.status === 'running',
      todosDone: this.todos.filter(t => t.s === 'completed').length,
      todosTotal: this.todos.length,
      updatedAt: this.updatedAt,
      authNeeded: this.authNeeded,
    };
  }

  modelRow() {
    const list = this.models || FALLBACK_MODELS;
    const want = this.model || 'default';
    return list.find(m => m.value === want) || list.find(m => m.resolvedModel === want) || null;
  }

  detail() {
    const fmt = n => n >= 1e6 ? (n / 1e6).toFixed(1) + 'M' : n >= 1e3 ? (n / 1e3).toFixed(1) + 'k' : String(n);
    const cost = this.usage.cost;
    const row = this.modelRow();
    return {
      todos: this.todos.map(t => ({ s: t.s, t: cap(t.t, 400) })),
      queue: this.queue.map((q, ord) => ({ ord, t: cap(q.text, 2000) })),
      files: this.files.slice(-60).map(f => ({ p: f.p, n: path.basename(f.p), w: f.w })),
      model: this.model,
      modelLabel: row?.displayName || this.model || 'Default',
      effort: this.effort,
      effortLabel: this.effort ? (EFFORT_LABELS[this.effort]?.[0] || this.effort) : 'Auto',
      mode: this.mode,
      modeLabel: MODE_LABELS[this.mode] || this.mode,
      fast: this.fast,
      canFast: !!row?.supportsFastMode,
      canFastNow: !!row?.supportsFastMode,
      tokensIn: this.usage.in,
      tokensOut: this.usage.out,
      tokensLabel: this.usage.in + this.usage.out > 0 ? `${fmt(this.usage.in)} in · ${fmt(this.usage.out)} out` : '',
      cost,
      costLabel: cost > 0 ? `$${cost.toFixed(cost < 1 ? 3 : 2)}` : '',
      canInterrupt: this.status === 'running',
      canSendQueuedNow: this.queue.length > 0,
      canSteer: this.status === 'running' && !!this.proc,
      status: this.status,
      authNeeded: this.authNeeded,
      sessionId: this.sessionId,
    };
  }

  options() {
    const models = (this.models || FALLBACK_MODELS).map(m => ({
      value: m.value, label: m.displayName || m.value, description: modelDescription(m), fast: !!m.supportsFastMode,
    }));
    const row = this.modelRow();
    const levels = row?.supportedEffortLevels || ['low', 'medium', 'high', 'xhigh', 'max'];
    const efforts = [{ value: null, label: 'Auto', description: 'Let the model decide how hard to think.', rank: 0, steps: levels.length }]
      .concat(levels.map((l, k) => ({ value: l, label: EFFORT_LABELS[l]?.[0] || l, description: EFFORT_LABELS[l]?.[1] || '', rank: k + 1, steps: levels.length })));
    return {
      models, efforts,
      commands: this.commands.slice(0, 200).map(c => ({ name: c.name, description: c.description || '', hint: c.argumentHint || '' })),
      model: this.model, effort: this.effort, mode: this.mode, fast: this.fast, canFast: !!row?.supportsFastMode, provider: this.provider,
    };
  }

  // ---- the Claude process ----

  cliMode() { return this.mode === 'auto' ? 'default' : this.mode; }

  startProcess() {
    if (this.proc) return;
    if (!claudePath()) { this.banner('error', 'Claude Code is not installed on this server.'); this.setStatus('error'); return; }
    const settings = { showThinkingSummaries: true };
    if (this.fast) { settings.fastMode = true; settings.fastModePerSessionOptIn = true; }
    const args = [
      '--output-format', 'stream-json', '--input-format', 'stream-json', '--verbose',
      '--permission-prompt-tool', 'stdio', '--setting-sources=user,project,local',
      '--permission-mode', this.cliMode(), '--include-partial-messages',
      '--thinking-display', 'summarized', '--settings', JSON.stringify(settings),
    ];
    if (this.model && this.model !== 'default') args.push('--model', this.model);
    if (this.effort) args.push('--effort', this.effort);
    if (this.sessionId) args.push('--resume', this.sessionId);
    let proc;
    try {
      const c = claudeCommand(args);
      proc = spawn(c.cmd, c.args, { cwd: this.cwd, env: claudeEnv(), stdio: ['pipe', 'pipe', 'pipe'] });
    } catch (e) {
      this.banner('error', `Could not start Claude Code: ${e.message}`);
      this.setStatus('error');
      return;
    }
    const session = { proc, reqSeq: 0, waiting: new Map(), stderr: '', initialized: false, exited: false, costSeen: 0 };
    this.proc = session;
    if (this.status !== 'running') this.setStatus('starting');
    log('INFO', `chat ${this.id}: claude started (pid ${proc.pid}${this.sessionId ? ', resume' : ''})`);
    proc.stdin.on('error', () => { /* the exit handler reports it */ });
    readline.createInterface({ input: proc.stdout, crlfDelay: Infinity }).on('line', line => {
      if (!line.trim() || this.proc !== session) return;
      let msg;
      try { msg = JSON.parse(line); } catch { return; }
      try { this.ingest(msg, session); } catch (e) { log('ERROR', `chat ${this.id} ingest: ${e.stack || e.message}`); }
    });
    proc.stderr.on('data', d => { session.stderr = (session.stderr + d.toString('utf8')).slice(-8000); });
    proc.on('exit', (code, signal) => this.onExit(session, code, signal));
    // A spawn failure raises 'error' and may never raise 'exit'; onExit ignores the second call if both arrive.
    proc.on('error', e => { session.stderr += `\n${e.message}`; if (!session.exited) this.onExit(session, -1, null); });
    this.control(session, { subtype: 'initialize' }).then(r => {
      session.initialized = true;
      const resp = r?.response || {};
      if (Array.isArray(resp.models) && resp.models.length) this.models = resp.models;
      if (Array.isArray(resp.commands)) this.commands = resp.commands;
      if (this.status === 'starting') this.setStatus(this.lastSent ? 'running' : 'idle');
      this.changedMeta();
    }).catch(() => { session.initialized = true; });
  }

  write(session, obj) {
    if (!session || session.exited) return false;
    try { session.proc.stdin.write(JSON.stringify(obj) + '\n'); return true; } catch { return false; }
  }

  control(session, request, timeoutMs = 60_000) {
    return new Promise((resolve, reject) => {
      const id = `vc_${++session.reqSeq}`;
      const timer = setTimeout(() => { session.waiting.delete(id); reject(new Error('timeout')); }, timeoutMs);
      session.waiting.set(id, { resolve: v => { clearTimeout(timer); resolve(v); }, reject: e => { clearTimeout(timer); reject(e); } });
      if (!this.write(session, { type: 'control_request', request_id: id, request })) {
        session.waiting.delete(id); clearTimeout(timer); reject(new Error('not running'));
      }
    });
  }

  onExit(session, code, signal) {
    if (session.exitHandled) return;
    session.exitHandled = true;
    session.exited = true;
    for (const w of session.waiting.values()) w.reject(new Error('exited'));
    session.waiting.clear();
    if (this.proc !== session) return;
    this.proc = null;
    this.streams.clear();
    this.cancelPending('The agent stopped.');
    for (const it of this.items) { if (it.live) { it.live = false; this.dirtyItem(it); } if (it.k === 'tool' && it.st === 'running') { it.st = 'done'; this.dirtyItem(it); } }
    log('INFO', `chat ${this.id}: claude exited (${signal || code})`);
    if (this.sleeping || this.status === 'closed') { this.sleeping = false; if (this.status !== 'closed') this.setStatus('sleeping'); return; }
    const wasRunning = this.status === 'running' || this.status === 'starting';
    const detail = tailText(session.stderr);
    if (code !== 0 || wasRunning) {
      this.banner('error', `Claude Code stopped${code != null ? ` (exit ${code})` : ''}${detail ? `: ${detail}` : '.'} Send a message to resume.`);
      this.setStatus('error');
    } else this.setStatus('sleeping');
  }

  setStatus(status) {
    if (this.status === status) return;
    this.status = status;
    this.dirtyTail();
    scheduleList();
    clearTimeout(this.idleTimer);
    if (status === 'idle') this.idleTimer = setTimeout(() => this.sleep('idle'), IDLE_SLEEP_MS);
  }

  /** Stops the process but keeps the conversation: the next message resumes it with --resume. */
  sleep(reason) {
    if (!this.proc || this.status === 'running' || this.pending.size) return;
    log('INFO', `chat ${this.id}: sleeping (${reason})`);
    this.sleeping = true;
    const p = this.proc;
    try { p.proc.stdin.end(); } catch { /* gone */ }
    setTimeout(() => { if (!p.exited) { try { p.proc.kill('SIGTERM'); } catch { /* gone */ } } }, 5000);
  }

  // ---- ingest ----

  ingest(m, session) {
    if (this.status === 'closed') return;
    if (DEBUG) log('DEBUG', `chat ${this.id} <- ${m.type}${m.subtype ? '/' + m.subtype : ''}${m.event ? '/' + m.event.type : ''} status=${this.status}`);
    switch (m.type) {
      case 'control_response': {
        const r = m.response || {};
        const w = session.waiting.get(r.request_id);
        if (w) { session.waiting.delete(r.request_id); if (r.subtype === 'success') w.resolve(r); else w.reject(new Error(str(r.error) || 'CLI error')); }
        return;
      }
      case 'control_request': return this.onControlRequest(m, session);
      case 'control_cancel_request': {
        const item = this.pending.get(m.request_id);
        if (item) { this.pending.delete(m.request_id); item.st = 'cancelled'; this.dirtyItem(item); scheduleList(); }
        return;
      }
      case 'system': return this.onSystem(m);
      case 'stream_event': return this.onStream(m);
      case 'assistant': if (!m.is_replay) this.onAssistant(m); return;
      case 'user': if (!m.is_replay) this.onUser(m); return;
      case 'result': return this.onResult(m, session);
      case 'rate_limit_event': {
        const info = m.rate_limit_info || {};
        if (info.status === 'rejected') this.banner('warn', `Usage limit reached${info.resetsAt ? ` · resets ${new Date(info.resetsAt * 1000).toLocaleString()}` : ''}.`);
        return;
      }
      default: return;
    }
  }

  onSystem(m) {
    switch (m.subtype) {
      case 'init':
        if (m.session_id) this.sessionId = m.session_id;
        if (this.status === 'starting') this.setStatus(this.lastSent ? 'running' : 'idle');
        // The CLI resets its mode after some re-inits; keep the one the user chose.
        if (m.permissionMode && m.permissionMode !== this.cliMode() && this.proc) {
          this.control(this.proc, { subtype: 'set_permission_mode', mode: this.cliMode() }).catch(() => {});
        }
        this.persistSoon();
        break;
      case 'compact_boundary': this.addItem({ k: 'divider', t: 'Context compacted' }); break;
      case 'api_retry': {
        const attempt = Number(m.retryAttempt || m.attempt || 0);
        const status = Number(m.status || 0);
        this.note = `retrying${attempt ? ` (attempt ${attempt})` : ''}${status === 429 ? ' · rate limited' : status >= 500 ? ' · overloaded' : ''}`;
        break;
      }
      case 'task_progress': case 'task_notification': case 'task_updated': {
        const tool = m.tool_use_id && this.tools.get(m.tool_use_id);
        if (tool) {
          const text = str(m.summary) || (m.last_tool_name ? `Using ${m.last_tool_name}` : '') || str(m.description);
          if (text) { tool.t = cap(text, RESULT_CAP); this.dirtyItem(tool); }
        }
        break;
      }
      default: break;
    }
  }

  streamKey(m) { return m.parent_tool_use_id || 'root'; }

  onStream(m) {
    if (m.parent_tool_use_id) return;    // subagent streaming stays inside its card
    const ev = m.event;
    if (!ev) return;
    const key = this.streamKey(m);
    switch (ev.type) {
      case 'message_start': this.streams.set(key, []); this.note = null; break;
      case 'content_block_start': {
        let st = this.streams.get(key);
        if (!st) { st = []; this.streams.set(key, st); }
        const idx = Number(ev.index ?? st.length);
        const cb = ev.content_block || {};
        let item = null;
        if (cb.type === 'text') item = this.addItem({ k: 'assistant', t: str(cb.text), live: true });
        else if (cb.type === 'thinking' || cb.type === 'redacted_thinking') item = this.addThinking({ k: 'thinking', t: str(cb.thinking), live: true });
        else if (cb.type === 'tool_use' || cb.type === 'server_tool_use' || cb.type === 'mcp_tool_use') {
          item = this.registerTool({ id: cb.id, name: cb.name, input: {} }, true);
        }
        while (st.length <= idx) st.push(null);
        st[idx] = item;
        break;
      }
      case 'content_block_delta': {
        const st = this.streams.get(key);
        const item = st && st[Number(ev.index ?? 0)];
        const d = ev.delta || {};
        if (!item) break;
        if (d.type === 'text_delta' && item.k === 'assistant') { item.t += str(d.text); this.dirtyItem(item); }
        else if (d.type === 'thinking_delta' && item.k === 'thinking' && d.thinking) { item.t += str(d.thinking); this.dirtyItem(item); }
        break;
      }
      case 'content_block_stop': {
        const st = this.streams.get(key);
        const item = st && st[Number(ev.index ?? 0)];
        if (item && item.live && (item.k === 'assistant' || item.k === 'thinking')) { item.live = false; this.dirtyItem(item); }
        break;
      }
      default: break;
    }
  }

  takeStreamed(key, kind) {
    const st = this.streams.get(key);
    if (!st) return null;
    const idx = st.findIndex(x => x && x.k === kind);
    if (idx < 0) return null;
    const item = st[idx];
    st[idx] = null;
    return item;
  }

  onAssistant(m) {
    const msg = m.message || {};
    const parent = m.parent_tool_use_id;
    if (parent) {
      // A subagent's own work: summarise it on the agent card rather than spilling it into the transcript.
      const tool = this.tools.get(parent);
      if (tool && Array.isArray(msg.content)) {
        const last = [...msg.content].reverse().find(b => b.type === 'tool_use' || b.type === 'text');
        if (last) { tool.t = cap(last.type === 'tool_use' ? `Using ${last.name}` : str(last.text), RESULT_CAP); this.dirtyItem(tool); }
      }
      return;
    }
    const key = 'root';
    if (m.error === 'authentication_failed') this.flagAuth();
    for (const block of Array.isArray(msg.content) ? msg.content : []) {
      if (!block) continue;
      if (block.type === 'text') {
        const text = str(block.text);
        if (/Not logged in/i.test(text)) this.flagAuth();
        const streamed = this.takeStreamed(key, 'assistant');
        if (streamed) { streamed.t = text; streamed.live = false; this.dirtyItem(streamed); }
        else if (text.trim()) this.addItem({ k: 'assistant', t: text });
      } else if (block.type === 'thinking' || block.type === 'redacted_thinking') {
        const text = str(block.thinking);
        const streamed = this.takeStreamed(key, 'thinking');
        if (streamed) { if (text) streamed.t = text; else if (!streamed.t && block.type === 'redacted_thinking') streamed.t = '(redacted)'; streamed.live = false; this.dirtyItem(streamed); }
        else if (text) this.addThinking({ k: 'thinking', t: text });
      } else if (block.type === 'tool_use' || block.type === 'server_tool_use' || block.type === 'mcp_tool_use') {
        const st = this.streams.get(key);
        if (st) { const i = st.findIndex(x => x && x.k === 'tool' && x._id === block.id); if (i >= 0) st[i] = null; }
        this.registerTool(block, false);
      } else if (block.type === 'web_search_tool_result' || block.type === 'web_fetch_tool_result') {
        const tool = this.tools.get(block.tool_use_id);
        if (tool) {
          const c = block.content;
          const err = c && !Array.isArray(c) && /_error$/.test(str(c.type));
          tool.t = err ? `Error: ${str(c.error_code) || 'request failed'}` : Array.isArray(c)
            ? c.filter(r => r.type === 'web_search_result').map(r => `- ${str(r.title)} (${str(r.url)})`).join('\n') : cap(resultText(c), RESULT_CAP);
          tool.err = !!err; tool.st = err ? 'error' : 'done';
          this.dirtyItem(tool);
        }
      }
    }
  }

  flagAuth() {
    if (this.authNeeded) return;
    this.authNeeded = true;
    statusCache = null;
    this.banner('auth', 'Claude is not signed in on this server. Open Server › Claude account to sign in, then send your message again.');
  }

  registerTool(block, streaming) {
    const id = str(block.id) || crypto.randomUUID();
    let item = this.tools.get(id);
    const name = str(block.name) || '?';
    const input = block.input && typeof block.input === 'object' ? block.input : {};
    if (!item) {
      item = { k: 'tool', _id: id, _name: name, n: name, st: 'running', sum: '', t: '', err: false, agent: name === 'Agent' || name === 'Task', add: 0, del: 0 };
      this.tools.set(id, item);
      if (!HIDDEN_TOOLS.has(name)) this.addItem(item);
    }
    if (!streaming || Object.keys(input).length) {
      item._input = input;
      item.sum = oneLine(toolSummary(name, input), 400);
      this.applyToolSideEffects(item, name, input);
      this.dirtyItem(item);
    }
    return item;
  }

  applyToolSideEffects(item, name, input) {
    // The CLI can deliver the same tool_use more than once (stream placeholder, then final message); count it once.
    const first = !item._applied;
    item._applied = true;
    if (name === 'Edit' || name === 'MultiEdit') {
      const edits = name === 'Edit' ? [input] : Array.isArray(input.edits) ? input.edits : [];
      const diff = [];
      for (const e of edits) { if (diff.length) diff.push({ s: 'ctx', t: '' }); diff.push(...diffLines(e.old_string, e.new_string)); }
      item.diff = diff.slice(0, 400);
      item.add = diff.filter(l => l.s === 'add').length;
      item.del = diff.filter(l => l.s === 'del').length;
    } else if (name === 'Write') {
      const lines = str(input.content).replace(/\r\n/g, '\n').split('\n');
      item.diff = lines.slice(0, 200).map(t => ({ s: 'add', t: t.length > 400 ? t.slice(0, 400) + '…' : t }));
      if (lines.length > 200) item.diff.push({ s: 'ctx', t: `… ${lines.length - 200} more lines` });
      item.add = str(input.content) ? lines.length : 0;
      item.del = 0;
    }
    if (FILE_EDIT_TOOLS.has(name) && first) {
      const file = str(input.file_path || input.notebook_path);
      if (file) {
        const full = path.resolve(this.cwd, file);
        const existing = this.files.find(f => f.p === full);
        if (existing) { existing.w++; this.files.splice(this.files.indexOf(existing), 1); this.files.push(existing); }
        else this.files.push({ p: full, w: 1 });
        if (this.files.length > 1000) this.files.shift();
      }
    }
    if (name === 'TodoWrite' && Array.isArray(input.todos)) {
      this.todos = input.todos.map(t => ({ s: str(t.status) || 'pending', t: str(t.status) === 'in_progress' && t.activeForm ? str(t.activeForm) : str(t.content || t.subject) }));
      this.dirtyTail();
    } else if (name === 'TaskCreate') {
      if (!this.taskIds.has(item._id)) {
        const key = `new:${++this.taskSeq}`;
        this.taskIds.set(item._id, key);
        const todo = { key, s: 'pending', t: str(input.subject) || 'Task', subject: str(input.subject), active: str(input.activeForm) };
        this.tasks.set(key, todo);
        this.todos.push(todo);
      } else {
        const todo = this.tasks.get(this.taskIds.get(item._id));
        if (todo) { todo.subject = str(input.subject) || todo.subject; todo.active = str(input.activeForm) || todo.active; todo.t = todo.subject; }
      }
      this.dirtyTail();
    } else if (name === 'TaskUpdate' && input.taskId != null) {
      const tid = String(input.taskId);
      let todo = this.tasks.get(tid);
      if (!todo) {
        if (input.status === 'deleted') return;
        const orphans = [...this.tasks.values()].filter(t => t.key.startsWith('new:') && t.adoptFailed);
        if (orphans.length === 1) { todo = orphans[0]; this.tasks.delete(todo.key); todo.key = tid; this.tasks.set(tid, todo); }
        else { todo = { key: tid, s: 'pending', t: `Task #${tid}`, subject: `Task #${tid}`, active: '' }; this.tasks.set(tid, todo); this.todos.push(todo); }
      }
      if (input.subject) todo.subject = str(input.subject);
      if (input.activeForm) todo.active = str(input.activeForm);
      if (input.status === 'deleted') { this.todos = this.todos.filter(t => t !== todo); this.tasks.delete(todo.key); }
      else if (input.status) todo.s = str(input.status);
      todo.t = todo.s === 'in_progress' && todo.active ? todo.active : (todo.subject || `Task #${tid}`);
      this.dirtyTail();
    }
  }

  onUser(m) {
    const content = m.message?.content;
    if (Array.isArray(content) && content.some(b => b && b.type === 'tool_result')) {
      for (const b of content) {
        if (!b || b.type !== 'tool_result') continue;
        const tool = this.tools.get(b.tool_use_id);
        if (!tool) continue;
        const isErr = b.is_error === true;
        const text = resultText(b.content);
        if (isErr) { tool.t = cap(text, RESULT_CAP); tool.err = true; }
        else if (!tool.err && !tool.agent) tool.t = cap(text, RESULT_CAP);
        else if (tool.agent && !tool.err) tool.t = cap(text, RESULT_CAP);
        tool.st = tool.err ? 'error' : 'done';
        if (tool._name === 'TaskCreate' && !isErr) this.adoptTaskId(tool, text);
        this.dirtyItem(tool);
      }
      return;
    }
    if (m.parent_tool_use_id || m.isSynthetic) return;
    const text = typeof content === 'string' ? content : Array.isArray(content) ? content.filter(b => b && b.type === 'text').map(b => str(b.text)).join('\n') : '';
    const trimmed = text.trim();
    if (!trimmed) return;
    if (/^\[Request interrupted by user/.test(trimmed)) return;
    if (trimmed.startsWith('<')) {
      const out = /<local-command-stdout>([\s\S]*?)<\/local-command-stdout>/.exec(text);
      const inner = (out ? out[1] : '').replace(/\u001b\[[0-9;]*m/g, '').trim();
      if (inner) this.addItem(inner.length < 100 ? { k: 'divider', t: inner } : { k: 'assistant', t: cap(inner, TEXT_CAP) });
      return;
    }
    // Our own prompt coming back: already in the transcript from send().
    if (this.lastSent && trimmed === this.lastSent.trim()) return;
    if (/Not logged in/i.test(text)) this.flagAuth();
  }

  adoptTaskId(tool, text) {
    const key = this.taskIds.get(tool._id);
    const todo = key && this.tasks.get(key);
    if (!todo) return;
    const m = /[Tt]ask #(\d+)/.exec(text) || /"(?:taskId|task_id|id)"\s*:\s*"?(\d+)"?/.exec(text) || (/^\d{1,18}$/.test(text.trim()) ? [null, text.trim()] : null);
    if (!m) { todo.adoptFailed = true; return; }
    const real = m[1];
    if (real === key) return;
    this.tasks.delete(key);
    todo.key = real;
    const existing = this.tasks.get(real);
    if (existing && existing !== todo) this.todos = this.todos.filter(t => t !== existing);
    this.tasks.set(real, todo);
    this.taskIds.set(tool._id, real);
  }

  onResult(m, session) {
    if (m.parent_tool_use_id && this.tools.has(m.parent_tool_use_id)) return;
    const u = m.usage || {};
    const tin = (Number(u.input_tokens) || 0) + (Number(u.cache_creation_input_tokens) || 0) + (Number(u.cache_read_input_tokens) || 0);
    const tout = Number(u.output_tokens) || 0;
    this.usage.in += tin;
    this.usage.out += tout;
    // total_cost_usd is this process's running total; a resumed chat is a new process, so add only the growth.
    if (session && typeof m.total_cost_usd === 'number') {
      const grew = m.total_cost_usd - session.costSeen;
      if (grew > 0) this.usage.cost += grew;
      session.costSeen = m.total_cost_usd;
    }
    this.streams.clear();
    for (const it of this.items) if (it.live) { it.live = false; this.dirtyItem(it); }
    const interrupted = this.interrupting;
    this.interrupting = false;
    // The CLI's own "[Request interrupted by user]" line is dropped above; without a marker a cut-off answer reads
    // as a finished one. A turn that completed just before Stop landed reports success and gets no marker.
    if (interrupted && (m.is_error || m.subtype !== 'success')) this.addItem({ k: 'divider', t: 'Stopped' });
    if (m.is_error && !interrupted && m.subtype !== 'error_during_execution') {
      const detail = str(m.result) || (Array.isArray(m.errors) ? m.errors.join('; ') : '');
      if (/Not logged in|authentication|invalid api key|OAuth token/i.test(detail)) this.flagAuth();
      else if (detail) this.banner('error', cap(detail, 2000));
    } else if (!m.is_error) {
      if (this.authNeeded) { this.authNeeded = false; scheduleList(); }
    }
    this.lastSent = null;
    this.note = null;
    this.setStatus(m.is_error && !interrupted && m.subtype !== 'error_during_execution' ? 'error' : 'idle');
    this.persistSoon();
    // Next queued prompt, if any. Errors pause the queue so a broken login does not burn through it, and so does
    // Stop: the user asked the agent to halt, not to move on to the next thing.
    if (this.queue.length && this.status === 'idle' && !interrupted) {
      const next = this.queue.shift();
      this.dirtyTail();
      this.dispatch(next.text, next.images);
    }
  }

  // ---- permissions ----

  onControlRequest(m, session) {
    const req = m.request || {};
    const id = m.request_id;
    if (req.subtype !== 'can_use_tool') {
      this.write(session, { type: 'control_response', response: { subtype: 'error', request_id: id, error: `Unsupported control request: ${req.subtype}` } });
      return;
    }
    const name = str(req.tool_name) || '?';
    const input = req.input && typeof req.input === 'object' ? req.input : {};
    const interactive = name === 'AskUserQuestion' || name === 'ExitPlanMode';
    const allow = () => this.respond(session, id, { behavior: 'allow', updatedInput: input }, req.tool_use_id);
    if (!interactive) {
      if (this.mode === 'acceptEdits' && FILE_EDIT_TOOLS.has(name)) return allow();
      if (this.mode === 'auto') {
        const cmd = name === 'Bash' ? str(input.command) : '';
        if (!cmd || !DANGEROUS.some(rx => rx.test(cmd))) return allow();
      }
    }
    const kind = name === 'AskUserQuestion' ? 'question' : name === 'ExitPlanMode' ? 'plan' : 'perm';
    const item = {
      k: 'perm', id, n: name, kind, st: 'pending',
      sum: name === 'Bash' ? str(input.description) : ['Edit', 'MultiEdit', 'Write', 'Read'].includes(name) ? str(input.file_path) : '',
      t: kind === 'plan' ? cap(str(input.plan), 6000)
        : name === 'Bash' ? cap(str(input.command), 4000)
          : name === 'Write' ? cap(str(input.content), 2500) : cap(JSON.stringify(input, null, 2), 2500),
      always: Array.isArray(req.permission_suggestions) && req.permission_suggestions.length > 0,
      _input: input, _suggestions: req.permission_suggestions || null, _toolUseId: req.tool_use_id || null, _session: true,
    };
    if (name === 'Edit' || name === 'MultiEdit') {
      const edits = name === 'Edit' ? [input] : Array.isArray(input.edits) ? input.edits : [];
      item.diff = edits.flatMap((e, k) => (k ? [{ s: 'ctx', t: '' }] : []).concat(diffLines(e.old_string, e.new_string))).slice(0, 400);
    }
    if (kind === 'question') {
      item.questions = (Array.isArray(input.questions) ? input.questions : []).map(q => {
        const options = Array.isArray(q.options) ? q.options : [];
        return {
          q: str(q.question), multi: !!q.multiSelect,
          options: options.map(o => typeof o === 'string' ? o : str(o && o.label)),
          // Parallel to options, so a phone that only reads labels keeps working. Claude puts the trade-off of each
          // choice here ("Faster, but adds a dependency"); without it a phone user picks between bare labels.
          descs: options.map(o => (o && typeof o === 'object' ? str(o.description) : '')),
        };
      });
    }
    this.pending.set(id, item);
    this.addItem(item);
    scheduleList();
  }

  respond(session, requestId, result, toolUseId) {
    if (toolUseId) result.toolUseID = toolUseId;
    this.write(session, { type: 'control_response', response: { subtype: 'success', request_id: requestId, response: result } });
  }

  takePending(requestId, kind) {
    const item = this.pending.get(String(requestId || ''));
    if (!item || item.st !== 'pending' || (kind && item.kind !== kind)) fail(404, 'That request is no longer waiting.');
    if (!this.proc) fail(409, 'The agent is not running any more.');
    this.pending.delete(item.id);
    return item;
  }

  answerPermission(body) {
    const item = this.takePending(body.requestId);
    if (body.allow) {
      const result = { behavior: 'allow', updatedInput: item._input };
      if (body.always && Array.isArray(item._suggestions) && item._suggestions.length) result.updatedPermissions = item._suggestions;
      item.st = 'allow';
      this.respond(this.proc, item.id, result, item._toolUseId);
    } else {
      item.st = 'deny';
      this.respond(this.proc, item.id, { behavior: 'deny', message: 'Denied from the phone.', interrupt: false }, item._toolUseId);
    }
    this.dirtyItem(item);
    scheduleList();
    return { ok: true };
  }

  answerQuestion(body) {
    const item = this.takePending(body.requestId, 'question');
    const answers = {};
    const given = Array.isArray(body.answers) ? body.answers : [];
    for (const q of item.questions || []) {
      const a = given.find(x => x && x.q === q.q);
      const chosen = (a && Array.isArray(a.choices) ? a.choices.map(str).filter(Boolean) : []);
      if (a && str(a.custom).trim()) chosen.push(str(a.custom).trim());
      answers[q.q] = chosen.join(', ');
    }
    item.st = 'allow';
    this.respond(this.proc, item.id, { behavior: 'allow', updatedInput: { ...item._input, answers } }, item._toolUseId);
    this.dirtyItem(item);
    scheduleList();
    return { ok: true };
  }

  decidePlan(body) {
    const item = this.takePending(body.requestId, 'plan');
    if (body.approve) {
      item.st = 'allow';
      this.respond(this.proc, item.id, { behavior: 'allow', updatedInput: item._input }, item._toolUseId);
      this.setMode(body.autoAccept ? 'acceptEdits' : 'default');
    } else {
      item.st = 'deny';
      let msg = 'Stay in plan mode - the user wants to keep refining the plan.';
      if (str(body.feedback).trim()) msg += `\n\nUser feedback: ${str(body.feedback).trim()}`;
      this.respond(this.proc, item.id, { behavior: 'deny', message: msg, interrupt: false }, item._toolUseId);
    }
    this.dirtyItem(item);
    scheduleList();
    return { ok: true };
  }

  cancelPending(reason) {
    for (const item of this.pending.values()) { item.st = 'cancelled'; this.dirtyItem(item); }
    this.pending.clear();
    scheduleList();
  }

  // ---- transcript helpers ----

  addItem(item) {
    this.items.push(item);
    this.dirty(this.items.length - 1);
    return item;
  }

  addThinking(item) { return this.addItem(item); }

  banner(level, text) { this.addItem({ k: 'banner', level, t: cap(text, 2000) }); }

  // ---- actions from the phone ----

  send(body) {
    const text = str(body.text);
    const images = Array.isArray(body.images) ? body.images.slice(0, 6) : [];
    if (!text.trim() && !images.length) fail(400, 'Type a message first.');
    if (text.length > 200_000) fail(400, 'That message is too long.');
    for (const img of images) {
      if (!img || !/^image\/(png|jpeg|gif|webp)$/.test(str(img.type)) || typeof img.data !== 'string' || img.data.length > 14_000_000) {
        fail(400, 'Images must be PNG, JPEG, GIF or WebP under 10 MB.');
      }
    }
    if (this.status === 'closed') fail(409, 'This chat was closed.');
    if (this.status === 'running') {
      if (body.steer && this.proc) {
        // Claude folds a message sent mid-turn into the running turn at its next step.
        this.addItem({ k: 'user', t: cap(text, TEXT_CAP), att: images.length, steer: true });
        this.write(this.proc, { type: 'user', message: { role: 'user', content: this.content(text, images) }, parent_tool_use_id: null, session_id: this.sessionId || undefined });
        return { ok: true, steered: true };
      }
      this.queue.push({ text, images });
      this.dirtyTail();
      scheduleList();
      this.persistSoon();
      return { ok: true, queued: true };
    }
    this.dispatch(text, images);
    return { ok: true };
  }

  content(text, images) {
    if (!images || !images.length) return text;
    const blocks = images.map(img => ({ type: 'image', source: { type: 'base64', media_type: img.type, data: img.data } }));
    if (text.trim()) blocks.push({ type: 'text', text });
    return blocks;
  }

  dispatch(text, images) {
    if (DEBUG) log('DEBUG', `chat ${this.id} dispatch (status=${this.status}, queue=${this.queue.length})`);
    if (!this.title) { this.title = oneLine(text, 60) || 'New chat'; scheduleList(); }
    this.authNeeded = false;
    this.addItem({ k: 'user', t: cap(text, TEXT_CAP), att: images ? images.length : 0 });
    this.lastSent = text;
    if (!this.proc) this.startProcess();
    if (!this.proc) return;
    this.setStatus('running');
    this.write(this.proc, { type: 'user', message: { role: 'user', content: this.content(text, images) }, parent_tool_use_id: null, ...(this.sessionId ? { session_id: this.sessionId } : {}) });
    this.persistSoon();
  }

  stop() {
    if (!this.proc || this.status !== 'running') { this.setStatus(this.proc ? 'idle' : this.status); return; }
    this.interrupting = true;
    this.cancelPending('Stopped.');
    this.control(this.proc, { subtype: 'interrupt' }, 15_000).catch(() => {
      // An unresponsive CLI is stopped the hard way; the next message resumes the session.
      if (this.proc) { try { this.proc.proc.kill('SIGTERM'); } catch { /* gone */ } }
    });
  }

  setModel(model) {
    if (model != null) {
      const list = this.models || FALLBACK_MODELS;
      if (!list.some(m => m.value === model)) fail(400, 'That model is not available for this chat.');
    }
    this.model = model && model !== 'default' ? model : null;
    if (this.proc) this.control(this.proc, { subtype: 'set_model', model: this.model || 'default', effort: this.effort }).catch(() => {});
    if (this.fast && !this.modelRow()?.supportsFastMode) this.setFast(false);
    this.changedMeta();
    return { ok: true };
  }

  setEffort(effort) {
    const row = this.modelRow();
    const levels = row?.supportedEffortLevels || ['low', 'medium', 'high', 'xhigh', 'max'];
    if (effort != null && !levels.includes(effort)) fail(400, 'That effort level is not available for this chat.');
    this.effort = effort || null;
    if (this.proc) {
      this.control(this.proc, { subtype: 'set_model', model: this.model || 'default', effort: this.effort }).catch(() => {});
      this.control(this.proc, { subtype: 'apply_flag_settings', settings: { effortLevel: this.effort, ultracode: false } }).catch(() => {});
    }
    this.changedMeta();
    return { ok: true };
  }

  setMode(mode) {
    if (!MODES.includes(mode)) fail(400, 'unknown mode');
    this.mode = mode;
    if (this.proc) this.control(this.proc, { subtype: 'set_permission_mode', mode: this.cliMode() }).catch(() => {});
    this.changedMeta();
    return { ok: true };
  }

  setFast(on) {
    if (on && !this.modelRow()?.supportsFastMode) fail(400, 'Fast mode is not available on this model.');
    this.fast = !!on;
    if (this.proc) this.control(this.proc, { subtype: 'apply_flag_settings', settings: { fastMode: this.fast } }).catch(() => {});
    this.changedMeta();
    return { ok: true };
  }

  queueAction(ord, action) {
    if (!Number.isInteger(ord) || ord < 0 || ord >= this.queue.length) fail(404, 'That queued message is gone.');
    if (action === 'cancel') {
      this.queue.splice(ord, 1);
    } else if (action === 'send') {
      const [entry] = this.queue.splice(ord, 1);
      if (this.status === 'running' && this.proc) {
        this.addItem({ k: 'user', t: cap(entry.text, TEXT_CAP), att: entry.images ? entry.images.length : 0, steer: true });
        this.write(this.proc, { type: 'user', message: { role: 'user', content: this.content(entry.text, entry.images) }, parent_tool_use_id: null });
      } else this.dispatch(entry.text, entry.images);
    } else fail(400, 'unknown action');
    this.dirtyTail();
    scheduleList();
    this.persistSoon();
    return { ok: true };
  }

  rename(title) {
    const t = title.trim();
    if (!t) fail(400, 'Give the chat a name.');
    this.title = t.slice(0, 120);
    this.changedMeta();
    return { ok: true };
  }

  closeChat() {
    this.status = 'closed';
    this.queue = [];
    this.cancelPending('Closed.');
    if (this.proc) { try { this.proc.proc.stdin.end(); } catch { /* gone */ } const p = this.proc; setTimeout(() => { if (!p.exited) try { p.proc.kill('SIGTERM'); } catch { /* gone */ } }, 3000); }
    this.dirtyTail();
    scheduleList();
    this.persistNow();
  }

  deleteChat() {
    this.closeChat();
    chats.delete(this.id);
    try { fs.rmSync(path.join(P.chats, `${this.id}.json`), { force: true }); } catch { /* gone */ }
    scheduleList();
  }
}

/** The wire form of one transcript row: internal fields (prefixed _) never leave the server. */
function wire(it, ord) {
  const o = {};
  for (const [k, v] of Object.entries(it)) if (!k.startsWith('_') && v !== undefined) o[k] = v;
  if (ord !== undefined && ord !== null) o.ord = ord;
  return o;
}

function restoreChats() {
  ensureDir(P.chats);
  for (const file of fs.readdirSync(P.chats)) {
    if (!file.endsWith('.json')) continue;
    const data = readJson(path.join(P.chats, file), null);
    if (!data || !data.id || !data.cwd) continue;
    const chat = new Chat(data);
    chats.set(chat.id, chat);
  }
  log('INFO', `restored ${chats.size} chat(s)`);
}

// ---------------------------------------------------------------------------------------------------------------
// entry points
// ---------------------------------------------------------------------------------------------------------------

/** Creates or refreshes config + identity. Only `init` applies its flags; `add-device --name` names the phone. */
function initServer(applyFlags = false) {
  ensureDir(DATA);
  const cfg = readJson(P.config, {});
  if (applyFlags && ARGS.port) cfg.port = Number(ARGS.port);
  if (!cfg.port) cfg.port = DEFAULT_PORT;
  if (applyFlags && ARGS.workspace) cfg.workspace = path.resolve(String(ARGS.workspace));
  if (!cfg.workspace) cfg.workspace = path.join(os.homedir(), 'projects');
  if (applyFlags && ARGS.name) cfg.name = String(ARGS.name).slice(0, 60);
  if (!cfg.name) cfg.name = os.hostname();
  if (!cfg.host) cfg.host = '127.0.0.1';
  if (!MODES.includes(cfg.defaultMode)) cfg.defaultMode = 'default';
  if (!cfg.created) cfg.created = new Date().toISOString();
  writeJson(P.config, cfg);
  ensureDir(cfg.workspace);
  const identity = loadOrCreateIdentity();
  return { cfg, identity };
}

function printInfo(cfg, identity) {
  const spki = spkiOf(identity.publicKey);
  process.stdout.write(JSON.stringify({
    ok: true, version: VERSION, protocol: PROTOCOL, port: cfg.port, host: cfg.host, workspace: cfg.workspace, name: cfg.name,
    serverKey: spki.toString('base64'), serverKeyFingerprint: fingerprint(spki), user: os.userInfo().username, home: os.homedir(),
    devices: loadDevices().length,
  }) + '\n');
}

function main() {
  const cmd = ARGS._[0] || 'serve';
  if (cmd === 'version') { process.stdout.write(VERSION + '\n'); return; }
  if (cmd === 'init') { const { cfg, identity } = initServer(true); printInfo(cfg, identity); return; }
  if (cmd === 'info') { const { cfg, identity } = initServer(); printInfo(cfg, identity); return; }
  if (cmd === 'add-device') {
    initServer();
    const fp = addDevice(ARGS.key, ARGS.name);
    process.stdout.write(JSON.stringify({ ok: true, device: fp }) + '\n');
    return;
  }
  if (cmd === 'serve') {
    const { identity } = initServer();
    CONFIG = loadConfig();
    IDENTITY = identity;
    if (process.getuid && process.getuid() === 0) log('WARN', 'Use a dedicated unprivileged account for coding sessions.');
    restoreChats();
    startListener(CONFIG, IDENTITY);
    const shutdown = sig => {
      log('INFO', `shutting down (${sig})`);
      for (const chat of chats.values()) { chat.persistNow(); if (chat.proc) try { chat.proc.proc.kill('SIGTERM'); } catch { /* gone */ } }
      setTimeout(() => process.exit(0), 300);
    };
    process.on('SIGTERM', () => shutdown('SIGTERM'));
    process.on('SIGINT', () => shutdown('SIGINT'));
    process.on('uncaughtException', e => log('ERROR', `uncaught: ${e.stack || e.message}`));
    process.on('unhandledRejection', e => log('ERROR', `unhandled: ${e && (e.stack || e.message)}`));
    return;
  }
  process.stderr.write(`unknown command: ${cmd}\n`);
  process.exit(2);
}

module.exports = { serverHandshake, verifyClient, Cipher, Reader, MAGIC, PROTOCOL, CLIENT_SIG_CONTEXT, SERVER_SIG_CONTEXT, KEY_C2S, KEY_S2C, spkiOf, fingerprint, p256, diffLines, Chat, wire };

if (require.main === module) main();
