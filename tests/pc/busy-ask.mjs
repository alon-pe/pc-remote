import { SecureWS } from './securews.mjs';
// 1.3.6: the device limit (default 1) with the "allow this device?" question.
//   trust: PC Remote started with PCREMOTE_TEST_APPROVE=trust. A new device is asked about, the question says who gets
//          disconnected, Allow disconnects that one; a trusted device (never asked) is refused as busy instead.
//   first: PCREMOTE_TEST_APPROVE=first (yes once, then no). Don't allow keeps the connected device.
// Also PCREMOTE_TEST_DATA=<empty folder>, nothing else connected. Usage: node busy-ask.mjs trust|first
const mode = process.argv[2];
const ok = (cond, msg) => { console.log(`${cond ? 'PASS' : 'FAIL'}  ${msg}`); if (!cond) process.exitCode = 1; };

async function connect(pid) {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws', { showAsking: true });
  const seen = [];
  let resolve, kicked = null, asking = null;
  const done = new Promise((r) => (resolve = r));
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    seen.push(m.t);
    if (m.t === 'challenge') ws.send(JSON.stringify({ t: 'auth', dev: `busy-test ${pid}`, pid }));
    if (m.t === 'asking') asking = m;
    if (m.t === 'kicked') kicked = m;
    if (m.t === 'welcome' || m.t === 'denied') resolve(m);
  };
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  ws.send(JSON.stringify({ t: 'hi' }));
  const m = await Promise.race([done, new Promise((r) => setTimeout(() => r({ t: 'timeout' }), 15000))]);
  return { ws, m, get asking() { return asking; }, get kicked() { return kicked; } };
}
const wait = (ms) => new Promise((r) => setTimeout(r, ms));

const a = await connect('busy-a');
ok(a.m.t === 'welcome' && a.asking && !a.asking.replaces, 'first device: asked (nobody to disconnect), then let in');

const b = await connect('busy-b');
if (mode === 'trust') {
  ok(b.asking?.replaces === 'busy-test busy-a', `second device: asked, and told who Allow disconnects (${b.asking?.replaces})`);
  ok(b.m.t === 'welcome', 'Allow: it gets in');
  await wait(500);
  ok(a.kicked?.reason?.includes('let busy-test busy-b connect instead'), `the first one is disconnected: "${a.kicked?.reason}"`);
  // busy-a is trusted now (Always allow): it isn't asked, so it can't push busy-b off.
  const again = await connect('busy-a');
  ok(again.m.t === 'denied' && again.m.code === 'busy' && !again.asking, `a trusted device isn't asked and is refused as busy (${again.m.reason})`);
  await wait(500);
  ok(!b.kicked, 'and the connected one stays');
  again.ws.close();
} else {
  ok(b.asking?.replaces === 'busy-test busy-a', 'second device: asked, with who Allow would disconnect');
  ok(b.m.t === 'denied' && b.m.code === 'remote', `Don't allow: refused (${b.m.reason})`);
  await wait(500);
  ok(!a.kicked, 'and the connected one stays');
}
b.ws.close();
a.ws.close();
process.exit();
