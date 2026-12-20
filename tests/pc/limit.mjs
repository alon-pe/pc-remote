import { SecureWS } from './securews.mjs';
// Connection limit (default 1) and same-phone replacement. Start PC Remote with PCREMOTE_TEST_DATA=<empty folder> and
// PCREMOTE_TEST_APPROVE=trust. Since 1.3.6 a device the PC asks about can take the place of a connected one (Allow
// disconnects it; busy-ask.mjs), so the busy refusal is checked with a ★ trusted device, which isn't asked.
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function phone(name, pid) {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws');
  const msgs = []; let closed = false;
  ws.onmessage = (e) => typeof e.data === 'string' && msgs.push(JSON.parse(e.data));
  ws.onclose = () => (closed = true);
  await new Promise((r) => (ws.onopen = r));
  ws.send(JSON.stringify({ t: 'hi' })); for (let i = 0; i < 50 && !msgs.some((m) => m.t === 'challenge'); i++) await sleep(50);
  ws.send(JSON.stringify({ t: 'auth', dev: name, pid }));
  for (let i = 0; i < 100 && !msgs.some((m) => m.t === 'welcome' || m.t === 'denied'); i++) await sleep(50);
  await sleep(300);
  return { ws, msgs, get closed() { return closed; }, got: (t) => msgs.find((m) => m.t === t) };
}

// Phone B connects once first, so it's ★ trusted (Always allow) before the limit is full.
const warm = await phone('Phone B', 'pid-b');
ok(warm.got('welcome'), 'phone B connects once and is trusted');
warm.ws.close(); await sleep(800);

const a = await phone('Phone A', 'pid-a');
ok(a.got('welcome'), 'first phone gets in');
a.ws.send(JSON.stringify({ t: 'm', dx: 1, dy: 0 })); a.ws.send(JSON.stringify({ t: 'm', dx: -1, dy: 0 }));

const b = await phone('Phone B', 'pid-b');
const d = b.got('denied');
ok(d?.code === 'busy', `trusted second phone refused while A is active: "${d?.reason}"`);
await sleep(300);
ok(b.closed, 'refused phone is disconnected');

const a2 = await phone('Phone A', 'pid-a');
ok(a2.got('welcome'), 'same phone reconnecting gets in');
await sleep(500);
ok(a.got('kicked') && a.closed, `old connection of the same phone was replaced: "${a.got('kicked')?.reason}"`);

a2.ws.close(); await sleep(800);
const c = await phone('Phone C', 'pid-c');
ok(c.got('welcome'), 'after A leaves, another phone can connect');
c.ws.close();
setTimeout(() => process.exit(), 300);
