// Minimal engine for tests: creates the shared memory, supplies il2wasm's engine imports, logs boundary calls.
// usage: node host/run.mjs module.wasm [export=main] [--pages N] [--max-pages N] [--no-block] [-- program arguments...]
// (the program's command line is the module's file name, then the arguments after --)
// --no-block: the host of a browser page's main thread, emulated (host/README.md, "A page's main thread"): the main thread
// must not block (main_can_block 0), and a module with one thread (il2wasm --no-threads) is driven by this host's event loop:
// Main returns and the program lives on; its timers are setTimeout, its pool's work a setTimeout 0 that calls il2wasm_work,
// its host operations' completions calls of il2wasm_host_complete, and a package's JavaScript may call its exports at any
// time. The program ends when nothing is left to run (no timer, no work, no host operation pending: Node's loop is empty; once an
// async Main has ended, a timer or host operation still pending no longer counts, as in .NET),
// or at an unhandled exception; the end-of-run reports (IL2WASM_PRINT_LIVE, the heap check) are made then.
import { readFileSync, writeFileSync } from 'node:fs';
import { il2wasmImports, threadImports, writeAll } from './engine.mjs';
import { startIo, hostDrivenCompletions } from './http.mjs';
import { inlineNet, usesNet } from './io-core.mjs';
import { openSnapshot } from './snapshot.mjs';
import { linkNatives, bindNatives, loadHostImports } from './natives.mjs';
import { dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';

const args = process.argv.slice(2);
const file = args[0];
let entry = 'main', pages = 256, maxPages = 16384, userMax = false, noBlock = false, shared = true;
globalThis.__il2wasmArgs = [file];
for (let i = 1; i < args.length; i++) {
  if (args[i] === '--') { globalThis.__il2wasmArgs.push(...args.slice(i + 1)); break; }
  if (args[i] === '--pages') pages = +args[++i];
  else if (args[i] === '--max-pages') { maxPages = +args[++i]; userMax = true; }
  else if (args[i] === '--no-block') noBlock = true;
  else entry = args[i];
}

const bytes = readFileSync(file);
const tRead = performance.now();
const module = new WebAssembly.Module(bytes);
const tModule = performance.now();
// the memory the module asks for (its import of env.memory: at least, at most, shared or not), unless the command line says more
{
  const leb = (p) => { let r = 0, s = 0, x; do { x = bytes[p.i++]; r += (x & 0x7f) * 2 ** s; s += 7; } while (x & 0x80); return r; };
  const p = { i: 8 };
  while (p.i < bytes.length) {
    const id = bytes[p.i++], size = leb(p), end = p.i + size;
    if (id === 2) {
      for (let n = leb(p); n > 0; n--) {
        const name = () => { const l = leb(p); const s = Buffer.from(bytes.subarray(p.i, p.i + l)).toString('utf8'); p.i += l; return s; };
        const mod = name(), field = name(), kind = bytes[p.i++];
        if (kind === 0) leb(p);
        else if (kind === 1) { p.i++; const f = leb(p); leb(p); if (f & 1) leb(p); }
        else if (kind === 2) {
          const f = leb(p), min = leb(p), max = f & 1 ? leb(p) : 65536;
          if (mod === 'env' && field === 'memory') { shared = (f & 2) !== 0; pages = Math.max(pages, min); maxPages = Math.min(Math.max(maxPages, pages), max); if (!userMax) maxPages = max; }
        }
        else if (kind === 3) p.i += 2;
        else if (kind === 4) { p.i++; leb(p); }
      }
      break;
    }
    p.i = end;
  }
}
// IL2WASM_SNAPSHOT=<file>: the module's state kept from one process to the next (host/snapshot.mjs)
const snapshot = process.env.IL2WASM_SNAPSHOT ? openSnapshot(process.env.IL2WASM_SNAPSHOT, bytes, globalThis.__il2wasmArgs.slice(1)) : null;
let threadsStarted = false, httpUsed = false;
// (shared memory for a module with threads; a module that runs no thread may declare unshared memory, and gets it)
const memory = new WebAssembly.Memory({ initial: pages, maximum: maxPages, shared });
let buf = '';
let reported = false; // (an exception was reported: a trap that follows is the instance ending itself, as FailFast and a finalizer's exception end it)
const flush = () => { if (buf) { writeAll(1, buf); buf = ''; } };
let threaded = process.env.IL2WASM_UNBUFFERED === "1"; // once a worker exists (or IL2WASM_UNBUFFERED=1), output is written through at once so it interleaves in order
// (--no-block, set below: through at once too, as a package's JavaScript writes its own and calls the module from its own loop)
// (the host's event loop, --no-block: the export calls it makes run one at a time from Node's loop, never inside a call into
// the module; after an unhandled exception it makes none, as the process would have ended)
let ended = false, mainPending = false, mainDone = false, hostTimer = null, instance = null;
const callExport = (name, ...a) => { if (ended) return; try { instance.exports[name](...a); } finally { flush(); } };
const out = {
  mainCanBlock: !noBlock, // (a Node process: its main thread may wait; --no-block: a page's may not)
  loop: noBlock ? {
    scheduleTimer: (ms) => { if (hostTimer) clearTimeout(hostTimer); hostTimer = setTimeout(() => { hostTimer = null; callExport('il2wasm_timers'); }, ms); if (mainDone) hostTimer.unref(); },
    scheduleWork: () => { setTimeout(() => callExport('il2wasm_work'), 0); },
    mainAsync: () => { mainPending = true; },
    mainFinished: (code) => { mainPending = false; mainDone = true; hostTimer?.unref(); /* (once the async Main has ended a timer does not keep the process alive, as in .NET: e.g. HttpClient's timeout, whose host timer stays set after its token source is disposed) */ if (code !== 0 && process.exitCode === undefined) process.exitCode = code; },
  } : undefined,
  write: (s) => { if (threaded) { writeAll(1, s); return; } buf += s; if (buf.length > 65536) flush(); },
  error: (type, message, stack) => {
    flush();
    reported = true;
    process.stderr.write(`Unhandled exception. ${type}: ${message}${stack ? '\n' + stack : ''}\n`);
    process.exitCode = 3;
    if (noBlock) { ended = true; if (hostTimer) clearTimeout(hostTimer); hostTimer = null; }
  },
};
if (noBlock) threaded = true;
const spawned = () => { threadsStarted = true; if (!threaded) { flush(); threaded = true; } };
const imports = { env: { memory }, il2wasm: { ...il2wasmImports(module, () => memory, out), ...threadImports(module, memory, out, spawned) } };
// the native libraries the module links (host/natives.mjs), from the module's directory
Object.assign(imports, linkNatives(module, memory, (f) => readFileSync(join(dirname(file), f))));
// the host imports the program's packages declare, with the JavaScript they carried (host/natives.mjs)
Object.assign(imports, await loadHostImports(module, memory, (f) => pathToFileURL(join(dirname(file), f)).href));
// any other import is an engine boundary method: log the call (stub boundary, proof 3)
for (const imp of WebAssembly.Module.imports(module)) {
  if (imp.kind !== 'function') continue;
  imports[imp.module] ??= {};
  if (imports[imp.module][imp.name]) continue;
  imports[imp.module][imp.name] = (...a) => { buf += `[engine] ${imp.module}.${imp.name}(${a.join(', ')})\n`; return 0; };
}
// (a module with threads: a worker is made ready now, so its first thread starts at once)
if (WebAssembly.Module.exports(module).some((x) => x.name === '__thread_entry')) imports.il2wasm.__prewarm();
// the network (host/io-core.mjs): on shared memory in the I/O worker, which reads and writes the module's memory itself (with
// --no-block its completions come through the host's loop); a module on unshared memory runs the handlers on this thread,
// as a page's main thread does (io-core.mjs's inlineNet; web/il2wasm-web.mjs's pageNet), which needs the host's loop
// (--no-block): a module that blocks this thread could never see its fetch settle
if (shared) {
  startIo(module, memory);
  if (noBlock) hostDrivenCompletions(imports.il2wasm, (op, result, length) => callExport('il2wasm_host_complete', op, result, length), () => ended, () => mainDone);
} else if (usesNet(module)) {
  if (noBlock) Object.assign(imports.il2wasm, inlineNet(() => memory, { deliver: (op, result, length) => callExport('il2wasm_host_complete', op, result, length), warn: (t) => process.stderr.write(t + '\n') }).imports);
  else for (const k of Object.keys(imports.il2wasm)) if (k.startsWith('http_') || k.startsWith('ws_') || k.startsWith('host_completion')) imports.il2wasm[k] = () => { throw new Error('il2wasm host: the network of a module on unshared memory needs the host\'s event loop: run it with --no-block'); };
}
if (snapshot) for (const k of Object.keys(imports.il2wasm)) if (k.startsWith('http_') || k.startsWith('ws_')) { const f = imports.il2wasm[k]; imports.il2wasm[k] = (...a) => { httpUsed = true; return f(...a); }; }
const t0 = performance.now();
instance = new WebAssembly.Instance(module, imports);
// (the libraries' allocator is the module's, and a package's JavaScript calls the exports: host/natives.mjs; --no-block, once the
// program has ended at an unhandled exception those calls do nothing, as the page's host would have ended the instance)
bindNatives(noBlock ? Object.fromEntries(Object.entries(instance.exports).map(([k, v]) => [k, typeof v === 'function' ? (...a) => (ended ? undefined : v(...a)) : v])) : instance.exports);
// (a module built by the IL front end with IL2WASM_COUNT_RC=1, Lower/RcStats.cs: its count sites' table written at
// exit, however the program ends: to IL2WASM_RCSTATS_OUT as JSON for tools/il-rcstats.mjs; with IL2WASM_RCSTATS_PRINT=1
// a summary on stderr; nothing otherwise, as the test harnesses read stderr)
if (instance.exports.il2wasm_rcstats) process.on('exit', () => {
  const x = instance.exports, n = x.il2wasm_rcstats_sites(), at = x.il2wasm_rcstats();
  const hist = Array.from(new BigInt64Array(memory.buffer, at, 18), Number), entered = { retain: hist[16], release: hist[17] };
  const t = new BigInt64Array(memory.buffer, at + 256, 3 * n), sites = [];
  for (let i = 0; i < n; i++) if (t[3 * i] !== 0n) sites.push([i, Number(t[3 * i]), Number(t[3 * i + 1]), Number(t[3 * i + 2])]);
  let live = null;
  if (x.il2wasm_rcstats_live) {
    const k = x.il2wasm_rcstats_live_slots(), l = new BigInt64Array(memory.buffer, x.il2wasm_rcstats_live(), k);
    live = [];
    for (let i = 0; i < k; i++) if (l[i] !== 0n) live.push([i, Number(l[i])]);
  }
  const out = process.env.IL2WASM_RCSTATS_OUT;
  if (out) writeFileSync(out, JSON.stringify({ version: 1, sites: n, buckets: { retain: hist.slice(0, 7), release: hist.slice(8, 15) }, entered, counts: sites, live }));
  else if (process.env.IL2WASM_RCSTATS_PRINT === "1") {
    let r = 0, rl = 0;
    for (let i = 0; i < 7; i++) { r += hist[i]; rl += hist[8 + i]; }
    process.stderr.write(`[rcstats] ${r} retains, ${rl} releases run at ${sites.length} of ${n} sites (IL2WASM_RCSTATS_OUT=file for tools/il-rcstats.mjs)${r !== entered.retain || rl !== entered.release ? `; but ${entered.retain} and ${entered.release} entered the functions` : ''}\n`);
  }
});
const restored = snapshot?.restore(instance, memory) ?? false;
if (!restored) instance.exports.init();
if (process.env.IL2WASM_HOST_TIMES) process.stderr.write(`[host] node up and the file read ${tRead.toFixed(0)} ms, the module made ${(tModule - tRead).toFixed(0)} ms, instantiate and ${restored ? 'the snapshot put back' : 'init'} ${(performance.now() - t0).toFixed(0)} ms (since start ${performance.now().toFixed(0)} ms)
`);
const fn = instance.exports[entry];
if (!fn) { console.error(`no export '${entry}'`); process.exit(2); }
let r, failed = true;
// IL2WASM_REPEAT=n (a measurement): the entry called n times in this instance, each call's time on stderr: what an
// embedder that keeps a module (a compiler) instantiated pays for a later call
for (let n = +(process.env.IL2WASM_REPEAT || 1), i = 1; i <= n; i++) {
  const t = performance.now();
  failed = true;
  try { r = fn(); failed = false; }
  catch (e) {
    // (the module reported an exception and then trapped: it ended itself, as .NET's process ends; nothing more runs)
    if (reported && e instanceof WebAssembly.RuntimeError) { flush(); process.exit(3); }
    throw e;
  }
  finally { flush(); }
  if (n > 1) process.stderr.write(`[host] call ${i} of ${entry}: ${(performance.now() - t).toFixed(0)} ms
`);
}
// (output after the entry returned, from a callback of the host such as a settled promise of a Web API binding, is
// written through: nothing flushes it later)
threaded = true;
// (an IL front-end main returns the exit code: an int Main's result or Environment.ExitCode, as .NET's process ends)
// (--no-block, an async Main: what main returned is no exit code, main_finished gives it)
if (entry === 'main' && !failed && !mainPending && typeof r === 'number' && r !== 0 && process.exitCode === undefined) process.exitCode = r;
const tReturned = performance.now();
if (snapshot && entry === 'main' && !noBlock) snapshot.save(instance, memory, { result: r, failed: failed || process.exitCode !== undefined, threads: threadsStarted, io: httpUsed });
// (the process lasts while a thread that is not a background one runs, as in .NET)
imports.il2wasm.__mainReturned?.();
// (--no-block: the program lives on until Node's loop is empty; the reports below are made then)
if (noBlock) process.once('beforeExit', () => {
  if (mainPending && !ended) process.stderr.write(`[host] the async Main's task had not ended when nothing was left to run\n`);
  ended = true;
  finish();
});
else await finish();
async function finish() {
if (process.env.IL2WASM_HOST_TIMES) { process.stderr.write(`[host] memory ${(memory.buffer.byteLength / 1048576).toFixed(0)} MB (its largest: a memory never shrinks)\n`); process.stderr.write(`[host] ${entry} returned at ${tReturned.toFixed(0)} ms${globalThis.__il2wasmStackStats ? `; ${globalThis.__il2wasmStackStats.calls} stacks asked for, ${globalThis.__il2wasmStackStats.ms.toFixed(0)} ms` : ''}
`); process.on('exit', () => process.stderr.write(`[host] exit at ${performance.now().toFixed(0)} ms
`)); }
if (instance.exports.il2wasm_rc_counts) { // (a module built with IL2WASM_COUNT_RC=1; IL2WASM_RC_NAMES: its sites file)
  const at = instance.exports.il2wasm_rc_counts(), v = new BigInt64Array(memory.buffer, at, 3);
  process.stderr.write(`[host] count operations run: ${v[0]} retains, ${v[1]} releases
`);
  // the dynamic measure (section 4.1): calls of retain and release run, against two for every reference value pushed
  if (instance.exports.il2wasm_rc_sites && process.env.IL2WASM_RC_NAMES) {
    const names = (await import('node:fs')).readFileSync(process.env.IL2WASM_RC_NAMES, 'utf8').split('\n');
    const c = new BigInt64Array(memory.buffer, instance.exports.il2wasm_rc_sites() + 8, names.length);
    let calls = 0n; names.forEach((n, i) => { if (n.startsWith('retain ') || n.startsWith('release ')) calls += c[i]; });
    const base = 2n * v[2];
    process.stderr.write(`[host] count calls run: ${calls} against ${base} for counting every reference value pushed (${v[2]} values): ${base > 0n ? (100 - Number(calls * 10000n / base) / 100).toFixed(1) : '0'}% removed (dynamic); ${v[0] + v[1]} of the calls changed a count (the others were of null or of an immortal object): ${base > 0n ? (100 - Number((v[0] + v[1]) * 10000n / base) / 100).toFixed(1) : '0'}% removed (dynamic, counts changed)
`);
  }
  if (process.env.IL2WASM_RC_NAMES && instance.exports.il2wasm_rc_sites) {
    const names = (await import('node:fs')).readFileSync(process.env.IL2WASM_RC_NAMES, 'utf8').split('\n');
    const c = new BigInt64Array(memory.buffer, instance.exports.il2wasm_rc_sites() + 8, names.length);
    const top = names.map((n, i) => [n, c[i]]).filter((x) => x[1] > 0n).sort((x, y) => (y[1] > x[1] ? 1 : -1)).slice(0, +(process.env.IL2WASM_COUNT_RC_TOP ?? 30));
    for (const [n, k] of top) process.stderr.write(`${String(k).padStart(10)}  ${n}
`);
  }
}
// (a module built with IL2WASM_MEMSTATS=1: where its heap's memory is, at its last growth and now)
if (instance.exports.il2wasm_memstats) { try { instance.exports.il2wasm_memstats(); } finally { flush(); } }
if (r !== undefined && process.env.IL2WASM_PRINT_RESULT) console.log(`=> ${r}`);
if (process.env.IL2WASM_PRINT_MEMORY) console.error(`memory: ${memory.buffer.byteLength / 65536} pages`);
// (IL2WASM_PRINT_LIVE=1, a module with the il2wasm_live export: the blocks its allocator still holds, a leak check)
// (IL2WASM_PRINT_LIVE_TYPES=1 too: the objects left per type id, "live-types: id:n,...", before the total)
if (process.env.IL2WASM_PRINT_LIVE_TYPES && instance.exports.il2wasm_live_types) {
  const n = instance.exports.il2wasm_live_types_n(), t = new Int32Array(memory.buffer, instance.exports.il2wasm_live_types(), n);
  const parts = [];
  for (let i = 0; i < n; i++) if (t[i] !== 0) parts.push(`${i}:${t[i]}`);
  console.error(`live-types: ${parts.join(',')}`);
}
if (process.env.IL2WASM_PRINT_LIVE && instance.exports.il2wasm_live) console.error(`live: ${instance.exports.il2wasm_live()}`);
}
