// Service (console mode) + real helper (as this user) : the app's input stream reaches the helper only
// when the PC is "locked" and the setting is on. Uses PowerShell to read the cursor position.
import net from 'node:net';
import { spawn, execSync } from 'node:child_process';
const ok = (c, m) => { console.log(`${c ? 'PASS' : 'FAIL'}  ${m}`); if (!c) process.exitCode = 1; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const exe = process.argv[2];

function svc(req) {
  return new Promise((resolve, reject) => {
    const s = net.connect('\\\\.\\pipe\\PcRemoteUnlock.App'); let buf = '';
    s.on('data', (d) => { buf += d; if (buf.includes('\n')) { s.end(); resolve(JSON.parse(buf.split('\n')[0])); } });
    s.on('error', reject); s.write(JSON.stringify(req) + '\n');
  });
}
const cursorX = () => Number(execSync(`powershell -NoProfile -Command "Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.Cursor]::Position.X"`).toString().trim());

let st = await svc({ cmd: 'status' });
ok(st.lockInput === false, 'lock-screen control is off by default');
ok((await svc({ cmd: 'set_lock_input', on: true })).ok, 'turned on');

// the helper (normally started by the service as SYSTEM on the lock screen)
const helper = spawn(exe, ['--lockscreen-input'], { stdio: 'ignore' });
await sleep(4000);

// the app's persistent input stream
const stream = net.connect('\\\\.\\pipe\\PcRemoteUnlock.App');
await new Promise((r) => stream.once('connect', r));
stream.write('{"cmd":"input_stream"}\n');
const reply = await new Promise((r) => stream.once('data', (d) => r(JSON.parse(d.toString()))));
ok(reply.ok && reply.stream, 'input stream opened');

const x0 = cursorX();
stream.write('{"t":"m","dx":40,"dy":0}\n'); await sleep(500);
ok(Math.abs(cursorX() - x0) < 2, 'PC not locked: input is NOT passed on');
let shot = await svc({ cmd: 'lock_shot', x: 0, y: 0, w: 800, h: 600, maxW: 400 });
ok(!shot.ok, `PC not locked: no lock-screen picture (${shot.reason})`);

await svc({ cmd: 'debug_lock', on: true }); await sleep(200);
const x1 = cursorX();
stream.write('{"t":"m","dx":40,"dy":0}\n'); await sleep(500);
const x2 = cursorX();
ok(x2 - x1 >= 20, `locked + allowed: helper moved the pointer (${x1} -> ${x2})`);
stream.write('{"t":"m","dx":-40,"dy":0}\n'); await sleep(300);
// 1.5.2: a PC viewer's absolute pointer and the lock-screen picture
stream.write('{"t":"abs","x":321,"y":222}\n'); await sleep(400);
ok(cursorX() === 321, `absolute pointer move reaches the helper (x = ${cursorX()})`);
shot = await svc({ cmd: 'lock_shot', x: 0, y: 0, w: 800, h: 600, maxW: 400 });
const jpg = shot.ok ? Buffer.from(shot.jpg, 'base64') : Buffer.alloc(0);
ok(shot.ok && jpg[0] === 0xff && jpg[1] === 0xd8, `locked + allowed: lock-screen picture (${jpg.length} bytes JPEG${shot.ok ? '' : ', ' + shot.reason})`);
if (jpg.length > 0) ok(jpg.readUInt16BE(jpg.indexOf(Buffer.from([0xff, 0xc0])) + 7) === 400, 'scaled down to the width asked for');

await svc({ cmd: 'set_lock_input', on: false }); await sleep(300);
const x3 = cursorX();
stream.write('{"t":"m","dx":40,"dy":0}\n'); await sleep(500);
ok(Math.abs(cursorX() - x3) < 2, 'setting turned off: input is NOT passed on (helper stopped)');
await sleep(500);
shot = await svc({ cmd: 'lock_shot', x: 0, y: 0, w: 800, h: 600 });
ok(!shot.ok, `setting off: no lock-screen picture (${shot.reason})`);
ok(helper.exitCode !== null, `helper exited when turned off (exit ${helper.exitCode})`);

stream.destroy();
try { helper.kill(); } catch {}
await svc({ cmd: 'remove' });
process.exit();
