// A module with one thread on a real browser page's main thread (host/web/run-page.mjs; Boundary/EventLoop.cs): the page variant
// of tests/Packages/HostImportProbe (built with --no-threads, as tools/host-imports-check.mjs builds it) runs in Chromium through
// Playwright, and its output must be what host-imports-check expects of host/run.mjs --no-block: the page's own event loop drives
// it (setTimeout timers, the pool's work, an export the package's JavaScript calls after Main has returned, the exception that
// ends it).
//   node tools/page-check.mjs        (needs Playwright's Chromium: require('playwright'))
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { serve } from '../host/web/server.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const cli = join(root, 'src', 'Il2Wasm.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2wasm.exe' : 'il2wasm');
const dir = join(root, 'tests', 'out', 'page-check');
const c = spawnSync(cli, [join(root, 'tests', 'Packages', 'HostImportProbe'), '-o', join(dir, 'probe.wasm'), '--no-threads'], { encoding: 'utf8' });
if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
writeFileSync(join(dir, 'index.html'), `<!doctype html><meta charset="utf-8"><pre id="out"></pre><script type="module">
import { runOnPage } from '/host/web/run-page.mjs';
const log = [];
// (the package's console.log, the title line, is the page's console: kept in order with the module's output)
const origLog = console.log; console.log = (...a) => { log.push(a.join(' ') + '\\n'); origLog(...a); };
const run = await runOnPage({ module: '/tests/out/page-check/probe.wasm', args: ['page'], onOutput: (t, e) => log.push((e ? 'ERR ' : '') + t) });
const code = await run.mainDone;
// (the program goes on after Main: wait until it has ended, at the exception the last event throws)
for (let i = 0; i < 100 && !run.ended(); i++) await new Promise((r) => setTimeout(r, 20));
await new Promise((r) => setTimeout(r, 100));
window.__result = { log: log.join(''), code, ended: run.ended() };
</script>`);
const expected = 'title: héllo from C#\nadd 42\nevent 3\nevent 4\nevents 7\nmissing: DllNotFoundException\nawaiting the host\ncompleted from an export: 5\nlast await done\nevent after main 9, events 7\nERR Unhandled exception. System.InvalidOperationException: from an event after Main\n';
const { chromium } = createRequire(import.meta.url)('playwright');
const { server, url } = await serve(root, 0);
const browser = await chromium.launch();
let bad = 0;
try {
  const page = await browser.newPage();
  page.on('pageerror', (e) => { console.error('page error:', e.message); bad++; });
  await page.goto(url + 'tests/out/page-check/index.html');
  await page.waitForFunction(() => window.__result, null, { timeout: 30000 });
  const r = await page.evaluate(() => window.__result);
  // (the exception's report goes on with its stack trace: its first line is compared)
  const got = r.log.replace(/(ERR Unhandled exception[^\n]*\n)[\s\S]*$/, '$1');
  const ok = got === expected && r.code === 0 && r.ended && !/event after main 17/.test(r.log);
  console.log(`page in Chromium: ${ok ? 'pass' : 'FAIL'}`);
  if (!ok) { bad++; console.log(JSON.stringify(r, null, 1)); }
} finally { await browser.close(); server.close(); }
process.exit(bad ? 1 : 0);
