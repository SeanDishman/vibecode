'use strict';
/*
 * Reference client for the VIBECODE-VPS/1 protocol - the same steps the Android app performs, in Node, so the
 * server can be tested end to end and the Kotlin implementation has something to be checked against.
 */
const crypto = require('crypto');
const net = require('net');
const S = require('../payload/vps/vibecode-server.js');

const u16 = n => { const b = Buffer.alloc(2); b.writeUInt16BE(n); return b; };
const sha256 = (...p) => { const h = crypto.createHash('sha256'); p.forEach(x => h.update(x)); return h.digest(); };

class Client {
  /**
   * @param {object} o host, port, serverKey (base64 SPKI the phone pinned), deviceKey (private KeyObject),
   *                   name, tamper (test hook: 'record' flips a ciphertext bit in the auth record)
   */
  static connect(o) {
    return new Promise((resolve, reject) => {
      const sock = net.connect(o.port, o.host || '127.0.0.1');
      const c = new Client(sock);
      let buf = Buffer.alloc(0);
      let stage = 'hello';
      const eph = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
      const ephSpki = S.spkiOf(eph.publicKey);
      const ch = Buffer.concat([S.MAGIC, u16(ephSpki.length), ephSpki, crypto.randomBytes(32)]);
      const timer = setTimeout(() => { sock.destroy(); reject(new Error('handshake timeout')); }, 8000);
      sock.on('error', e => { clearTimeout(timer); reject(e); });
      sock.on('close', () => { c.closed = true; for (const p of c.pending.values()) p.reject(new Error('closed')); c.pending.clear(); if (stage !== 'ready') { clearTimeout(timer); reject(new Error(c.denied || 'closed during handshake')); } c.onClose?.(); });
      sock.on('data', chunk => {
        buf = Buffer.concat([buf, chunk]);
        try {
          if (stage === 'hello') {
            const r = { off: 0 };
            const need = n => { if (buf.length < r.off + n) throw new Error('more'); const s = buf.subarray(r.off, r.off + n); r.off += n; return s; };
            let parsed;
            try {
              const magic = need(S.MAGIC.length);
              if (!magic.equals(S.MAGIC)) throw new Error('bad magic');
              const sEph = need(need(2).readUInt16BE(0));
              const sRandom = need(32);
              const sId = need(need(2).readUInt16BE(0));
              const sh0End = r.off;
              const sig = need(need(2).readUInt16BE(0));
              parsed = { sEph, sRandom, sId, sh0: buf.subarray(0, sh0End), sig, full: buf.subarray(0, r.off) };
            } catch (e) { if (e.message === 'more') return; throw e; }
            buf = buf.subarray(parsed.full.length);
            if (o.serverKey && !parsed.sId.equals(Buffer.from(o.serverKey, 'base64'))) throw new Error('server key mismatch');
            const sIdKey = S.p256(parsed.sId);
            if (!crypto.verify('sha256', Buffer.concat([S.SERVER_SIG_CONTEXT, ch, parsed.sh0]), sIdKey, parsed.sig)) throw new Error('bad server signature');
            const th = sha256(ch, parsed.full);
            const shared = crypto.diffieHellman({ privateKey: eph.privateKey, publicKey: S.p256(parsed.sEph) });
            const c2s = Buffer.from(crypto.hkdfSync('sha256', shared, th, S.KEY_C2S, 32));
            const s2c = Buffer.from(crypto.hkdfSync('sha256', shared, th, S.KEY_S2C, 32));
            c.cipher = new S.Cipher(c2s, s2c);
            const devicePub = S.spkiOf(crypto.createPublicKey(o.deviceKey));
            const proof = o.wrongProof ? crypto.randomBytes(32) : th;
            const sigC = crypto.sign('sha256', Buffer.concat([S.CLIENT_SIG_CONTEXT, proof]), o.deviceKey);
            let rec = c.cipher.seal(Buffer.from(JSON.stringify({ t: 'hello', device: devicePub.toString('base64'), sig: sigC.toString('base64'), name: o.name || 'test', app: 'test' })));
            if (o.tamper === 'record') { rec = Buffer.from(rec); rec[rec.length - 3] ^= 1; }
            sock.write(rec);
            stage = 'auth';
          }
          while (buf.length >= 4) {
            const len = buf.readUInt32BE(0);
            if (buf.length < 4 + len) return;
            const header = buf.subarray(0, 4);
            const body = buf.subarray(4, 4 + len);
            buf = buf.subarray(4 + len);
            const msg = JSON.parse(c.cipher.open(header, body).toString('utf8'));
            if (stage === 'auth') {
              if (msg.t === 'welcome') { stage = 'ready'; clearTimeout(timer); c.welcome = msg.server; resolve(c); }
              else { c.denied = msg.error || 'denied'; }
              continue;
            }
            c.onMessage(msg);
          }
        } catch (e) { clearTimeout(timer); sock.destroy(); reject(e); }
      });
      sock.write(ch);
    });
  }

  constructor(sock) { this.sock = sock; this.seq = 0; this.pending = new Map(); this.messages = []; this.closed = false; }

  onMessage(msg) {
    this.messages.push(msg);
    if ((msg.t === 'res' || msg.t === 'pong') && this.pending.has(msg.id)) {
      const p = this.pending.get(msg.id);
      this.pending.delete(msg.id);
      p.resolve(msg.t === 'res' ? { s: msg.s, b: msg.b } : { s: 200, b: {} });
    }
  }

  send(obj) { this.sock.write(this.cipher.seal(Buffer.from(JSON.stringify(obj)))); }

  request(m, p, b) {
    const id = ++this.seq;
    return new Promise((resolve, reject) => {
      if (this.closed) { reject(new Error('closed')); return; }
      this.pending.set(id, { resolve, reject });
      this.send({ t: 'req', id, m, p, b: b || null });
    });
  }

  async ok(m, p, b) {
    const r = await this.request(m, p, b);
    if (r.s !== 200) throw Object.assign(new Error(`${m} ${p} -> ${r.s}: ${r.b && r.b.error}`), { status: r.s, body: r.b });
    return r.b;
  }

  close() { this.sock.destroy(); }
}

module.exports = { Client };
