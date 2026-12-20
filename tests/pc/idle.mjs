import { SecureWS } from './securews.mjs';
// Idle takeover: phone A connects and does nothing for 5+ minutes; phone B then takes its place.
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const t0 = Date.now();
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function phone(name, pid) {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws');
  const msgs = []; let closed = false;
  ws.onmessage = (e) => { if (typeof e.data === "string") { const m = JSON.parse(e.data); msgs.push(m); if (m.t !== "pong") console.log(`  [${name}] +${Math.round((Date.now() - t0) / 1000)}s ${e.data.slice(0, 120)}`); } };
  ws.onclose = (e) => { closed = true; console.log(`  [${name}] closed at +${Math.round((Date.now() - t0) / 1000)}s code=${e.code}`); };
  await new Promise((r) => (ws.onopen = r));
  ws.send(JSON.stringify({ t: 'hi' })); for (let i = 0; i < 50 && !msgs.some((m) => m.t === 'challenge'); i++) await sleep(50);
  ws.send(JSON.stringify({ t: 'auth', dev: name, pid }));
  await sleep(1200);
  return { ws, msgs, get closed() { return closed; }, got: (t) => msgs.find((m) => m.t === t) };
}
const a = await phone('Idle phone', 'pid-idle');
ok(a.got('welcome'), 'phone A connected');
// keep-alive pings don't count as activity
for (let i = 0; i < 31; i++) { await sleep(10000); a.ws.send(JSON.stringify({ t: 'ping' })); }
const b = await phone('New phone', 'pid-new');
ok(b.got('welcome'), 'new phone accepted after A was idle 5 min');
await sleep(500);
ok(a.got('kicked') && a.closed, `idle phone was told and disconnected: "${a.got('kicked')?.reason}"`);
b.ws.close(); setTimeout(() => process.exit(), 300);
