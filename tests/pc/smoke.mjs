import { SecureWS } from './securews.mjs';
// Smoke test for the PC Remote server: HTTP, UDP discovery, WebSocket auth, mouse move, screen frame.
// Usage: node smoke.mjs [password]
import dgram from 'node:dgram';
import crypto from 'node:crypto';

const base = 'http://127.0.0.1:47800';
const password = process.argv[2];
const ok = (cond, msg) => { console.log(`${cond ? 'PASS' : 'FAIL'}  ${msg}`); if (!cond) process.exitCode = 1; };

const info = await (await fetch(`${base}/info`)).json();
ok(info.id && info.name, `/info -> ${JSON.stringify(info)}`);

const page = await (await fetch(`${base}/install`, { headers: { 'user-agent': 'Mozilla/5.0 (Linux; Android 14)' } })).text();
ok(page.includes('PC Remote') && page.includes(info.name), '/install renders for Android');

// UDP discovery
const disc = await new Promise((resolve) => {
  const s = dgram.createSocket('udp4');
  const t = setTimeout(() => { s.close(); resolve(null); }, 2000);
  s.on('message', (m) => { clearTimeout(t); s.close(); resolve(JSON.parse(m.toString())); });
  s.send('PCREMOTE_DISCOVER', 47801, '127.0.0.1');
});
ok(disc && disc.t === 'pc' && disc.id === info.id, `discovery -> ${JSON.stringify(disc)}`);

// WebSocket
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
ok(ch.t === 'challenge' && ch.nonce, `challenge (pw=${ch.pw})`);

if (ch.pw) {
  send({ t: 'auth', dev: 'smoke', mac: 'deadbeef' });
  const d = JSON.parse(await next(8000));
  ok(d.t === 'denied', 'wrong password is denied');
  const key = crypto.createHash('sha256').update(`${ch.id}:${password}`).digest();
  send({ t: 'auth', dev: 'smoke-test', mac: crypto.createHmac('sha256', key).update(ch.nonce).digest('hex') });
} else {
  send({ t: 'auth', dev: 'smoke-test' });
}
const welcome = JSON.parse(await next(8000));
ok(welcome.t === 'welcome', `welcome -> screen=${welcome.screen} monitors=${JSON.stringify(welcome.monitors)}`);

send({ t: 'm', dx: 5, dy: 0 });
send({ t: 'm', dx: -5, dy: 0 });
send({ t: 'ping' });
ok(JSON.parse(await next()).t === 'pong', 'commands processed (mouse moved 5px and back)');

send({ t: 'scr', on: true, w: 800, q: 50 });
const scr = JSON.parse(await next());
ok(scr.t === 'scr' && scr.on, `screen started ${scr.w}x${scr.h}`);
const t0 = Date.now();
let frames = 0, bytes = 0;
while (Date.now() - t0 < 2000) {
  const f = await next();
  if (f instanceof ArrayBuffer) {
    const b = new Uint8Array(f);
    if (frames === 0) ok(b[0] === 0xff && b[1] === 0xd8, `first frame is a JPEG (${b.length} bytes)`);
    frames++; bytes += b.length;
    send({ t: 'ack' });
  }
}
ok(frames > 5, `${frames} frames in 2s (${Math.round(bytes / frames / 1024)} KB avg)`);
send({ t: 'scr', on: false });
send({ t: 'bye' });
ws.close();
setTimeout(() => process.exit(), 300);
