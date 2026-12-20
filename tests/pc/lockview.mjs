import { SecureWS } from './securews.mjs';
// 1.5.2: signing in to a locked PC from another device. Simulated phone/PC viewer -> PC Remote app (told it's
// locked by PCREMOTE_TEST_LOCKED) -> unlock service (console mode) -> lock-screen helper (as this user, so it
// captures this desktop instead of the real lock screen).
// Needs: `PcRemote.exe --unlock-console <store.json>` running, nothing else on port 47800.
// Usage: node lockview.mjs <path-to-PcRemote.exe> <empty data folder>
import net from 'node:net';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn, execSync } from 'node:child_process';
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const [exe, data] = process.argv.slice(2);

function svc(req) {
  return new Promise((resolve, reject) => {
    const s = net.connect('\\\\.\\pipe\\PcRemoteUnlock.App'); let buf = '';
    s.on('data', (d) => { buf += d; if (buf.includes('\n')) { s.end(); resolve(JSON.parse(buf.split('\n')[0])); } });
    s.on('error', reject); s.write(JSON.stringify(req) + '\n');
  });
}
const cursor = () => execSync(`powershell -NoProfile -Command "Add-Type -AssemblyName System.Windows.Forms; $p=[System.Windows.Forms.Cursor]::Position; \\"$($p.X),$($p.Y)\\""`).toString().trim().split(',').map(Number);
const logFile = path.join(process.env.LOCALAPPDATA, 'PcRemote', 'pcremote.log');
const logSize = fs.existsSync(logFile) ? fs.statSync(logFile).size : 0;

ok((await svc({ cmd: 'set_lock_input', on: true })).ok, 'lock-screen control turned on in the service');
await svc({ cmd: 'debug_lock', on: true });
const helper = spawn(exe, ['--lockscreen-input'], { stdio: 'ignore' });
const app = spawn(exe, ['--no-admin'], {
  stdio: 'ignore',
  env: { ...process.env, PCREMOTE_TEST_DATA: data, PCREMOTE_UNLOCK_TEST: '1', PCREMOTE_TEST_LOCKED: '1', PCREMOTE_TEST_APPROVE: 'yes' },
});
await sleep(8000);

try {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws'); const q = []; let binary = 0;
  ws.onmessage = (e) => (typeof e.data === 'string' ? q.push(JSON.parse(e.data)) : binary++);
  await new Promise((r) => (ws.onopen = r));
  const send = (o) => ws.send(JSON.stringify(o));
  const next = async (t, ms = 8000) => { const end = Date.now() + ms; for (;;) { const i = q.findIndex((m) => m.t === t); if (i >= 0) return q.splice(i, 1)[0]; if (Date.now() > end) throw new Error('timeout ' + t); await sleep(50); } };
  send({ t: 'hi', v: 2 }); await next('challenge');
  send({ t: 'auth', dev: 'Lock viewer', pid: 'lockview-1' });
  const w = await next('welcome');
  ok(w.locked === true && w.lockInput === true, `welcome says locked, lock-screen control on (locked=${w.locked}, lockInput=${w.lockInput})`);

  send({ t: 'scr', on: true, mon: 0, w: 1280, q: 60, vc: ['h264'], vfps: 30, ptr: false });
  const scr = await next('scr');
  for (let i = 0; i < 30 && binary < 3; i++) { await sleep(200); send({ t: 'ack' }); }
  ok(scr.on && binary >= 3, `the screen streams while locked (${binary} video packets)`);
  await sleep(500);
  const log = fs.readFileSync(logFile).subarray(logSize).toString('utf8');
  ok(/showing the lock screen/.test(log), 'pictures come from the lock-screen helper');

  const mon = w.monitors.find((m) => m.i === (scr.mon ?? 0)) ?? w.monitors[0];
  send({ t: 'a', x: 0.25, y: 0.5 }); await sleep(600);
  const [x1] = cursor();
  send({ t: 'a', x: 0.75, y: 0.5 }); await sleep(600);
  const [x2] = cursor();
  ok(Math.abs(x2 - x1 - Math.round(0.5 * (mon.w - 1))) <= 2, `the viewer's pointer moves on the lock screen (${x1} -> ${x2})`);
  // Without the helper nothing moves: the input really went through it, not to this desktop.
  helper.kill(); await sleep(800);
  send({ t: 'a', x: 0.25, y: 0.5 }); await sleep(600);
  const [x3] = cursor();
  ok(x3 === x2, `with the helper gone the pointer stays (x = ${x3}): input goes only to the lock screen`);
  send({ t: 'scr', on: false });
  ws.close();
} catch (e) { ok(false, e.message); }

app.kill(); helper.kill();
await svc({ cmd: 'debug_lock', on: false });
await svc({ cmd: 'remove' });
await sleep(500);
process.exit();
