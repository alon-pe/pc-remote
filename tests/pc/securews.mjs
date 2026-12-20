// Drop-in replacement for WebSocket that speaks PC Remote protocol v2 (encrypted), so the existing tests keep
// working: they still send {"t":"hi"} and plain JSON and receive JSON strings / ArrayBuffer frames.
import crypto from 'node:crypto';

export class SecureWS {
  constructor(url, { expectFp = null, plain = false, showAsking = false } = {}) {
    this.ws = new WebSocket(url);
    this.ws.binaryType = 'arraybuffer';
    this.plain = plain;
    this.showAsking = showAsking; // 1.2.14: the PC's "asking" (it asks its user first) is hidden unless a test wants it
    this.expectFp = expectFp;
    this.ecdh = crypto.createECDH('prime256v1'); this.ecdh.generateKeys();
    this.epk = this.ecdh.getPublicKey();
    this.sendCtr = [0n, 0n]; this.lastRecv = [-1n, -1n];
    this.onmessage = null; this.onclose = null; this.onopen = null; this.onerror = null;
    this.ws.onopen = (e) => this.onopen?.(e);
    this.ws.onerror = (e) => this.onerror?.(e);
    this.ws.onclose = (e) => this.onclose?.(e);
    this.ws.onmessage = (e) => this._recv(e.data);
  }
  set binaryType(_) {}
  get readyState() { return this.ws.readyState; }

  send(data) {
    if (typeof data !== 'string') throw new Error('tests only send JSON strings');
    const obj = JSON.parse(data);
    if (!this.keys) {
      if (obj.t === 'hi' && !this.plain) { obj.v = 2; obj.epk = this.epk.toString('base64'); }
      this.ws.send(JSON.stringify(obj));
      return;
    }
    this.ws.send(this._seal(0, Buffer.from(data, 'utf8')));
  }
  close() { this.ws.close(); }

  _recv(data) {
    if (typeof data === 'string') {
      const m = JSON.parse(data);
      if (m.t === 'challenge' && m.epk) this._handshake(m);
      this.onmessage?.({ data });
      return;
    }
    const b = Buffer.from(data);
    if (!this.keys || b[0] !== 0x45) return;
    const stream = b[1], pt = this._open(stream, b.subarray(2));
    if (!pt) { this.badBlobs = (this.badBlobs ?? 0) + 1; return; }
    if (stream === 0) {
      const text = pt.toString('utf8');
      if (!this.showAsking && text.startsWith('{"t":"asking"')) return;
      this.onmessage?.({ data: text });
      return;
    }
    this.onmessage?.({ data: pt.buffer.slice(pt.byteOffset, pt.byteOffset + pt.length) });
  }

  _handshake(m) {
    const pcEpk = Buffer.from(m.epk, 'base64');
    const idk = crypto.createPublicKey({ key: Buffer.from(m.idk, 'base64'), format: 'der', type: 'spki' });
    const msg = Buffer.from(`pcremote-hs|${this.epk.toString('base64')}|${m.epk}`, 'utf8');
    this.hsigValid = crypto.verify('sha256', msg, idk, Buffer.from(m.hsig, 'base64'));
    this.fp = crypto.createHash('sha256').update(Buffer.from(m.idk, 'base64')).digest('hex');
    if (!this.hsigValid || (this.expectFp && this.fp !== this.expectFp)) { this.refused = true; this.ws.close(); return; }
    const shared = this.ecdh.computeSecret(pcEpk);
    const salt = crypto.createHash('sha256').update(Buffer.concat([this.epk, pcEpk])).digest();
    const okm = Buffer.from(crypto.hkdfSync('sha256', shared, salt, Buffer.from('pcremote-v2 keys'), 64));
    this.keys = { up: okm.subarray(0, 32), down: okm.subarray(32) };
  }

  _nonce(stream, ctr) { const n = Buffer.alloc(12); n[0] = stream; n.writeBigUInt64BE(ctr, 4); return n; }

  _seal(stream, pt, ctrOverride) {
    const ctr = ctrOverride ?? this.sendCtr[stream]++;
    const c = crypto.createCipheriv('aes-256-gcm', this.keys.up, this._nonce(stream, ctr));
    c.setAAD(Buffer.from([1, stream]));
    const ct = Buffer.concat([c.update(pt), c.final()]);
    const head = Buffer.alloc(10); head[0] = 0x45; head[1] = stream; head.writeBigUInt64BE(ctr, 2);
    return Buffer.concat([head, ct, c.getAuthTag()]);
  }

  /** Test helpers: send raw sealed bytes (for replay / tamper tests). */
  sealRaw(obj, ctrOverride) { return this._seal(0, Buffer.from(JSON.stringify(obj)), ctrOverride); }
  sendRaw(buf) { this.ws.send(buf); }
  /** A binary packet on the frame stream (what a phone sharing its screen sends). */
  sendFrame(buf) { this.ws.send(this._seal(1, buf)); }

  _open(stream, blob) {
    if (blob.length < 24) return null;
    const ctr = blob.readBigUInt64BE(0);
    if (ctr <= this.lastRecv[stream]) return null;
    try {
      const d = crypto.createDecipheriv('aes-256-gcm', this.keys.down, this._nonce(stream, ctr));
      d.setAAD(Buffer.from([2, stream]));
      d.setAuthTag(blob.subarray(blob.length - 16));
      const pt = Buffer.concat([d.update(blob.subarray(8, blob.length - 16)), d.final()]);
      this.lastRecv[stream] = ctr;
      return pt;
    } catch { return null; }
  }
}
