import { SecureWS } from './securews.mjs';
// 1.2.14: devices that aren't ★ trusted or My phone are asked about on the PC every time (unless allowed in the last
// 10 minutes). Start the test copy with PCREMOTE_TEST_DATA=<data folder> and PCREMOTE_TEST_APPROVE=first (yes to the
// first question, no after that). Usage: node approve.mjs <data folder>
import fs from 'node:fs';
import path from 'node:path';

let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };

async function connect(pid) {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws', { showAsking: true });
  const seen = [];
  let resolve;
  const done = new Promise((r) => (resolve = r));
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    seen.push(m.t);
    if (m.t === 'challenge') ws.send(JSON.stringify({ t: 'auth', dev: `approve-test ${pid}`, pid }));
    if (m.t === 'welcome' || m.t === 'denied') resolve(m);
  };
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  ws.send(JSON.stringify({ t: 'hi' }));
  const m = await Promise.race([done, new Promise((r) => setTimeout(() => r({ t: 'timeout' }), 15000))]);
  ws.close();
  await new Promise((r) => setTimeout(r, 800));
  return { result: m.t, asked: seen.includes('asking'), reason: m.reason };
}

let r = await connect('approve-a');
check(r.asked && r.result === 'welcome', `unknown device: asked, allowed this time (${r.result})`);
r = await connect('approve-a');
check(!r.asked && r.result === 'welcome', `same device again within 10 minutes: not asked (${r.result})`);
r = await connect('approve-b');
check(r.asked && r.result === 'denied', `another unknown device: asked, not allowed (${r.reason})`);

// ★ trusted and My phone: written into the test copy's settings, read back when it's restarted? No: the PC reads
// KnownPhones live from memory, so instead check what the settings file says after the run.
const settings = JSON.parse(fs.readFileSync(path.join(process.argv[2], 'settings.json'), 'utf8'));
const a = settings.KnownPhones.find((p) => p.PhoneId === 'approve-a');
check(a && !a.RemoteAllowed, '"this time" does not make it ★ trusted');

console.log(failed ? `${failed} FAILED` : 'all passed');
process.exit(failed ? 1 : 0);
