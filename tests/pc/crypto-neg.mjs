import { SecureWS } from './securews.mjs';
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const URL = `ws://127.0.0.1:${process.env.PCREMOTE_TEST_PORT || 47800}/ws`;

async function open(opts) {
  const c = new SecureWS(URL, opts); const msgs = []; let closed = false;
  c.onmessage = (e) => typeof e.data === 'string' && msgs.push(JSON.parse(e.data));
  c.onclose = () => (closed = true);
  await new Promise((r) => (c.onopen = r));
  return { c, msgs, get closed() { return closed; }, got: (t) => msgs.find((m) => m.t === t) };
}

// 1. an old (v1) phone app is refused with an "update" message
let a = await open({ plain: true });
a.c.send(JSON.stringify({ t: 'hi' })); await sleep(600);
ok(a.got('denied')?.code === 'update' && a.closed, `v1 phone refused: "${a.got('denied')?.reason?.slice(0, 60)}…"`);

// 2. normal v2 handshake: PC's signature checks out, fingerprint is stable across connections
a = await open();
a.c.send(JSON.stringify({ t: 'hi' })); await sleep(400);
const fp1 = a.c.fp;
ok(a.c.hsigValid === true, 'PC signed the handshake with its identity key');

// 3. credentials sent in the clear (bypassing encryption) are ignored
a.c.ws.send(JSON.stringify({ t: 'auth', dev: 'plain', pid: 'x' })); await sleep(400);
ok(!a.got('welcome'), 'plaintext auth after the handshake is ignored');

// 4. proper encrypted auth works
a.c.send(JSON.stringify({ t: 'auth', dev: 'crypto test', pid: 'crypto-test' })); await sleep(600);
ok(!!a.got('welcome'), 'encrypted auth accepted');

// 5. wire check: nothing readable after the handshake
const raw = [];
const orig = a.c.ws.onmessage;
a.c.ws.onmessage = (e) => { raw.push(e.data); orig(e); };
a.c.send(JSON.stringify({ t: 'ping' })); a.c.send(JSON.stringify({ t: 'wins' })); await sleep(600);
const anyText = raw.some((d) => typeof d === 'string') || raw.some((d) => Buffer.from(d).toString('latin1').includes('"t"'));
ok(raw.length > 0 && !anyText, `${raw.length} messages on the wire, none readable`);

// 6. replay: re-sending an earlier sealed message is dropped
const sealed = a.c.sealRaw({ t: 'ping' });
a.c.sendRaw(sealed); await sleep(300);
const pongs = () => a.msgs.filter((m) => m.t === 'pong').length;
const before = pongs();
a.c.sendRaw(sealed); await sleep(400);
ok(pongs() === before, 'replayed message dropped');

// 7. tampering: a flipped bit is dropped; three bad messages close the connection
const t = a.c.sealRaw({ t: 'ping' }); t[t.length - 1] ^= 1;
a.c.sendRaw(t); await sleep(300);
ok(pongs() === before && !a.closed, 'tampered message dropped');
a.c.sendRaw(t); a.c.sendRaw(t); await sleep(500);
ok(a.closed, 'connection closed after 3 bad messages');

// 8. same identity on a new connection; a wrong pinned fingerprint is refused by the client
const b = await open({ expectFp: '00'.repeat(32) });
b.c.send(JSON.stringify({ t: 'hi' })); await sleep(500);
ok(b.c.fp === fp1 && b.c.refused === true, `same PC key every time (${fp1.slice(0, 12)}…), and a mismatched pin is refused`);
setTimeout(() => process.exit(), 200);
