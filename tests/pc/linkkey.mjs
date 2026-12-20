import { SecureWS } from './securews.mjs';
const TEST_KEY = 'q8Gm1rH0b3kq0iJm8w2yX1g9pTqf5sQ3nV7cL2eA0dU'; // same test key as internet.mjs
// 1.2.16: My phone and trusted phones get the internet link key in `welcome` (rk), so they find "Send to my phone"
// messages and invites even if they connected without scanning a code that carries it. Other devices don't.
// Start the test copy with PCREMOTE_TEST_DATA=<empty folder> PCREMOTE_TEST_REMOTE_KEY=<internet.mjs TEST_KEY>
// PCREMOTE_TEST_NO_UPNP=1 and PCREMOTE_TEST_APPROVE=trust (expects the key) or =yes (expects none).
// Usage: node linkkey.mjs trust|yes

const mode = process.argv[2] ?? 'trust';
const ws = new SecureWS('ws://127.0.0.1:47800/ws');
const welcome = await new Promise((resolve, reject) => {
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    if (m.t === 'challenge') ws.send(JSON.stringify({ t: 'auth', dev: `linkkey-test ${mode}`, pid: `linkkey-${mode}` }));
    if (m.t === 'welcome' || m.t === 'denied') resolve(m);
  };
  ws.onopen = () => ws.send(JSON.stringify({ t: 'hi' }));
  ws.onerror = reject;
  setTimeout(() => resolve({ t: 'timeout' }), 15000);
});
ws.close();
const ok = mode === 'trust' ? welcome.t === 'welcome' && welcome.rk === TEST_KEY : welcome.t === 'welcome' && !welcome.rk;
console.log(`${ok ? 'PASS' : 'FAIL'}  ${mode === 'trust' ? 'trusted device gets the link key' : 'device allowed this time gets no link key'} (${welcome.t}, rk ${welcome.rk ? 'present' : 'absent'})`);
process.exit(ok ? 0 : 1);
