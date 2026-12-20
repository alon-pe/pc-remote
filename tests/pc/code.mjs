import crypto from 'node:crypto';
import { SecureWS } from './securews.mjs';
// 1.3.6: connecting with a 6-digit code (Home ג€÷ Code). Plays the phone that types the code.
// Start PC Remote with:
//   PCREMOTE_TEST_DATA=<empty folder>  PCREMOTE_TEST_CODE=482915  PCREMOTE_TEST_APPROVE=yes  (and --no-admin)
// Usage: node code.mjs
const CODE = '482915';
const ok = (cond, msg) => { console.log(`${cond ? 'PASS' : 'FAIL'}  ${msg}`); if (!cond) process.exitCode = 1; };
const topicFor = (code) => 'pcc' + crypto.createHash('sha256').update(`pcremote-code|${code}`).digest('hex').slice(0, 40);
const aad = Buffer.from('pcremote-code-v1');

/** Knocks with a code; resolves to the opened link, or null when nobody answers within [seconds]. */
async function join(code, seconds = 15) {
  const ecdh = crypto.createECDH('prime256v1');
  const mine = ecdh.generateKeys();
  const id = crypto.randomBytes(8).toString('base64url');
  const url = `https://ntfy.sh/${topicFor(code)}`;
  const knock = { t: 'codeknock', id, epk: mine.toString('base64'), kind: 'phone', n: 'code-test', ts: Math.floor(Date.now() / 1000) };
  const posted = await (await fetch(url, { method: 'POST', body: JSON.stringify(knock) })).json();
  for (let i = 0; i < seconds; i++) {
    await new Promise((r) => setTimeout(r, 1000));
    const text = await (await fetch(`${url}/json?poll=1&since=${posted.id}`)).text();
    for (const line of text.split(String.fromCharCode(10)).filter(Boolean)) {
      let m;
      try { m = JSON.parse(JSON.parse(line).message); } catch { continue; }
      if (m?.t !== 'codeoffer' || m.re !== id) continue;
      const theirs = Buffer.from(m.epk, 'base64');
      const shared = ecdh.computeSecret(theirs);
      const salt = crypto.createHash('sha256').update(Buffer.concat([mine, theirs])).digest();
      const key = Buffer.from(crypto.hkdfSync('sha256', shared, salt, Buffer.from(`pcremote-code|${code}`), 32));
      const b = Buffer.from(m.box, 'base64url');
      const d = crypto.createDecipheriv('aes-256-gcm', key, b.subarray(0, 12));
      d.setAAD(aad);
      d.setAuthTag(b.subarray(b.length - 16));
      return JSON.parse(Buffer.concat([d.update(b.subarray(12, b.length - 16)), d.final()]).toString()).link;
    }
  }
  return null;
}

// ---- 1. a wrong code: nobody answers
ok((await join('000001', 6)) === null, 'a wrong code gets no answer');

// ---- 2. the right code: the PC's Connect link, readable only with this side's key
const link = await join(CODE);
ok(typeof link === 'string' && link.startsWith('pcremote://connect?'), `the code gives the Connect link: ${link?.slice(0, 60)}ג€¦`);
const q = new URL(link.replace('pcremote://', 'http://x/')).searchParams;
ok(q.get('id') && /^[0-9a-f]{64}$/.test(q.get('fp') ?? '') && q.get('tk') && q.get('h') && q.get('p'), 'link has id, fp, tk, addresses and port');
ok(q.get('h').split(',').every((h) => /^\d+\.\d+\.\d+\.\d+$/.test(h)), 'addresses are dotted (the code never goes through a chat app)');

// ---- 3. works once
ok((await join(CODE, 8)) === null, 'the same code again gets no answer (works once)');

// ---- 4. connect with the link: the PC asks about the device, then lets it in
{
  const ws = new SecureWS(`ws://127.0.0.1:${q.get('p')}/ws`, { showAsking: true });
  const queue = []; let waiter = null;
  ws.onmessage = (e) => { queue.push(e.data); if (waiter) { const w = waiter; waiter = null; w(); } };
  const next = async (ms = 10000) => {
    if (!queue.length) await Promise.race([new Promise((r) => (waiter = r)), new Promise((_, j) => setTimeout(() => j(new Error('timeout')), ms))]);
    return JSON.parse(queue.shift());
  };
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  ws.send(JSON.stringify({ t: 'hi' }));
  const ch = await next();
  ok(ch.t === 'challenge' && ch.id === q.get('id'), 'the PC in the link answers');
  ws.send(JSON.stringify({ t: 'auth', dev: 'code-test', pid: 'code-test-phone', tk: q.get('tk') }));
  const seen = [];
  let r;
  do { r = await next(); seen.push(r.t); } while (r.t !== 'welcome' && r.t !== 'denied');
  ok(seen.includes('asking'), `the person at the PC is asked to allow it (${seen.join(', ')})`);
  ok(r.t === 'welcome', `then it's in (${r.t})`);
  ws.close();
}
process.exit();
