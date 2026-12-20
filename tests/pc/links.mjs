// 1.2.8: PC Remote links on the PC. Runs `PcRemote.exe --link-test` (no server needed) and checks:
// the invite address matches the phone's (sha256("pcremote-invite|" + key + "|" + phoneId)), and links are read
// as pcremote:// while web links are refused.
// Usage: node links.mjs <path-to-PcRemote.exe>
import { execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const exe = process.argv[2];
const out = path.join(os.tmpdir(), `pcremote-link-test-${process.pid}.json`);
execFileSync(exe, ['--link-test', out], { timeout: 30000 });
const r = JSON.parse(fs.readFileSync(out, 'utf8'));
fs.unlinkSync(out);

let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };
const rk = Buffer.from('WlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlo', 'base64url');
const want = 'pcr' + crypto.createHash('sha256').update(Buffer.concat([Buffer.from('pcremote-invite|'), rk, Buffer.from('|phone-1')])).digest('hex').slice(0, 40);
check(r.invite === want, `invite address ${r.invite}`);
check(r.plain === 'pcremote://join?n=A&id=1', 'pcremote:// link read');
check(r.other === null, 'web links refused');
check(r.packed === 'ac1c00d1' && r.packedV6 === 'fe80::1', `1.3.2: addresses in chat links have no dots (${r.packed})`);
check(r.message === 'pcremote://join?n=A&id=1', `1.3.1: link found inside a pasted chat message ${r.message}`);
console.log(failed ? `${failed} FAILED` : 'all passed');
process.exit(failed ? 1 : 0);
