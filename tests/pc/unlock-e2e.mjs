import { SecureWS } from './securews.mjs';
// End-to-end on the PC side: simulated phone (WebSocket) -> PC Remote app -> unlock service (console mode)
// -> fake lock-screen tile. The phone's fingerprint key is simulated with a Node P-256 key.
import net from 'node:net';
import crypto from 'node:crypto';
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function svc(req) { // direct call to the service (stands in for ticking the phone in the PC window)
  return new Promise((resolve, reject) => {
    const s = net.connect('\\\\.\\pipe\\PcRemoteUnlock.App'); let buf = '';
    s.on('data', (d) => { buf += d; if (buf.includes('\n')) { s.end(); resolve(JSON.parse(buf.split('\n')[0])); } });
    s.on('error', reject); s.write(JSON.stringify(req) + '\n');
  });
}

const tile = []; const cp = net.connect('\\\\.\\pipe\\PcRemoteUnlock.CP'); cp.on('data', (d) => tile.push(d.toString()));
await svc({ cmd: 'debug_enroll', password: 'pw-e2e' });

const ws = new SecureWS('ws://127.0.0.1:47800/ws'); const q = [];
ws.onmessage = (e) => typeof e.data === 'string' && q.push(JSON.parse(e.data));
await new Promise((r) => (ws.onopen = r));
const send = (o) => ws.send(JSON.stringify(o));
const next = async (t, ms = 8000) => { const end = Date.now() + ms; for (;;) { const i = q.findIndex((m) => m.t === t); if (i >= 0) return q.splice(i, 1)[0]; if (Date.now() > end) throw new Error('timeout ' + t); await sleep(50); } };

send({ t: 'hi' }); const ch = await next('challenge');
send({ t: 'auth', dev: 'E2E phone', pid: 'e2e-phone' });
const w = await next('welcome');
ok(w.unlock === 'untrusted' && w.locked === false, `welcome: unlock=${w.unlock}, locked=${w.locked}`);

const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
const pub = publicKey.export({ type: 'spki', format: 'der' }).toString('base64');
send({ t: 'unlock_enroll', pub });
const en = await next('unlock_enroll');
ok(en.ok && en.pending === true, `enroll -> pending until ticked on the PC ("${en.reason}")`);

send({ t: 'unlock_challenge' });
let c = await next('unlock_challenge');
ok(c.error && c.code === 'untrusted', `not ticked yet: no challenge (code=${c.code})`);

// "tick" on the PC
await svc({ cmd: 'trust', phoneId: 'e2e-phone', name: 'E2E phone', pub });
await svc({ cmd: 'debug_lock', on: true });

send({ t: 'unlock_challenge' });
c = await next('unlock_challenge');
ok(!!c.nonce, 'ticked: challenge issued');
const sig = crypto.sign('sha256', Buffer.from(`pcremote-unlock|${ch.id}|${c.nonce}`), privateKey).toString('base64');
send({ t: 'unlock', sig });
const u = await next('unlock');
await sleep(300);
ok(u.ok === true, `fingerprint-signed unlock accepted${u.reason ? ': ' + u.reason : ''}`);
ok(/^APPROVED\tE2E|^APPROVED\t.+\t.+\tpw-e2e\tE2E phone/.test(tile.join('')), 'lock-screen tile got the account');

send({ t: 'unlock', sig });
const u2 = await next('unlock');
ok(u2.ok === false, `same signature again refused: "${u2.reason}"`);

send({ t: 'unlock_remove' });
const rm = await next('unlock_remove');
send({ t: 'unlock_challenge' });
c = await next('unlock_challenge');
ok(rm.ok && c.code === 'untrusted', 'after the phone removes its key it is untrusted again');

await svc({ cmd: 'remove' });
ws.close(); cp.destroy(); setTimeout(() => process.exit(), 200);
