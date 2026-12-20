import { SecureWS } from './securews.mjs';
// 1.6.0 View phone: a trusted phone shows its screen on the PC, only after the PC asked for it (View phone).
// Start the test copy with PCREMOTE_TEST_DATA=<folder>, PCREMOTE_TEST_APPROVE=trust and
// PCREMOTE_TEST_PHONEVIEW=pv-phone-1 (as if View phone was clicked for that phone).
// Usage: node phoneview.mjs <log file>
import fs from 'node:fs';

const logFile = process.argv[2];
const logStart = logFile && fs.existsSync(logFile) ? fs.statSync(logFile).size : 0;
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function phone(pid) {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws');
  const msgs = [];
  ws.onmessage = (e) => { if (typeof e.data === 'string') msgs.push(JSON.parse(e.data)); };
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  ws.send(JSON.stringify({ t: 'hi' }));
  for (let i = 0; i < 100 && !msgs.some((m) => m.t === 'challenge'); i++) await sleep(100);
  ws.send(JSON.stringify({ t: 'auth', dev: `phoneview ${pid}`, pid }));
  for (let i = 0; i < 150 && !msgs.some((m) => m.t === 'welcome' || m.t === 'denied'); i++) await sleep(100);
  return { ws, msgs, send: (o) => ws.send(JSON.stringify(o)) };
}
const refused = (p) => p.msgs.find((m) => m.t === 'pv' && m.on === false);
// 'V' ‖ flags ‖ w ‖ h ‖ (not real H.264: the PC can't decode it, but still confirms every packet)
const packet = (key) => { const b = Buffer.alloc(6 + 200, 7); b[0] = 0x56; b[1] = key ? 1 : 0; b.writeUInt16BE(720, 2); b.writeUInt16BE(1600, 4); return b; };

// Real H.264 to replay as the phone's screen: this PC's own screen video (the same packet format).
const source = await phone('pv-source');
const real = [];
source.ws.onmessage = (e) => { if (typeof e.data !== 'string' && real.length < 20) real.push(Buffer.from(e.data)); else if (typeof e.data === 'string') source.msgs.push(JSON.parse(e.data)); };
source.send({ t: 'scr', on: true, w: 720, q: 60, vc: ['h264'], vfps: 30 });
for (let i = 0; i < 40 && real.length < 6; i++) { await sleep(100); source.send({ t: 'ack' }); source.send({ t: 'm', dx: 2, dy: 0 }); }
source.ws.close();
check(real.length >= 3 && (real[0][1] & 1) === 1, `got ${real.length} real video packets to replay`);

const other = await phone('pv-other');
check(other.msgs.some((m) => m.t === 'welcome'), 'a trusted phone signs in');
other.send({ t: 'pv', on: true, w: 720, h: 1600 });
await sleep(1500);
check(/didn't ask/.test(refused(other)?.reason ?? ''), `a phone the PC didn't ask can't share: ${refused(other)?.reason}`);
other.ws.close();

const p = await phone('pv-phone-1');
check(p.msgs.some((m) => m.t === 'welcome'), 'the asked-for phone signs in');
p.send({ t: 'pv', on: true, w: 720, h: 1600 });
await sleep(2000);
check(!refused(p), 'the asked-for phone may share');
for (let i = 0; i < 5; i++) p.ws.sendFrame(packet(i === 0));
await sleep(2000);
const acks = p.msgs.filter((m) => m.t === 'pvack').length;
check(acks === 5, `every packet confirmed (${acks}/5)`);
p.send({ t: 'pvctl', on: true });
for (const r of real) p.ws.sendFrame(r);
await sleep(1500);
const acks2 = p.msgs.filter((m) => m.t === 'pvack').length;
check(acks2 === 5 + real.length, `real video confirmed (${acks2 - 5}/${real.length})`);
p.send({ t: 'pvstate', paused: true, why: 'Paused on the phone.' });
await sleep(500);
p.send({ t: 'pvstate', paused: false });
p.ws.sendFrame(packet(true));
await sleep(800);
check(p.msgs.filter((m) => m.t === 'pvack').length === 6 + real.length, 'pause and resume keep the window going');
p.send({ t: 'pv', on: false });
await sleep(800);
p.send({ t: 'pv', on: true, w: 720, h: 1600 });
await sleep(1500);
check(!!refused(p), 'asking once allows one share only');
p.ws.close();
await sleep(800);

if (logFile) {
  const log = fs.readFileSync(logFile).subarray(logStart).toString('utf8');
  check(log.includes("Showing phoneview pv-phone-1's screen"), 'log: showing the screen');
  check(log.includes('phoneview pv-phone-1 stopped sharing its screen'), 'log: stopped sharing');
  check(log.includes('Phone screen: phoneview pv-phone-1 stopped sharing its screen.'), 'log: the window closed when the phone stopped');
  check(!log.includes("Showing phoneview pv-other's screen"), 'log: the other phone never showed');
  check(/Phone screen: first picture from phoneview pv-phone-1, \d+x\d+/.test(log), 'log: the window decoded and showed a picture');
  check(log.includes('Phone screen: control on on phoneview pv-phone-1'), 'log: control on reached the window');
}
console.log(failed ? `${failed} FAILED` : 'all passed');
process.exit(failed ? 1 : 0);
