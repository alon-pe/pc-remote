// Drives the unlock service (console test mode) like the PC app + a phone + the lock-screen tile would.
import net from 'node:net';
import crypto from 'node:crypto';
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const PCID = 'pc-test-1';

async function call(req) {
  for (let i = 0; ; i++) {
    try { return await call1(req); } catch (e) { if (i >= 5) throw e; await new Promise((r) => setTimeout(r, 150)); }
  }
}
function call1(req) {
  return new Promise((resolve, reject) => {
    const s = net.connect('\\\\.\\pipe\\PcRemoteUnlock.App');
    let buf = '';
    s.on('data', (d) => { buf += d; if (buf.includes('\n')) { s.end(); resolve(JSON.parse(buf.split('\n')[0])); } });
    s.on('error', reject);
    s.write(JSON.stringify(req) + '\n');
  });
}

// fake lock-screen tile listening on the CP pipe
const approvals = [];
const cp = net.connect('\\\\.\\pipe\\PcRemoteUnlock.CP');
cp.on('data', (d) => approvals.push(d.toString()));
await new Promise((r) => setTimeout(r, 500));

let st = await call({ cmd: 'status' });
ok(st.ok && st.setUp === false, 'fresh service: not set up');
// (No wrong-password check here: it would be a real failed sign-in against the Windows account.)
let r = await call({ cmd: 'trust', phoneId: 'p1', name: 'Test phone', pub: 'x' });
ok(!r.ok, 'cannot trust a phone before setup');

await call({ cmd: 'debug_enroll', password: 'secret-for-test' });
st = await call({ cmd: 'status' });
ok(st.setUp && st.mine && st.lockScreenReady, `set up for ${st.user}; lock-screen tile connected`);

const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
const pub = publicKey.export({ type: 'spki', format: 'der' }).toString('base64');
const sign = (nonce, key = privateKey) => crypto.sign('sha256', Buffer.from(`pcremote-unlock|${PCID}|${nonce}`), key).toString('base64');

r = await call({ cmd: 'challenge', phoneId: 'p1' });
ok(!r.ok && /isn't trusted/.test(r.reason), 'untrusted phone gets no challenge');
r = await call({ cmd: 'trust', phoneId: 'p1', name: 'Test phone', pub });
ok(r.ok, 'phone trusted');

let c = await call({ cmd: 'challenge', phoneId: 'p1' });
r = await call({ cmd: 'approve', phoneId: 'p1', pcId: PCID, nonce: c.nonce, sig: sign(c.nonce) });
ok(!r.ok && /isn't locked/.test(r.reason), 'valid signature but PC not locked: refused');

await call({ cmd: 'debug_lock', on: true });
c = await call({ cmd: 'challenge', phoneId: 'p1' });
const other = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' }).privateKey;
r = await call({ cmd: 'approve', phoneId: 'p1', pcId: PCID, nonce: c.nonce, sig: sign(c.nonce, other) });
ok(!r.ok && /signature/.test(r.reason), 'signature from a different key refused');
r = await call({ cmd: 'approve', phoneId: 'p1', pcId: PCID, nonce: c.nonce, sig: sign(c.nonce) });
ok(!r.ok && /isn't valid any more/.test(r.reason), 'challenge is single-use (consumed by the failed try)');

c = await call({ cmd: 'challenge', phoneId: 'p1' });
r = await call({ cmd: 'approve', phoneId: 'p1', pcId: 'some-other-pc', nonce: c.nonce, sig: sign(c.nonce) });
ok(!r.ok, 'signature for another PC refused');

c = await call({ cmd: 'challenge', phoneId: 'p1' });
r = await call({ cmd: 'approve', phoneId: 'p1', pcId: PCID, nonce: c.nonce, sig: sign(c.nonce) });
await new Promise((res) => setTimeout(res, 300));
ok(r.ok, 'valid fingerprint signature while locked: approved');
const line = approvals.join('');
ok(/^APPROVED\t.+\t.+\tsecret-for-test\tTest phone\r?\n$/.test(line), `lock-screen tile received the sign-in details: ${JSON.stringify(line.replace('secret-for-test', '<pw>'))}`);
r = await call({ cmd: 'approve', phoneId: 'p1', pcId: PCID, nonce: c.nonce, sig: sign(c.nonce) });
ok(!r.ok, 'replaying the same approval refused');

for (let i = 0; i < 6; i++) r = await call({ cmd: 'challenge', phoneId: 'p1' });
ok(!r.ok && /Too many/.test(r.reason), 'rate limit after 5 challenges a minute');

r = await call({ cmd: 'untrust', phoneId: 'p1' });
r = await call({ cmd: 'challenge', phoneId: 'p1' });
ok(!r.ok, 'untrusted phone is refused immediately');
r = await call({ cmd: 'remove' });
st = await call({ cmd: 'status' });
ok(r.ok && !st.setUp, 'remove wipes everything');
cp.destroy();
process.exit();
