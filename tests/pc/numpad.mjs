import { SecureWS } from './securews.mjs';
// Sends number-pad keys (as the phone's Numbers tab does) to whatever window is in front.
// Usage: node numpad.mjs "num1 num2 numadd ..." [password]
import crypto from 'node:crypto';

const keys = (process.argv[2] || '').split(/\s+/).filter(Boolean);
const password = process.argv[3];
const ws = new SecureWS('ws://127.0.0.1:47800/ws');
const queue = []; let waiter = null;
ws.onmessage = (e) => { queue.push(e.data); if (waiter) { const w = waiter; waiter = null; w(); } };
const next = async (ms = 8000) => {
  if (!queue.length) await Promise.race([new Promise((r) => (waiter = r)), new Promise((_, j) => setTimeout(() => j(new Error('timeout')), ms))]);
  return JSON.parse(queue.shift());
};
await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
const send = (o) => ws.send(JSON.stringify(o));
send({ t: 'hi' });
const ch = await next();
const auth = { t: 'auth', dev: 'numpad-test' };
if (ch.pw) {
  const key = crypto.createHash('sha256').update(`${ch.id}:${password}`).digest();
  auth.mac = crypto.createHmac('sha256', key).update(ch.nonce).digest('hex');
}
send(auth);
const w = await next();
console.log(w.t === 'welcome' ? `signed in; PC knows number-pad keys: ${JSON.stringify(w.keys)}` : `not signed in: ${w.reason}`);
for (const k of keys) {
  send({ t: 'k', k });
  await new Promise((r) => setTimeout(r, 60));
}
send({ t: 'ping' });
await next();
ws.close();
setTimeout(() => process.exit(), 200);
