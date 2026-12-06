// node tools/web-net-check.mjs <module.wasm>...
// The browser host's network (host/web: run-module.mjs, io-worker.mjs, il2wasm-web.mjs's pageNet; host/io-core.mjs) in a
// headless browser (Playwright's Chromium; IL2WASM_BROWSER: another Chromium's path) against tools/net-test-server.mjs on
// another port (a cross-origin server, as a page's API usually is: CORS applies):
//   - each module (built from a network program, e.g. tests/Il2Wasm.IL.Tests/FrameworkPrograms/f240_http_client.cs with
//     `Il2Wasm.IL.Tests framework artifacts/framework <program.cs> <out.wasm>`) runs in the page's workers, and its output
//     must equal the same module's under the Node host (host/run.mjs);
//   - a module with one thread (`IL2WASM_NO_THREADS=1`, no export __thread_entry) runs on the page's own thread instead
//     (run-page.mjs: the page's event loop drives it, its network is pageNet's), and its output must equal the same
//     module's under host/run.mjs --no-block;
//   - the page-thread path (pageNet: a module on the page's own thread, which may not block) is driven through its
//     imports by the page's script: a GET and a WebSocket echo, whose completions come from the page's loop through the
//     module's export il2wasm_host_complete (here the script's own function).
// Exit code 0 when everything agrees.
import { spawn, spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, cpSync, writeFileSync, readFileSync, rmSync } from 'node:fs';
import { join, dirname, basename, resolve } from 'node:path';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { serve } from '../host/web/server.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const modules = process.argv.slice(2).map((m) => resolve(m));

// the test server
const server = spawn(process.execPath, [join(root, 'tools', 'net-test-server.mjs')], { stdio: ['pipe', 'pipe', 'inherit'] });
const port = await new Promise((done) => server.stdout.once('data', (d) => done(+/listening (\d+)/.exec(String(d))[1])));
const api = `http://127.0.0.1:${port}`;

// the site: the browser host and the modules
const site = mkdtempSync(join(tmpdir(), 'il2wasm-web-net-'));
mkdirSync(join(site, 'host', 'web'), { recursive: true });
for (const f of ['io-core.mjs', 'natives.mjs']) cpSync(join(root, 'host', f), join(site, 'host', f));
for (const f of ['il2wasm-web.mjs', 'debuginfo.mjs', 'module-worker.mjs', 'run-module.mjs', 'run-page.mjs', 'vfs.mjs', 'io-worker.mjs']) cpSync(join(root, 'host', 'web', f), join(site, 'host', 'web', f));
modules.forEach((m, i) => cpSync(m, join(site, `m${i}.wasm`)));
writeFileSync(join(site, 'index.html'), `<!DOCTYPE html><meta charset="utf-8"><title>net check</title><script type="module">
import { runModule } from './host/web/run-module.mjs';
import { pageNet } from './host/web/il2wasm-web.mjs';
import { runOnPage } from './host/web/run-page.mjs';
window.runIt = async (url, api) => { const r = await runModule({ module: url, env: { IL2WASM_TEST_SERVER: api }, pool: 8 }); return { exit: r.exit, output: r.output }; };
// (a module with one thread, on the page's own thread: its exit code once Main's task has ended and the page's loop has run on)
window.runOnPageIt = async (url, api) => {
  let output = '';
  const r = await runOnPage({ module: url, env: { IL2WASM_TEST_SERVER: api }, onOutput: (t) => { output += t; } });
  const exit = await r.mainDone;
  await new Promise((done) => setTimeout(done, 100));
  r.end();
  return { exit, output };
};
// the page-thread path, driven through the imports as a module would call them
window.pageThread = async (api) => {
  const memory = new WebAssembly.Memory({ initial: 2 });
  let wake = null;
  const u16 = (at, s) => { const v = new DataView(memory.buffer); for (let i = 0; i < s.length; i++) v.setUint16(at + 2 * i, s.charCodeAt(i), true); return s.length; };
  const str = (at, n) => { const v = new DataView(memory.buffer); let s = ''; for (let i = 0; i < n; i++) s += String.fromCharCode(v.getUint16(at + 2 * i, true)); return s; };
  // (the module's export, as the host-driven event loop has it: a failure's message read through the import)
  const done = [];
  const exports = { il2wasm_host_complete: (op, result, length) => {
    let message;
    if (length >= 0) { net.imports.host_completion_message(op, 20000, length); message = str(20000, length); }
    done.push({ op, result, message }); wake?.();
  } };
  const net = pageNet(() => memory, () => exports);
  const next = async () => { for (;;) { const c = done.shift(); if (c) return c; await new Promise((r) => { wake = r; }); } };
  const out = [];
  // GET /text: the block of no headers and no options is [2, 1,'0', 1,'0']
  const h = net.imports.http_create_controller();
  const ulen = u16(1000, api + '/text');
  u16(3000, String.fromCharCode(2, 1) + '0' + String.fromCharCode(1) + '0');
  out.push('fetch ' + net.imports.http_fetch(h, 1, 1000, ulen, 3000, 5, 0, -1, 4000, 100));
  let c = await next();
  out.push('op ' + c.op + ' ' + (c.message ?? 'ok') + ' status ' + net.imports.http_status(h));
  net.imports.http_body_length(h, 2);
  c = await next();
  const n = net.imports.http_body(h, 8000, c.result);
  out.push('body ' + new TextDecoder().decode(new Uint8Array(memory.buffer, 8000, n).slice()));
  // a WebSocket: open, send "hi", receive it
  const wlen = u16(1000, api.replace('http', 'ws') + '/ws/echo');
  const ws = net.imports.ws_create(1000, wlen, 0, -1, 12000, 4000, 100);
  out.push('ws_open ' + net.imports.ws_open(ws, 3));
  c = await next();
  out.push('open ' + c.op + ' ' + (c.message ?? 'ok') + ' state ' + net.imports.ws_state(ws));
  new Uint8Array(memory.buffer).set([104, 105], 9000);
  out.push('ws_send ' + net.imports.ws_send(ws, 4, 9000, 2, 0, 1));
  const r = net.imports.ws_receive(ws, 5, 9100, 16);
  if (r === 0) c = await next();
  const st = new Int32Array(memory.buffer, 12000, 3);
  out.push('received ' + new TextDecoder().decode(new Uint8Array(memory.buffer, 9100, st[0]).slice()) + ' type ' + st[1] + ' end ' + st[2]);
  return out.join('\\n');
};
window.ready = true;
</script>`);
const web = await serve(site, 0);

const require = createRequire(import.meta.url);
let chromium;
try { ({ chromium } = require('playwright')); } catch { console.error('web-net-check: no Playwright here (a headless browser is needed)'); process.exit(2); }
const browser = await chromium.launch(process.env.IL2WASM_BROWSER ? { executablePath: process.env.IL2WASM_BROWSER } : {});
let failed = 0;
try {
  const page = await browser.newPage();
  page.on('console', (m) => { if (m.type() === 'error') console.log('  [page] ' + m.text()); });
  await page.goto(web.url + 'index.html');
  await page.waitForFunction(() => window.ready === true);
  for (let i = 0; i < modules.length; i++) {
    const oneThread = !WebAssembly.Module.exports(new WebAssembly.Module(readFileSync(modules[i]))).some((x) => x.name === '__thread_entry');
    const node = spawnSync(process.execPath, [join(root, 'host', 'run.mjs'), modules[i], ...(oneThread ? ['--no-block'] : [])], { env: { ...process.env, IL2WASM_TEST_SERVER: api }, encoding: 'utf8' });
    const want = (node.stdout + node.stderr).replace(/\r\n/g, '\n');
    const got = await page.evaluate(([f, u, a]) => window[f](u, a), [oneThread ? 'runOnPageIt' : 'runIt', `m${i}.wasm`, api]);
    const same = got.output === want && got.exit === node.status;
    console.log(`${same ? 'ok  ' : 'FAIL'} ${basename(modules[i])}: ${oneThread ? 'on the page\'s own thread' : 'in the page\'s workers'}, the browser host's output ${same ? 'equals' : 'differs from'} the Node host's${oneThread ? ' (--no-block)' : ''} (exit ${got.exit})`);
    if (!same) { failed++; console.log('  node:\n' + want.replace(/^/gm, '    | ') + '\n  browser:\n' + got.output.replace(/^/gm, '    | ')); }
  }
  const want = ['fetch 0', 'op 1 ok status 200', 'body hello from the test server', 'ws_open 0', 'open 3 ok state 1', 'ws_send 1', 'received hi type 0 end 1'].join('\n');
  const got = await page.evaluate((a) => window.pageThread(a), api);
  const same = got === want;
  console.log(`${same ? 'ok  ' : 'FAIL'} the page-thread path (pageNet): a GET and a WebSocket echo through the imports`);
  if (!same) { failed++; console.log(got.replace(/^/gm, '    | ')); }
} finally {
  await browser.close();
  web.server.close();
  server.kill();
  rmSync(site, { recursive: true, force: true });
}
process.exit(failed ? 1 : 0);
