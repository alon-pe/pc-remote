import { SecureWS } from './securews.mjs';
// 1.0.10: the welcome says the PC opens Settings pages and reports Num Lock; pressing Num Lock is broadcast
// as {t:"locks"} (pressed twice, so Num Lock ends as it was). Unknown Settings pages are ignored.
// Usage: node locks.mjs [password]
import crypto from 'node:crypto';

const password = process.argv[2];
const ws = new SecureWS('ws://127.0.0.1:47800/ws');
const queue = []; let waiter = null;
ws.onmessage = (e) => { queue.push(e.data); if (waiter) { const w = waiter; waiter = null; w(); } };
const next = async (ms = 8000) => {
  if (!queue.length) await Promise.race([new Promise((r) => (waiter = r)), new Promise((_, j) => setTimeout(() => j(new Error('timeout')), ms))]);
  return JSON.parse(queue.shift());
};
const nextOf = async (t, ms = 4000) => { for (;;) { const m = await next(ms); if (m.t === t) return m; } };
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'ok  ' : 'FAIL'} ${what}`); if (!ok) failed++; };

await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
const send = (o) => ws.send(JSON.stringify(o));
send({ t: 'hi' });
const ch = await next();
const auth = { t: 'auth', dev: 'locks-test' };
if (ch.pw) {
  const key = crypto.createHash('sha256').update(`${ch.id}:${password}`).digest();
  auth.mac = crypto.createHmac('sha256', key).update(ch.nonce).digest('hex');
}
send(auth);
const w = await next();
check(w.t === 'welcome', 'signed in');
check(Array.isArray(w.keys) && w.keys.includes('numpad') && w.keys.includes('settings'), `welcome keys ${JSON.stringify(w.keys)}`);
check(typeof w.numLock === 'boolean', `welcome numLock = ${w.numLock}`);

send({ t: 'settings', page: 'calc.exe' }); // not on the list: nothing happens
send({ t: 'settings', page: '../../windows' });

const start = w.numLock;
send({ t: 'k', k: 'numlock' });
let m = await nextOf('locks').catch(() => null);
check(m && m.num === !start, `Num Lock pressed → locks ${JSON.stringify(m)}`);
send({ t: 'k', k: 'numlock' });
m = await nextOf('locks').catch(() => null);
check(m && m.num === start, `pressed again → locks ${JSON.stringify(m)}`);

send({ t: 'ping' });
check((await nextOf('pong').catch(() => null)) !== null, 'still connected after unknown Settings pages');
ws.close();
console.log(failed ? `${failed} FAILED` : 'all passed');
setTimeout(() => process.exit(failed ? 1 : 0), 200);
