'use strict';
/*
 * End-to-end tests for vibecode-server.js: real process, real sockets, real crypto, scripted Claude CLI.
 * Run: node --test server/test/server.test.js
 */
const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('crypto');
const fs = require('fs');
const os = require('os');
const path = require('path');
const net = require('net');
const { spawn, execFileSync } = require('child_process');
const { Client } = require('./client.js');

const SERVER = path.resolve(__dirname, '../payload/vps/vibecode-server.js');
const FAKE = path.resolve(__dirname, 'fake-claude.js');
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'vibecode-vps-test-'));
const data = path.join(root, 'data');
const workspace = path.join(root, 'workspace');
const stateFile = path.join(root, 'fake-state.json');
const argsLog = path.join(root, 'fake-args.log');
const port = 40000 + crypto.randomInt(20000);
const env = { ...process.env, VIBECODE_CLAUDE: FAKE, FAKE_CLAUDE_STATE: stateFile, FAKE_CLAUDE_ARGS_LOG: argsLog };
for (const k of Object.keys(env)) if (k.startsWith('CLAUDE_CODE_') || k === 'CLAUDECODE' || k === 'ANTHROPIC_API_KEY') delete env[k];

const device = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
const stranger = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
const second = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
const spki = k => k.export({ type: 'spki', format: 'der' }).toString('base64');
let serverKey;
let server;

function cli(...args) {
  return JSON.parse(execFileSync(process.execPath, [SERVER, ...args, '--data', data], { env, encoding: 'utf8' }).trim().split('\n').pop());
}

function startServer() {
  server = spawn(process.execPath, [SERVER, 'serve', '--data', data], { env, stdio: ['ignore', 'ignore', 'pipe'] });
  if (process.env.VIBECODE_TEST_DEBUG) server.stderr.pipe(process.stderr); else server.stderr.resume();
  return waitForPort();
}

async function waitForPort(p = port) {
  for (let i = 0; i < 100; i++) {
    const ok = await new Promise(r => { const s = net.connect(p, '127.0.0.1'); s.on('connect', () => { s.destroy(); r(true); }); s.on('error', () => r(false)); });
    if (ok) return;
    await new Promise(r => setTimeout(r, 100));
  }
  throw new Error('server did not start');
}

async function stopServer() {
  if (!server || server.exitCode !== null) return;
  const exited = new Promise(r => server.once('exit', r));
  server.kill('SIGTERM');
  await exited;
}

const connect = (o = {}) => Client.connect({ port, serverKey, deviceKey: device.privateKey, ...o });

/** Polls a chat's transcript (applying incremental splices exactly as the phone does) until pred passes. */
async function until(c, chatId, pred, timeoutMs = 15000, view = { v: -1, items: [] }) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const r = await c.ok('GET', `/api/chats/${chatId}/messages?v=${view.v}&wait=2`);
    if (!r.unchanged) {
      assert.ok(r.base >= 0 && r.base <= view.items.length, `base ${r.base} within ${view.items.length}`);
      assert.equal(r.items.length, r.total - r.base);
      view.items = view.items.slice(0, r.base).concat(r.items);
      view.v = r.version;
      view.chat = r.chat;
      view.detail = r.detail;
      view.lastBase = r.base;
    }
    if (pred(view)) return view;
  }
  throw new Error('condition not met; items=' + JSON.stringify(view.items.map(i => [i.k, i.st, (i.t || '').slice(0, 40)])));
}

const lastAssistant = v => [...v.items].reverse().find(i => i.k === 'assistant');
const pendingPerm = v => v.items.find(i => i.k === 'perm' && i.st === 'pending');
const idle = v => v.chat && !v.chat.working && v.chat.status !== 'starting';

test.before(async () => {
  const info = cli('init', '--port', String(port), '--workspace', workspace, '--name', 'test-box');
  assert.equal(info.ok, true);
  assert.equal(info.port, port);
  serverKey = info.serverKey;
  assert.equal(cli('add-device', '--key', spki(device.publicKey), '--name', 'Pixel Test').ok, true);
  // Re-running init must keep the identity: other phones have it pinned.
  assert.equal(cli('init', '--port', String(port)).serverKey, serverKey);
  await startServer();
});

test.after(async () => {
  await stopServer();
  // On Windows kill() is TerminateProcess, so a scripted CLI the server had running (cwd inside root) outlives it
  // for a moment until its stdin closes; until then Windows refuses to delete the folder. Retry instead of failing.
  await fs.promises.rm(root, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 });
});

test('the private key never leaves the server and the identity file is private', () => {
  const st = fs.statSync(path.join(data, 'identity.pem'));
  if (process.platform !== 'win32') assert.equal(st.mode & 0o077, 0, 'identity.pem must be 0600');
  const devices = JSON.parse(fs.readFileSync(path.join(data, 'devices.json'), 'utf8')).devices;
  assert.equal(devices.length, 1);
  assert.deepEqual(Object.keys(devices[0]).sort(), ['added', 'key', 'name']);
  assert.equal(devices[0].key, spki(device.publicKey), 'only the public key is stored');
});

test('an unknown device is refused and nothing it sends is executed', async () => {
  await assert.rejects(connect({ deviceKey: stranger.privateKey }), /not authorised/);
});

test('a proof over the wrong transcript is refused', async () => {
  await assert.rejects(connect({ wrongProof: true }), /not authorised/);
});

test('a tampered record kills the connection', async () => {
  await assert.rejects(connect({ tamper: 'record' }), /closed during handshake|ECONNRESET/);
});

test('the phone rejects a server presenting a different identity', async () => {
  await assert.rejects(connect({ serverKey: spki(stranger.publicKey) }), /server key mismatch/);
});

test('garbage on the port is dropped without a reply', async () => {
  const reply = await new Promise(resolve => {
    const s = net.connect(port, '127.0.0.1', () => s.write('GET / HTTP/1.1\r\nHost: x\r\n\r\n'));
    let got = Buffer.alloc(0);
    s.on('data', d => { got = Buffer.concat([got, d]); });
    s.on('close', () => resolve(got));
    s.on('error', () => resolve(got));
  });
  assert.equal(reply.length, 0);
});

test('authorised device: server info, devices and sign-in flow', async () => {
  const c = await connect();
  try {
    assert.equal(c.welcome.name, 'test-box');
    const info = await c.ok('GET', '/api/server');
    assert.equal(info.version.length > 0, true);
    assert.equal(info.claude.installed, true);
    assert.equal(info.claude.loggedIn, false);
    const devs = await c.ok('GET', '/api/devices');
    assert.equal(devs.devices.length, 1);
    assert.equal(devs.devices[0].current, true);

    const start = await c.ok('POST', '/api/claude/login', { method: 'claudeai' });
    assert.match(start.url, /^https:\/\/claude\.com\/cai\/oauth\/authorize\?/);
    const bad = await c.request('POST', '/api/claude/login/code', { loginId: start.loginId, code: 'wrong#abc' });
    assert.equal(bad.s, 400);
    const again = await c.ok('POST', '/api/claude/login', { method: 'claudeai' });
    const good = await c.ok('POST', '/api/claude/login/code', { loginId: again.loginId, code: 'good-code#abc' });
    assert.equal(good.status.loggedIn, true);

    const key = await c.request('POST', '/api/claude/apikey', { key: 'not-a-key' });
    assert.equal(key.s, 400);
  } finally { c.close(); }
});

let chatId;
let cwd;

test('folders: create, list, reject unsafe names', async () => {
  const c = await connect();
  try {
    const made = await c.ok('POST', '/api/folders/new', { name: 'demo', git: false });
    cwd = made.cwd;
    fs.writeFileSync(path.join(cwd, 'hello.txt'), 'hello\nworld\n');
    const list = await c.ok('GET', '/api/folders');
    assert.ok(list.folders.some(f => f.cwd === cwd && f.name === 'demo'));
    for (const name of ['../escape', '.hidden', 'a/b', '']) {
      assert.equal((await c.request('POST', '/api/folders/new', { name })).s, 400, name);
    }
    assert.equal((await c.request('POST', '/api/folders/new', { name: 'demo' })).s, 409);
  } finally { c.close(); }
});

test('chat: streaming reply, thinking, usage and incremental fetch', async () => {
  const c = await connect();
  try {
    chatId = (await c.ok('POST', '/api/chats/new', { cwd, provider: 'claude', mode: 'default' })).id;
    const opts = await c.ok('GET', `/api/chats/${chatId}/options`);
    assert.ok(opts.models.length >= 1);
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'hello there' });
    const v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Hi! You said: hello there');
    assert.ok(v.items.some(i => i.k === 'user' && i.t === 'hello there' && i.ord === 0));
    assert.ok(v.items.some(i => i.k === 'thinking' && i.t.includes('greeting')));
    assert.ok(v.detail.tokensIn > 0 && v.detail.tokensLabel.includes('in'));
    assert.equal(v.chat.title, 'hello there');
    assert.ok(!v.items.some(i => Object.keys(i).some(k => k.startsWith('_'))), 'no internal fields on the wire');

    // The CLI's own model list is in by now. Mythos arrives with a blank description; the phone gets one with its price.
    const live = await c.ok('GET', `/api/chats/${chatId}/options`);
    assert.equal(live.models.find(m => m.value === 'claude-mythos-5-2')?.description,
      "Fable 5.2's twin for verified organizations ($8/$40 per Mtok)");
    assert.equal(live.models.find(m => m.value === 'opus')?.description, 'Opus 5.5', "the CLI's own description is kept");

    // A second turn must arrive as a splice, not a whole new transcript, and still equal a fresh fetch.
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'again' });
    const after = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Hi! You said: again', 15000, v);
    assert.ok(after.lastBase > 0, 'incremental update');
    const fresh = await c.ok('GET', `/api/chats/${chatId}/messages?v=-1&wait=0`);
    assert.deepEqual(after.items, fresh.items);

    const list = await c.ok('GET', '/api/chats?v=-1&wait=0');
    const row = list.chats.find(x => x.id === chatId);
    assert.equal(row.preview, 'Hi! You said: again');
  } finally { c.close(); }
});

test('long polls wake on change instead of waiting out their timeout', async () => {
  const c = await connect();
  try {
    const now = await c.ok('GET', `/api/chats/${chatId}/messages?v=-1&wait=0`);
    const t0 = Date.now();
    const poll = c.ok('GET', `/api/chats/${chatId}/messages?v=${now.version}&wait=20`);
    await new Promise(r => setTimeout(r, 300));
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'wake up' });
    const r = await poll;
    assert.equal(r.unchanged, undefined);
    assert.ok(Date.now() - t0 < 5000, 'woke early');
    await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Hi! You said: wake up');
  } finally { c.close(); }
});

test('Ask mode: edit permission with diff, allow always, files touched', async () => {
  const c = await connect();
  try {
    await c.ok('POST', `/api/chats/${chatId}/mode`, { mode: 'default' });
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'please edit the file' });
    const v = await until(c, chatId, x => !!pendingPerm(x));
    const perm = pendingPerm(v);
    assert.equal(perm.n, 'Edit');
    assert.equal(perm.always, true);
    assert.ok(perm.diff.some(l => l.s === 'add' && l.t === 'there'));
    const list = await c.ok('GET', '/api/chats?v=-1&wait=0');
    assert.equal(list.chats.find(x => x.id === chatId).attention, true);
    await c.ok('POST', `/api/chats/${chatId}/permission`, { requestId: perm.id, allow: true, always: true });
    const done = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Edited hello.txt.', 15000, v);
    assert.equal(done.items.find(i => i.k === 'perm' && i.id === perm.id).st, 'allow');
    const tool = done.items.find(i => i.k === 'tool' && i.n === 'Edit');
    assert.equal(tool.st, 'done');
    assert.equal(tool.add, 1);
    assert.ok(done.detail.files.some(f => f.n === 'hello.txt'));
    // Answering twice is refused rather than writing a second response into the CLI.
    assert.equal((await c.request('POST', `/api/chats/${chatId}/permission`, { requestId: perm.id, allow: false })).s, 404);
  } finally { c.close(); }
});

test('Auto mode: routine commands run, dangerous ones ask, deny is honoured', async () => {
  const c = await connect();
  try {
    await c.ok('POST', `/api/chats/${chatId}/mode`, { mode: 'auto' });
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'run something safe' });
    let v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Listed.');
    assert.ok(!v.items.some(i => i.k === 'perm' && i.n === 'Bash'), 'safe command was not shown as a permission');
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'do something danger' });
    v = await until(c, chatId, x => !!pendingPerm(x), 15000, v);
    const perm = pendingPerm(v);
    assert.equal(perm.n, 'Bash');
    assert.equal(perm.t, 'rm -rf build/');
    await c.ok('POST', `/api/chats/${chatId}/permission`, { requestId: perm.id, allow: false });
    await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Not deleted.', 15000, v);
  } finally { c.close(); }
});

test('questions and plans', async () => {
  const c = await connect();
  try {
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'ask me a question' });
    let v = await until(c, chatId, x => pendingPerm(x)?.kind === 'question');
    const q = pendingPerm(v);
    assert.deepEqual(q.questions, [{ q: 'Which colour?', multi: false, options: ['Red', 'Blue'], descs: ['warm', 'cool'] }]);
    await c.ok('POST', `/api/chats/${chatId}/answer`, { requestId: q.id, answers: [{ q: 'Which colour?', choices: ['Blue'], custom: '' }] });
    v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'You picked Blue.', 15000, v);
    // The tool card names the question rather than dumping the tool's JSON input.
    assert.equal(v.items.find(i => i.k === 'tool' && i.n === 'AskUserQuestion')?.sum, 'Which colour?');

    await c.ok('POST', `/api/chats/${chatId}/mode`, { mode: 'plan' });
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'make a plan' });
    v = await until(c, chatId, x => pendingPerm(x)?.kind === 'plan', 15000, v);
    const plan = pendingPerm(v);
    assert.match(plan.t, /Fix the bug/);
    await c.ok('POST', `/api/chats/${chatId}/plan`, { requestId: plan.id, approve: true, autoAccept: true });
    v = await until(c, chatId, x => idle(x) && /Plan approved/.test(lastAssistant(x)?.t || ''), 15000, v);
    assert.equal(v.detail.mode, 'acceptEdits');
  } finally { c.close(); }
});

test('task list follows TaskCreate/TaskUpdate, including the CLI-assigned ids', async () => {
  const c = await connect();
  try {
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'track a todo list' });
    const v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Tasks recorded.');
    assert.deepEqual(v.detail.todos, [{ s: 'completed', t: 'Write tests' }, { s: 'pending', t: 'Ship it' }]);
    assert.ok(!v.items.some(i => i.k === 'tool' && i.n === 'TaskUpdate'), 'status flips are not cards');
  } finally { c.close(); }
});

test('queue while working, stop keeps the queue, steering folds into the turn', async () => {
  const c = await connect();
  try {
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'slow job' });
    let v = await until(c, chatId, x => x.chat?.working === true);
    const queued = await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'after that' });
    assert.equal(queued.queued, true);
    v = await until(c, chatId, x => x.items.some(i => i.k === 'queued' && i.t === 'after that'), 15000, v);
    await c.ok('POST', `/api/chats/${chatId}/stop`);
    v = await until(c, chatId, x => idle(x), 15000, v);
    assert.ok(v.items.some(i => i.k === 'queued'), 'Stop does not flush the queue');
    assert.ok(v.items.some(i => i.k === 'divider' && i.t === 'Stopped'), 'a stopped turn is marked as stopped');
    await c.ok('POST', `/api/chats/${chatId}/queue`, { ord: 0, action: 'send' });
    v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Hi! You said: after that', 15000, v);
    assert.ok(!v.items.some(i => i.k === 'queued'));

    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'slow again' });
    v = await until(c, chatId, x => x.chat?.working === true, 15000, v);
    const steered = await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'use tabs', steer: true });
    assert.equal(steered.steered, true);
    v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Also noted: use tabs', 15000, v);
    assert.ok(v.items.some(i => i.k === 'user' && i.steer === true && i.t === 'use tabs'));
  } finally { c.close(); }
});

test('images are passed to the CLI as content blocks', async () => {
  const c = await connect();
  try {
    const png = Buffer.from('89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000d4944415478da63f8ffff3f0005fe02fea7d6a4c10000000049454e44ae426082', 'hex');
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'what is this', images: [{ type: 'image/png', data: png.toString('base64') }] });
    const v = await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Hi! You said: what is this [1 image(s)]');
    assert.ok(v.items.some(i => i.k === 'user' && i.att === 1));
    assert.equal((await c.request('POST', `/api/chats/${chatId}/send`, { text: 'x', images: [{ type: 'text/html', data: 'aaaa' }] })).s, 400);
  } finally { c.close(); }
});

test('session controls: model, effort, fast, rename, pin', async () => {
  const c = await connect();
  try {
    await c.ok('POST', `/api/chats/${chatId}/model`, { model: 'sonnet' });
    assert.equal((await c.request('POST', `/api/chats/${chatId}/model`, { model: 'gpt-9' })).s, 400);
    await c.ok('POST', `/api/chats/${chatId}/effort`, { effort: 'high' });
    assert.equal((await c.request('POST', `/api/chats/${chatId}/effort`, { effort: 'ludicrous' })).s, 400);
    assert.equal((await c.request('POST', `/api/chats/${chatId}/fast`, { on: true })).s, 400, 'Sonnet has no fast mode');
    await c.ok('POST', `/api/chats/${chatId}/model`, { model: 'opus' });
    await c.ok('POST', `/api/chats/${chatId}/fast`, { on: true });
    await c.ok('POST', `/api/chats/${chatId}/title`, { title: 'Renamed chat' });
    await c.ok('POST', `/api/chats/${chatId}/pin`);
    const v = await c.ok('GET', `/api/chats/${chatId}/messages?v=-1&wait=0`);
    assert.equal(v.detail.model, 'opus');
    assert.equal(v.detail.effort, 'high');
    assert.equal(v.detail.fast, true);
    assert.equal(v.chat.title, 'Renamed chat');
    assert.equal(v.chat.pinned, true);
  } finally { c.close(); }
});

test('file viewer reads project files but never the server secrets', async () => {
  const c = await connect();
  try {
    const f = await c.ok('GET', `/api/files?path=hello.txt&cwd=${encodeURIComponent(cwd)}`);
    assert.equal(f.text, 'hello\nworld\n');
    const secret = await c.request('GET', `/api/files?path=${encodeURIComponent(path.join(data, 'identity.pem'))}`);
    assert.equal(secret.s, 403);
    if (process.platform !== 'win32') {
      fs.symlinkSync(path.join(data, 'identity.pem'), path.join(cwd, 'innocent.txt'));
      assert.equal((await c.request('GET', `/api/files?path=innocent.txt&cwd=${encodeURIComponent(cwd)}`)).s, 403);
    }
  } finally { c.close(); }
});

test('self-update refuses a script whose checksum does not match', async () => {
  const c = await connect();
  try {
    const script = fs.readFileSync(SERVER);
    const r = await c.request('POST', '/api/server/update', { script: script.toString('base64'), sha256: '00'.repeat(32) });
    assert.equal(r.s, 400);
  } finally { c.close(); }
});

test('self-update installs a valid script, restarts, and comes back on the new version', async () => {
  // A private copy with its own data and port: an update rewrites the running script, which must not be this repo's.
  const dir = path.join(root, 'update');
  const copy = path.join(dir, 'vibecode-server.js');
  const updData = path.join(dir, 'data');
  const updPort = port + 1;
  fs.mkdirSync(dir, { recursive: true });
  fs.copyFileSync(SERVER, copy);
  const admin = (...args) => JSON.parse(execFileSync(process.execPath, [copy, ...args, '--data', updData], { env, encoding: 'utf8' }).trim().split('\n').pop());
  const info = admin('init', '--port', String(updPort), '--workspace', workspace, '--name', 'update-box');
  admin('add-device', '--key', spki(device.publicKey), '--name', 'Pixel Test');
  // INVOCATION_ID makes it restart the way it does under systemd (exit 75 for Restart=always) rather than respawning.
  const start = () => {
    const p = spawn(process.execPath, [copy, 'serve', '--data', updData], { env: { ...env, INVOCATION_ID: 'test' }, stdio: ['ignore', 'ignore', 'pipe'] });
    p.stderr.resume();
    return p;
  };
  const open = () => Client.connect({ port: updPort, serverKey: info.serverKey, deviceKey: device.privateKey });
  const next = fs.readFileSync(SERVER, 'utf8').replace(/const VERSION = '[0-9.]+'/, "const VERSION = '9.9.9'");
  assert.match(next, /const VERSION = '9\.9\.9'/);

  let proc = start();
  try {
    await waitForPort(updPort);
    const exited = new Promise(r => proc.once('exit', code => r(code)));
    const c = await open();
    try {
      const r = await c.ok('POST', '/api/server/update', { script: Buffer.from(next).toString('base64'), sha256: crypto.createHash('sha256').update(next).digest('hex') });
      assert.equal(r.restarting, true);
    } finally { c.close(); }
    assert.equal(await exited, 75);
    assert.equal(fs.readFileSync(copy, 'utf8'), next);
    assert.deepEqual(fs.readdirSync(dir).sort(), ['data', 'vibecode-server.js'], 'no temp file left behind');

    proc = start();
    await waitForPort(updPort);
    const c2 = await open();
    try { assert.equal((await c2.ok('GET', '/api/server')).version, '9.9.9'); } finally { c2.close(); }
  } finally {
    if (proc.exitCode === null) { const gone = new Promise(r => proc.once('exit', r)); proc.kill('SIGTERM'); await gone; }
  }
});

test('chats survive a restart and resume their Claude session', async () => {
  await stopServer();
  await startServer();
  const c = await connect();
  try {
    const list = await c.ok('GET', '/api/chats?v=-1&wait=0');
    const row = list.chats.find(x => x.id === chatId);
    assert.ok(row, 'chat restored');
    assert.equal(row.working, false);
    fs.writeFileSync(argsLog, '');
    await c.ok('POST', `/api/chats/${chatId}/send`, { text: 'still there?' });
    await until(c, chatId, x => idle(x) && lastAssistant(x)?.t === 'Hi! You said: still there?');
    const launched = fs.readFileSync(argsLog, 'utf8').trim().split('\n').map(l => JSON.parse(l));
    assert.ok(launched.some(a => a.includes('--resume')), 'resumed with --resume');
  } finally { c.close(); }
});

test('revoking a device closes its live connection and it cannot come back', async () => {
  const c = await connect();
  try {
    cli('add-device', '--key', spki(second.publicKey), '--name', 'Second');
    const other = await connect({ deviceKey: second.privateKey, name: 'second' });
    const closed = new Promise(r => { other.onClose = r; });
    const list = await c.ok('GET', '/api/devices');
    const target = list.devices.find(d => !d.current);
    await c.ok('POST', '/api/devices/remove', { id: target.id });
    await closed;
    assert.ok(other.messages.some(m => m.t === 'bye' && m.reason === 'revoked'));
    await assert.rejects(connect({ deviceKey: second.privateKey }), /not authorised/);
  } finally { c.close(); }
});
