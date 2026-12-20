import { SecureWS } from './securews.mjs';
// Checks the new protocol bits: monitors carry device names, streaming by device, window list.
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const ws = new SecureWS('ws://127.0.0.1:47800/ws'); ws.binaryType = 'arraybuffer';
const q = []; let wake = null;
ws.onmessage = (e) => { q.push(e.data); wake?.(); };
const next = async (pred = () => true, ms = 6000) => {
  const end = Date.now() + ms;
  for (;;) {
    const i = q.findIndex(pred); if (i >= 0) return q.splice(i, 1)[0];
    if (Date.now() > end) throw new Error('timeout');
    await new Promise((r) => { wake = r; setTimeout(r, 100); });
  }
};
const json = (t) => (d) => typeof d === 'string' && JSON.parse(d).t === t;
await new Promise((r) => (ws.onopen = r));
const send = (o) => ws.send(JSON.stringify(o));
send({ t: 'hi' }); await next(json('challenge'));
send({ t: 'auth', dev: 'smoke2', pid: 'test-phone-1' });
const w = JSON.parse(await next(json('welcome')));
ok(w.extra === true, `welcome says extra screen allowed`);
ok(w.monitors.every((m) => m.dev && m.dev.startsWith('\\\\.\\DISPLAY')), `monitors have device names: ${w.monitors.map((m) => m.dev).join(', ')}`);

const second = w.monitors.find((m) => !m.primary) ?? w.monitors[0];
send({ t: 'scr', on: true, dev: second.dev, w: 640, q: 40 });
const s = JSON.parse(await next(json('scr')));
ok(s.on && s.dev === second.dev, `stream targets ${s.dev} (${s.w}x${s.h})`);
const f = await next((d) => d instanceof ArrayBuffer);
ok(new Uint8Array(f)[0] === 0xff, `got a frame from that screen (${f.byteLength} bytes)`);
send({ t: 'scr', on: false });

send({ t: 'scr', on: true, xs: true });
const s2 = JSON.parse(await next((d) => json('scr')(d) && JSON.parse(d).on === false));
ok(s2.reason?.includes("isn't on"), `extra-screen stream refused while extra screen is off: "${s2.reason}"`);

send({ t: 'wins' });
const wins = JSON.parse(await next(json('wins')));
ok(Array.isArray(wins.list) && wins.list.length > 0, `window list: ${wins.list.length} windows, e.g. "${wins.list[0]?.title}" (${wins.list[0]?.app})`);
ok(wins.list.every((x) => x.here === false), 'no window is on a phone screen yet');

send({ t: 'movewin', h: wins.list[0].h });
const mv = JSON.parse(await next(json('moved')));
ok(mv.ok === false, 'moving a window without an extra screen is refused');
send({ t: 'bye' }); setTimeout(() => process.exit(), 200);
