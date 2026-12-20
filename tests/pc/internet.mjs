import { SecureWS } from './securews.mjs';
// Internet access: meeting point (ntfy.sh), encrypted knock/offer, link-key proof in auth, no unlock remotely.
// Start PC Remote with:
//   PCREMOTE_TEST_DATA=<empty folder>  PCREMOTE_TEST_REMOTE_KEY=<key below>  PCREMOTE_TEST_NO_UPNP=1  PCREMOTE_TEST_LOOPBACK_REMOTE=1  PCREMOTE_TEST_REMOTE_APPROVE=yes
// Usage: node internet.mjs [password]
import crypto from 'node:crypto';

export const TEST_KEY = 'q8Gm1rH0b3kq0iJm8w2yX1g9pTqf5sQ3nV7cL2eA0dU'; // 32 bytes, base64url
const password = process.argv[2];
const ok = (cond, msg) => { console.log(`${cond ? 'PASS' : 'FAIL'}  ${msg}`); if (!cond) process.exitCode = 1; };

const rk = Buffer.from(TEST_KEY, 'base64url');
const topic = 'pcr' + crypto.createHash('sha256').update(Buffer.concat([Buffer.from('pcremote-topic|'), rk])).digest('hex').slice(0, 40);
const derive = (info) => Buffer.from(crypto.hkdfSync('sha256', rk, Buffer.alloc(0), Buffer.from(info), 32));
const aad = Buffer.from('pcremote-rdv-v1');
function seal(obj) {
  const nonce = crypto.randomBytes(12);
  const c = crypto.createCipheriv('aes-256-gcm', derive('pcremote-rdv'), nonce);
  c.setAAD(aad);
  const ct = Buffer.concat([c.update(JSON.stringify(obj)), c.final()]);
  return Buffer.concat([nonce, ct, c.getAuthTag()]).toString('base64url');
}
function open(text) {
  try {
    const b = Buffer.from(text.trim(), 'base64url');
    const d = crypto.createDecipheriv('aes-256-gcm', derive('pcremote-rdv'), b.subarray(0, 12));
    d.setAAD(aad);
    d.setAuthTag(b.subarray(b.length - 16));
    return JSON.parse(Buffer.concat([d.update(b.subarray(12, b.length - 16)), d.final()]).toString());
  } catch { return null; }
}

// ---- 1. knock on the meeting point, get the PC's addresses back
// Polls (like the phone does when a company proxy holds back ntfy's live stream).
const knockId = crypto.randomBytes(8).toString('hex');
const posted = await (await fetch(`https://ntfy.sh/${topic}`, { method: 'POST', body: seal({ t: 'knock', id: knockId, ts: Math.floor(Date.now() / 1000) }) })).json();
let offer = null;
for (let i = 0; i < 20 && !offer; i++) {
  await new Promise((r) => setTimeout(r, 1000));
  const text = await (await fetch(`https://ntfy.sh/${topic}/json?poll=1&since=${posted.id}`)).text();
  for (const line of text.split(String.fromCharCode(10)).filter(Boolean)) {
    const evt = JSON.parse(line);
    const m = evt.event === 'message' ? open(evt.message) : null;
    if (m?.t === 'offer' && m.re === knockId) offer = m;
  }
}
ok(offer && Array.isArray(offer.addrs) && offer.addrs.length > 0, `PC answered the knock with addresses: ${offer && offer.addrs.join(' ')}`);

// ---- 2. sign in "from the internet" (loopback counts as internet in test mode)
async function session() {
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
  return { ws, send, next, ch };
}
function authMsg(ch, withKey) {
  const m = { t: 'auth', dev: 'internet-test', pid: 'internet-test-phone' };
  if (ch.pw) {
    const key = crypto.createHash('sha256').update(`${ch.id}:${password}`).digest();
    m.mac = crypto.createHmac('sha256', key).update(ch.nonce).digest('hex');
  }
  if (withKey) m.rk = crypto.createHmac('sha256', derive('pcremote-auth')).update(ch.nonce).digest('hex');
  return m;
}

{
  const { ws, send, next, ch } = await session();
  send(authMsg(ch, false));
  const r = await next();
  ok(r.t === 'denied' && r.code === 'remote', `without the link key: refused (${r.reason})`);
  ws.close();
}
{
  const { ws, send, next, ch } = await session();
  send(authMsg(ch, true));
  const w = await next();
  ok(w.t === 'welcome' && w.remote === true && w.unlock === 'off', `with the link key: signed in (remote=${w.remote}, unlock=${w.unlock})`);
  send({ t: 'unlock_challenge' });
  let r;
  do { r = await next(); } while (r.t !== 'unlock_challenge');
  ok(!!r.error, `unlocking is refused over the internet (${r.error})`);
  ws.close();
}

// ---- 3. the install page and info aren't served to the internet
const info = await fetch('http://127.0.0.1:47800/info').then((r) => r.status).catch(() => 0);
ok(info === 404, `/info is hidden from the internet (status ${info})`);
setTimeout(() => process.exit(), 200);
