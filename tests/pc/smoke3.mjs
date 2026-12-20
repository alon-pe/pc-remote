import { SecureWS } from './securews.mjs';
// Live checks: text-focus events, and extra-screen orientation with the real virtual display driver.
import { spawn, execSync } from 'node:child_process';
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const ws = new SecureWS('ws://127.0.0.1:47800/ws'); ws.binaryType = 'arraybuffer';
const q = []; let wake = null;
ws.onmessage = (e) => { q.push(e.data); wake?.(); };
const next = async (pred, ms = 8000) => {
  const end = Date.now() + ms;
  for (;;) {
    const i = q.findIndex((d) => typeof d === 'string' && pred(JSON.parse(d)));
    if (i >= 0) return JSON.parse(q.splice(i, 1)[0]);
    if (Date.now() > end) throw new Error('timeout');
    await new Promise((r) => { wake = r; setTimeout(r, 100); });
  }
};
await new Promise((r) => (ws.onopen = r));
const send = (o) => ws.send(JSON.stringify(o));
send({ t: 'hi' }); await next((m) => m.t === 'challenge');
send({ t: 'auth', dev: 'smoke3', pid: 'smoke3-phone' });
await next((m) => m.t === 'welcome');
await new Promise((r) => setTimeout(r, 1500)); // let the focus watcher start

// 1) text focus: open Notepad (its text area gets focus), then close it.
const np = spawn('notepad.exe', [], { detached: true });
try {
  const f = await next((m) => m.t === 'focus' && m.text === true, 8000);
  ok(f.text === true, 'phone is told when a text field (Notepad) gets focus');
} catch { ok(false, 'no focus event for Notepad'); }
try { execSync(`taskkill /PID ${np.pid} /F`, { stdio: 'ignore' }); } catch {}

// 2) extra screen, portrait then landscape
const monSize = (list, dev) => list.find((m) => m.dev === dev);
send({ t: 'xs', on: true, w: 1080, h: 2400 });
const p = await next((m) => m.t === 'xs' && (m.on === true || m.error), 20000);
ok(p.on === true, `extra screen added: ${p.dev} ${p.w}x${p.h}${p.error ? ' error: ' + p.error : ''}`);
if (p.on) {
  ok(p.h > p.w, `portrait phone -> portrait screen (${p.w}x${p.h})`);
  send({ t: 'xs', on: true, w: 2400, h: 1080 });
  const l = await next((m) => m.t === 'xs' && m.on === true, 15000);
  ok(l.w > l.h, `rotated phone -> landscape screen (${l.w}x${l.h})`);
  send({ t: 'xs', on: false });
  const off = await next((m) => m.t === 'xs' && m.on === false, 15000);
  ok(!monSize(off.monitors, p.dev), 'extra screen removed again');
}
send({ t: 'bye' }); setTimeout(() => process.exit(), 300);
