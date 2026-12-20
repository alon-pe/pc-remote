import { SecureWS } from './securews.mjs';
// 1.2.12: a phone sends a file to the PC (the same "file" / "fchunk" / "fend" steps as PC to PC).
// Needs the test copy started with PCREMOTE_TEST_FILES_APPROVE=yes (answers the first-time question).
// Checks the welcome announces files, the file is saved intact in Documents\PcRemote, then deletes it.
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };

const ws = new SecureWS('ws://127.0.0.1:47800/ws');
const queue = []; let waiter = null;
ws.onmessage = (e) => { queue.push(JSON.parse(e.data)); if (waiter) { const w = waiter; waiter = null; w(); } };
const next = async (t, ms = 15000) => {
  const end = Date.now() + ms;
  for (;;) {
    const i = queue.findIndex((m) => m.t === t);
    if (i >= 0) return queue.splice(i, 1)[0];
    if (Date.now() > end) throw new Error(`timeout waiting for ${t}`);
    await Promise.race([new Promise((r) => (waiter = r)), new Promise((r) => setTimeout(r, 200))]);
  }
};
await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
const send = (o) => ws.send(JSON.stringify(o));
send({ t: 'hi' });
await next('challenge');
send({ t: 'auth', dev: 'files-test phone', pid: 'phone-files-test', recv: ['files'] });
const w = await next('welcome');
check(w.keys?.includes('files') && w.keys?.includes('text'), `welcome announces files and links (${JSON.stringify(w.keys)})`);

const data = crypto.randomBytes(200 * 1024 + 123);
const name = `pcremote-phone-test-${process.pid}.bin`;
send({ t: 'file', id: 1, name, size: data.length });
let m = await next('fack', 100000);
check(m.seq === -1, 'PC accepted the file');
const chunk = 48 * 1024;
let seq = 0;
for (let off = 0; off < data.length; off += chunk, seq++) {
  send({ t: 'fchunk', id: 1, seq, data: data.subarray(off, off + chunk).toString('base64') });
  m = await next('fack');
  if (m.seq !== seq) { check(false, `ack for piece ${seq} (got ${m.seq})`); break; }
}
send({ t: 'fend', id: 1 });
m = await next('fdone');
check(m.ok === true && typeof m.path === 'string', `saved: ${m.path}`);
const saved = m.path && fs.existsSync(m.path) ? fs.readFileSync(m.path) : null;
check(saved && Buffer.compare(saved, data) === 0, `file intact (${data.length} bytes)`);
if (m.path) try { fs.unlinkSync(m.path); } catch {}
check(path.basename(path.dirname(m.path ?? '')) === 'PcRemote' && /Documents/i.test(m.path ?? ''), 'in Documents\\PcRemote');

ws.close();
console.log(failed ? `${failed} FAILED` : 'all passed');
setTimeout(() => process.exit(failed ? 1 : 0), 200);
