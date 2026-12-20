import { execFileSync } from 'node:child_process';
import { SecureWS } from './securews.mjs';
// 1.3.6: a PC viewer's key-down whose key-up got lost doesn't stay stuck on the controlled PC (Alt stuck turned
// double-clicks into "Properties"). Uses left Shift (harmless). Runs PC Remote on THIS PC: start it with
// PCREMOTE_TEST_DATA=<empty folder> and PCREMOTE_TEST_APPROVE=yes. Usage: node stuck-keys.mjs
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const SHIFT = 0xa0;

/** Is left Shift down on this PC (as Windows sees it)? */
function shiftDown() {
  const ps = 'Add-Type -Name K -Namespace W -MemberDefinition \'[DllImport("user32.dll")] public static extern short GetAsyncKeyState(int k);\'; ' +
    `if ([W.K]::GetAsyncKeyState(${SHIFT}) -band 0x8000) { 'down' } else { 'up' }`;
  return execFileSync('powershell', ['-NoProfile', '-Command', ps]).toString().trim() === 'down';
}

async function viewer() {
  const ws = new SecureWS('ws://127.0.0.1:47800/ws');
  const msgs = [];
  ws.onmessage = (e) => typeof e.data === 'string' && msgs.push(JSON.parse(e.data));
  await new Promise((r) => (ws.onopen = r));
  ws.send(JSON.stringify({ t: 'hi' }));
  for (let i = 0; i < 50 && !msgs.some((m) => m.t === 'challenge'); i++) await sleep(50);
  ws.send(JSON.stringify({ t: 'auth', dev: 'stuck-keys test', pid: 'pc-stucktest' }));
  for (let i = 0; i < 100 && !msgs.some((m) => m.t === 'welcome'); i++) await sleep(50);
  return ws;
}

ok(!shiftDown(), 'Shift is up to begin with');
let ws = await viewer();
ws.send(JSON.stringify({ t: 'kd', vk: SHIFT, ext: false }));
await sleep(400);
ok(shiftDown(), 'the viewer holds Shift down on this PC');
// A click that says no modifier is held on the viewer's keyboard (a left-button "up" only: nothing gets clicked).
ws.send(JSON.stringify({ t: 'b', b: 'l', a: 'up', mods: [] }));
await sleep(400);
ok(!shiftDown(), 'its next click lets go of the Shift whose key-up was lost');

ws.send(JSON.stringify({ t: 'kd', vk: SHIFT, ext: false }));
await sleep(400);
ws.send(JSON.stringify({ t: 'b', b: 'l', a: 'up', mods: [SHIFT] }));
await sleep(400);
ok(shiftDown(), 'a click while Shift is really held keeps it (Shift+click still works)');
ws.close();
await sleep(1200);
ok(!shiftDown(), 'the viewer disconnecting lets go of the keys it held');
if (shiftDown()) execFileSync('powershell', ['-NoProfile', '-Command', '$w = New-Object -ComObject WScript.Shell; $w.SendKeys("+")']);
process.exit();
