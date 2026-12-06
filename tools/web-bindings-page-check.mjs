// Web API bindings in a real browser (docs/WEB-BINDINGS.md): tests/Packages/WebBindingPage, whose [WebMember] and [JSBody]
// P/Invokes name real members of the DOM, fetch and TextEncoder, is built with --no-threads and runs in Chromium on the page's
// main thread (host/web/run-page.mjs: the page's event loop drives it), its generated web.glue.mjs loaded from beside the
// module through il2wasm.hostimports. Its output must be the expected one (shipped and checked), and the DOM must show what
// the C# did. This is the glue against real browser objects and shared memory, which the fake web of
// tools/web-bindings-check.mjs (Node) cannot be.
//   node tools/web-bindings-page-check.mjs        (needs Playwright's Chromium: require('playwright'))
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { serve } from '../host/web/server.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const cli = join(root, 'src', 'Il2Wasm.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2wasm.exe' : 'il2wasm');
const expected = `text: héllo 😀 (DIV)
missing attribute: (null)
no match: True
identity: True False True
max: 2.5, safe: 9007199254740991
error: SyntaxError
clicked: click False
clicked: click False
dispatched: True
clicks: 2
encoded: 6 0,0,104,195,169,108,108,111,0,0,0,0
webgl: 0 0,-2,3.25,4
count: 1
status: 200
body: hello from the server
json: SyntaxError
cleared: []
done
`;
const { chromium } = createRequire(import.meta.url)('playwright');
const { server, url } = await serve(root, 0);
const browser = await chromium.launch();
let bad = 0;
try {
  for (const checked of [false, true]) {
    const mode = checked ? 'checked' : 'shipped';
    const rel = `tests/out/web-bindings-page/${mode}`;
    const dir = join(root, rel);
    const c = spawnSync(cli, [join(root, 'tests', 'Packages', 'WebBindingPage'), '-o', join(dir, 'page.wasm'), '--no-threads', ...(checked ? ['--checked'] : [])], { encoding: 'utf8' });
    if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
    writeFileSync(join(dir, 'hello.txt'), 'hello from the server\n');
    writeFileSync(join(dir, 'index.html'), `<!doctype html><meta charset="utf-8"><body><script type="module">
import { runOnPage } from '/host/web/run-page.mjs';
const log = [];
const run = await runOnPage({ module: '/${rel}/page.wasm', onOutput: (t, e) => log.push((e ? 'ERR ' : '') + t) });
const code = await run.mainDone;
run.end();
window.__result = { log: log.join(''), code, box: document.querySelector('#box')?.textContent ?? null };
</script>`);
    const page = await browser.newPage();
    page.on('pageerror', (e) => { console.error(`${mode}: page error:`, e.message); bad++; });
    await page.goto(url + rel + '/index.html');
    await page.waitForFunction(() => window.__result, null, { timeout: 60000 });
    const r = await page.evaluate(() => window.__result);
    // ([AllowShared]: the WebGL members take views, never copies; encodeInto, without it, copies over shared memory)
    const glue = readFileSync(join(dir, 'web.glue.mjs'), 'utf8');
    const fn = (field) => glue.slice(glue.indexOf(JSON.stringify(field)), glue.indexOf('\n    },', glue.indexOf(JSON.stringify(field))));
    if (!/new Float32Array\(memory\.buffer, p2, p2n\)/.test(fn('WebGL2RenderingContext.bufferData/m~/hi{fiv')) || /span\(|back\(/.test(fn('WebGL2RenderingContext.getBufferSubData/m~/hii[fv'))
      || !/span\(Uint8Array/.test(fn('TextEncoder.encodeInto/m/hs[Ah'))) { console.error(`${mode}: [AllowShared] views or copies not as declared`); bad++; }
    const ok = r.log === expected && r.code === 0 && r.box === 'done from C#';
    console.log(`page in Chromium, ${mode}: ${ok ? 'pass' : 'FAIL'}`);
    if (!ok) { bad++; console.log(JSON.stringify(r, null, 1)); }
    await page.close();
  }
} finally { await browser.close(); server.close(); }
process.exit(bad ? 1 : 0);
