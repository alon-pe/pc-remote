import { SecureWS } from './securews.mjs';
// H.264 screen video over Wi-Fi: negotiation, packet format, flow control, keyframe on request, JPEG fallback.
// Usage: node video.mjs [password]
import crypto from 'node:crypto';

const password = process.argv[2];
const ok = (cond, msg) => { console.log(`${cond ? 'PASS' : 'FAIL'}  ${msg}`); if (!cond) process.exitCode = 1; };

const ws = new SecureWS(`ws://127.0.0.1:47800/ws`);
ws.binaryType = 'arraybuffer';
const queue = [];
let waiter = null;
ws.onmessage = (e) => { queue.push(e.data); if (waiter) { const w = waiter; waiter = null; w(); } };
const next = async (ms = 5000) => {
  if (!queue.length) await Promise.race([new Promise((r) => (waiter = r)), new Promise((_, j) => setTimeout(() => j(new Error('timeout')), ms))]);
  return queue.shift();
};
await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
const send = (o) => ws.send(JSON.stringify(o));

send({ t: 'hi' });
const ch = JSON.parse(await next());
if (ch.pw) {
  const key = crypto.createHash('sha256').update(`${ch.id}:${password}`).digest();
  send({ t: 'auth', dev: 'video-test', mac: crypto.createHmac('sha256', key).update(ch.nonce).digest('hex') });
} else {
  send({ t: 'auth', dev: 'video-test' });
}
const welcome = JSON.parse(await next(8000));
ok(welcome.t === 'welcome', 'signed in');

/** NAL unit types in an Annex-B access unit. */
function nalTypes(b) {
  const out = [];
  for (let i = 0; i + 3 < b.length; i++) {
    if (b[i] === 0 && b[i + 1] === 0 && b[i + 2] === 1) { out.push(b[i + 3] & 0x1f); i += 2; }
  }
  return out;
}

async function nextJson(type, ms = 8000) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    const m = await next(end - Date.now());
    if (typeof m === 'string') { const o = JSON.parse(m); if (o.t === type) return o; }
  }
  throw new Error(`no ${type}`);
}

// ---- video
send({ t: 'scr', on: true, w: 1280, q: 60, vc: ['h264'], vfps: 30 });
const scr = await nextJson('scr');
ok(scr.on && scr.codec === 'h264', `screen started as ${scr.codec} ${scr.w}x${scr.h}`);

let packets = 0, bytes = 0, keys = 0, first = null, w = 0, h = 0;
const t0 = Date.now();
// Wiggle the pointer so the picture keeps changing.
const wiggle = setInterval(() => { send({ t: 'm', dx: 3, dy: 0 }); send({ t: 'm', dx: -3, dy: 0 }); }, 30);
while (Date.now() - t0 < 3000) {
  const m = await next(3000);
  if (typeof m === 'string') continue;
  const b = new Uint8Array(m);
  if (b[0] !== 0x56) { ok(false, `unexpected binary packet starting ${b[0]}`); break; }
  const dv = new DataView(m);
  w = dv.getUint16(2); h = dv.getUint16(4);
  const au = b.subarray(6);
  if (!first) first = { key: b[1] & 1, nals: nalTypes(au) };
  if (b[1] & 1) keys++;
  packets++; bytes += au.length;
  send({ t: 'ack' });
}
clearInterval(wiggle);
ok(first && first.key === 1 && first.nals.includes(7) && first.nals.includes(8) && first.nals.includes(5),
  `first packet is a keyframe with SPS/PPS/IDR (NALs ${first && first.nals.join(',')})`);
ok(w === 1280 && h === 800 || (w <= 1280 && w % 2 === 0 && h % 2 === 0), `video size ${w}x${h}`);
ok(packets >= 20, `${packets} packets in 3 s (${(bytes * 8 / 3 / 1e6).toFixed(2)} Mbit/s, ${keys} keyframes)`);

// ---- flow control: stop acking, the PC must stop after a few packets
let unacked = 0;
const t1 = Date.now();
const wiggle2 = setInterval(() => { send({ t: 'm', dx: 3, dy: 0 }); send({ t: 'm', dx: -3, dy: 0 }); }, 30);
while (Date.now() - t1 < 1500) {
  try { const m = await next(1500 - (Date.now() - t1)); if (typeof m !== 'string') unacked++; } catch { break; }
}
ok(unacked <= 4, `without acks the PC holds back (${unacked} packets sent)`);

// ---- keyframe on request (also releases the stall after 2 s)
queue.length = 0;
send({ t: 'kf' });
for (let i = 0; i < 4; i++) send({ t: 'ack' });
let gotKey = false;
const t2 = Date.now();
while (Date.now() - t2 < 3000 && !gotKey) {
  try {
    const m = await next(3000);
    if (typeof m === 'string') continue;
    const b = new Uint8Array(m);
    if (b[1] & 1) gotKey = nalTypes(b.subarray(6)).includes(5);
    send({ t: 'ack' });
  } catch { break; }
}
clearInterval(wiggle2);
ok(gotKey, 'a keyframe follows a "kf" request');
send({ t: 'scr', on: false });

// ---- old phones (no "vc") still get JPEG pictures
await new Promise((r) => setTimeout(r, 300));
queue.length = 0;
send({ t: 'scr', on: true, w: 800, q: 50 });
const scr2 = await nextJson('scr');
let jpeg = false;
for (let i = 0; i < 10 && !jpeg; i++) {
  const m = await next(3000);
  if (typeof m === 'string') continue;
  const b = new Uint8Array(m);
  jpeg = b[0] === 0xff && b[1] === 0xd8;
  send({ t: 'ack' });
}
ok(scr2.codec === 'jpeg' && jpeg, 'without "vc" the PC sends JPEG pictures');
send({ t: 'scr', on: false });
ws.close();
setTimeout(() => process.exit(), 200);
