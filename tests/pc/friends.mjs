import { SecureWS } from './securews.mjs';
// Friend PCs (1.2.9, 1.5.0). Acts as other PCs that prove who they are with their own identity key (pidk/pidsig,
// like PcClient.SignAsThisPc):
// - a "pc-" id without that proof can't ask, send a card or be friends (its messages are ignored);
// - "ask" is refused before being friends; a card for another PC, or with another key, is refused;
// - a friend request (PCREMOTE_TEST_FRIEND_APPROVE=yes) returns the PC's card; then "ask" is accepted;
// - the same id with another key is refused at sign-in;
// - 1.5.0 one-step requests in auth (PCREMOTE_TEST_REQUEST=friend): {t:"request", ok, friend, card} and the
//   connection ends; a declined one gets no card.
// Usage: node friends.mjs <PCREMOTE_TEST_DATA folder>
// Start PC Remote with PCREMOTE_TEST_DATA=<folder>, PCREMOTE_TEST_APPROVE=yes, PCREMOTE_TEST_FRIEND_APPROVE=yes,
// PCREMOTE_TEST_REQUEST=friend.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const dataDir = process.argv[2];
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };

const newKey = () => {
  const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const spki = publicKey.export({ type: 'spki', format: 'der' });
  return { privateKey, spki, fp: crypto.createHash('sha256').update(spki).digest('hex') };
};

async function session(pid, key, { req, expectWelcome = true } = {}) {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws');
  const queue = []; let waiter = null;
  ws.onmessage = (e) => { queue.push(JSON.parse(e.data)); if (waiter) { const w = waiter; waiter = null; w(); } };
  const next = async (t, ms = 8000) => {
    const end = Date.now() + ms;
    for (;;) {
      const i = queue.findIndex((m) => (Array.isArray(t) ? t.includes(m.t) : m.t === t));
      if (i >= 0) return queue.splice(i, 1)[0];
      if (Date.now() > end) throw new Error(`timeout waiting for ${t}`);
      await Promise.race([new Promise((r) => (waiter = r)), new Promise((r) => setTimeout(r, 200))]);
    }
  };
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  const send = (o) => ws.send(JSON.stringify(o));
  send({ t: 'hi' });
  const ch = await next('challenge');
  const auth = { t: 'auth', dev: 'FRIEND-TEST (PC)', pid };
  if (key) {
    auth.pidk = key.spki.toString('base64');
    auth.pidsig = crypto.sign('sha256', Buffer.from(`pcremote-pc|${pid}|${ch.nonce}`), key.privateKey).toString('base64');
  }
  if (req) auth.req = req;
  send(auth);
  const w = expectWelcome ? await next(['welcome', 'denied', 'request'], 15000) : null;
  return { ws, send, next, w };
}

const silent = async (s, t, ms = 2500) => { try { await s.next(t, ms); return false; } catch { return true; } };
const card = (id, key, extra = {}) => ({ id, n: 'FRIEND-TEST', fp: key.fp, rk: null, h: ['10.0.0.9'], p: 47800, ...extra });

// ---- no proof: a PC id alone gets nothing
const fake = await session('pc-friendtest1', null);
check(fake.w.t === 'welcome', 'a PC without its identity proof can still sign in (asked like any device)');
fake.send({ t: 'ask' });
check(await silent(fake, 'ask'), 'without the proof, "ask" is ignored');
fake.send({ t: 'friend', ...card('friendtest1', newKey()) });
check(await silent(fake, 'friend'), 'without the proof, a friend card is ignored');
fake.ws.close();

// ---- proven PC
const key1 = newKey();
const a = await session('pc-friendtest1', key1);
check(a.w.t === 'welcome', 'signed in as another PC, with its identity proof');

a.send({ t: 'ask' });
let r = await a.next('ask');
check(r.ok === false, 'ask before being friends: refused');

a.send({ t: 'friend', ...card('someoneelse', key1) });
r = await a.next('friend');
check(r.ok === false, `a card for another PC: refused (${r.reason})`);

a.send({ t: 'friend', ...card('friendtest1', newKey()) });
r = await a.next('friend');
check(r.ok === false, `a card with another key than it signed in with: refused (${r.reason})`);

a.send({ t: 'friend', ...card('friendtest1', key1) });
r = await a.next('friend', 15000);
check(r.ok === true, 'friend request accepted');
check(typeof r.id === 'string' && r.id.length > 0 && /^[0-9a-f]{64}$/i.test(r.fp ?? ''), `got the PC's card (id ${r.id}, fp ${String(r.fp).slice(0, 12)}…)`);
check(Array.isArray(r.h) && typeof r.p === 'number', `card has addresses ${JSON.stringify(r.h)}:${r.p}`);

a.send({ t: 'ask' });
r = await a.next('ask');
check(r.ok === true, 'ask as a friend: accepted');
a.ws.close();

await new Promise((res) => setTimeout(res, 500));
let s = JSON.parse(fs.readFileSync(path.join(dataDir, 'settings.json'), 'utf8'));
const k = (s.KnownPcs ?? []).find((x) => x.Id === 'friendtest1');
check(k?.Friend === true && k?.Host === '10.0.0.9' && k?.Fingerprint === key1.fp, 'saved in My PCs as a friend, with its key');
const ph = (s.KnownPhones ?? []).find((x) => x.PhoneId === 'pc-friendtest1');
check(ph?.RemoteAllowed === true, 'allowed over the internet without asking');

// ---- the same id with another key: refused at sign-in
const imp = await session('pc-friendtest1', newKey());
check(imp.w.t === 'denied', `the friend's id with another key: refused (${imp.w.reason ?? imp.w.code})`);
imp.ws.close();

// ---- 1.5.0: one-step friend request from a PC found on the network
const key2 = newKey();
const b = await session('pc-friendtest2', key2, { req: { mode: 'friend', card: card('friendtest2', key2) } });
check(b.w.t === 'request' && b.w.ok === true && b.w.friend === true, 'one-step friend request: answered without a session');
check(/^[0-9a-f]{64}$/i.test(b.w.fp ?? '') && typeof b.w.id === 'string', 'and it carries the PC\'s card');
const closed = await new Promise((res) => { b.ws.onclose = () => res(true); setTimeout(() => res(false), 3000); });
check(closed, 'then the connection ends');

// a request whose card isn't its own: declined, and no card back
const key3 = newKey();
const c = await session('pc-friendtest3', key3, { req: { mode: 'friend', card: card('friendtest3', newKey()) } });
check(c.w.t === 'request' && c.w.ok === false && c.w.fp === undefined && c.w.rk === undefined, `a request with a card that isn't its own: declined, no card back (${c.w.reason})`);
c.ws.close();

await new Promise((res) => setTimeout(res, 500));
s = JSON.parse(fs.readFileSync(path.join(dataDir, 'settings.json'), 'utf8'));
check((s.KnownPcs ?? []).some((x) => x.Id === 'friendtest2' && x.Friend && x.Fingerprint === key2.fp), 'the one-step friend is saved with its key');
check(!(s.KnownPcs ?? []).some((x) => x.Id === 'friendtest3' && x.Friend), 'the declined one is not a friend');

console.log(failed ? `${failed} FAILED` : 'all passed');
setTimeout(() => process.exit(failed ? 1 : 0), 200);
