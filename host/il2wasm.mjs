// il2wasm's loader: runs a module in a page, a worker or Node (docs/design/SHIFT-7.md 2.2; the API is il2wasm.d.ts).
//
//   import { load, boot } from './il2wasm.mjs';
//   const app = await load('MyApp.wasm', { args: [], onOutput: (text, isError) => ... });
//   const code = await app.run();          // Main (sync or async): the exit code
//   app.exports.add(2, 3);                 // an [UnmanagedCallersOnly(EntryPoint = "add")] export, typed by MyApp.exports.json
//
//   node il2wasm.mjs MyApp.wasm [-- program arguments]     (as host/run.mjs: output, exit code)
//
// The mode follows the module's own memory flag. On unshared memory (il2wasm --no-threads) the module runs on the calling
// thread, and a page's event loop drives it after Main (host/README.md, "A page's main thread"); it needs no COOP/COEP. On shared memory
// it has threads: in Node the spawner starts them; in a page that needs cross-origin isolation and a worker pool.
// PROTOTYPE (design lead): the unshared path in a page and in Node, and Node with threads. Piece B (shift-7-loader) owns
// this file and completes it: the page's worker pool (run-module.mjs's), the network in Node, files in a page, boot().
import { memoryLimits } from './web/il2wasm-web.mjs';
import { nativeLibraries, linkNatives, bindNatives, loadHostImports } from './natives.mjs';

const isNode = typeof process !== 'undefined' && !!process.versions?.node;

/** The bytes or the compiled module of a source: compileStreaming for a URL or a Response (DevTools then knows the module's URL
 * and finds its source map), falling back to the bytes when the server's MIME type is not application/wasm. */
async function fetchModule(source, baseUrl) {
  if (source instanceof WebAssembly.Module) return { module: source, url: baseUrl };
  if (ArrayBuffer.isView(source) || source instanceof ArrayBuffer) return { module: await WebAssembly.compile(source), bytes: new Uint8Array(source.buffer ?? source), url: baseUrl };
  if (isNode && !(source instanceof Response) && !/^(https?|data|blob):/.test(String(source))) {
    const { readFile } = await import('node:fs/promises');
    const { pathToFileURL } = await import('node:url');
    const url = source instanceof URL ? source : pathToFileURL(String(source));
    const bytes = new Uint8Array(await readFile(url));
    return { module: await WebAssembly.compile(bytes), bytes, url };
  }
  const url = source instanceof Response ? new URL(source.url) : new URL(String(source), baseUrl ?? globalThis.location?.href);
  const response = source instanceof Response ? source : await fetch(url);
  if (!response.ok) throw new Error(`il2wasm: ${url}: ${response.status} ${response.statusText}`);
  const copy = response.clone();
  try {
    return { module: await WebAssembly.compileStreaming(response), url, response: copy };
  } catch (e) {
    if (!/mime|content-type/i.test(String(e?.message))) throw e;
    console.warn(`il2wasm: ${url} is not served as application/wasm, so the module is compiled from its bytes (and DevTools does not find its source map)`);
    const bytes = new Uint8Array(await copy.arrayBuffer());
    return { module: await WebAssembly.compile(bytes), bytes, url };
  }
}

/** The memory a module imports, read from the module's import (env.memory: initial, maximum, shared). */
function memoryOf(module) {
  const m = WebAssembly.Module.imports(module).find((i) => i.module === 'env' && i.name === 'memory');
  return m?.type ?? null; // (a type-reflection engine gives it; otherwise the bytes are read: see load)
}

const wrap = {
  bool: { in: (v) => (v ? 1 : 0), out: (v) => v !== 0 },
  i64: { in: (v) => BigInt(v), out: (v) => v },
  u64: { in: (v) => BigInt.asIntN(64, BigInt(v)), out: (v) => BigInt.asUintN(64, v) },
  u32: { in: (v) => v | 0, out: (v) => v >>> 0 },
};

/** The typed wrappers of the exports (<App>.exports.json, SHIFT-7.md 2.5): each export named there takes and gives JavaScript
 * values; without the file every function export is passed through as it is. A wrapper does nothing once the program has ended. */
function typedExports(raw, signatures, ended) {
  const result = {};
  const guard = (f) => (...a) => (ended() ? undefined : f(...a));
  for (const [name, v] of Object.entries(raw)) if (typeof v === 'function' && !name.startsWith('il2wasm_') && name !== 'init' && name !== 'main' && !name.startsWith('__')) result[name] = guard(v);
  for (const s of signatures?.exports ?? []) {
    const f = raw[s.name];
    if (typeof f !== 'function') continue;
    const ins = s.params.map((p) => wrap[p.type]?.in ?? ((x) => x));
    const out = wrap[s.returns]?.out ?? ((x) => x);
    result[s.name] = guard((...a) => {
      if (a.length !== ins.length) throw new TypeError(`${s.name} takes ${ins.length} argument(s) (${s.params.map((p) => p.name).join(', ')}), not ${a.length}`);
      return out(f(...a.map((x, i) => ins[i](x))));
    });
  }
  return result;
}

/**
 * Loads a module and instantiates it (its init runs; Main does not until run()). See il2wasm.d.ts for the options and the
 * result.
 */
export async function load(source, options = {}) {
  const { module, bytes: knownBytes, url, response } = await fetchModule(source, options.baseUrl);
  const bytes = knownBytes ?? (memoryOf(module) ? null : new Uint8Array(await (response ?? await fetch(url)).arrayBuffer()));
  const limits = memoryOf(module) ?? memoryLimits(bytes);
  const memory = new WebAssembly.Memory({ initial: limits.minimum ?? limits.initial, maximum: limits.maximum, shared: !!limits.shared });
  // a file the module names (a native library's WASM, a package's <module>.imports.mjs, web.glue.mjs, the exports file): the
  // options' map (publish's il2wasm.boot.json), else beside the module
  const fileUrl = (f) => new URL(options.files?.[f] ?? f, url).href;
  const readFile = async (f) => {
    const u = fileUrl(f);
    if (isNode && u.startsWith('file:')) return new Uint8Array(await (await import('node:fs/promises')).readFile(new URL(u)));
    const r = await fetch(u);
    if (!r.ok) throw new Error(`il2wasm: ${u}: ${r.status}`);
    return new Uint8Array(await r.arrayBuffer());
  };
  const name = String(url ?? 'module.wasm').split('/').at(-1);
  const write = options.onOutput ?? (isNode ? (t, err) => (err ? process.stderr : process.stdout).write(t) : (t, err) => (err ? console.error : console.log)(t.replace(/\n$/, '')));

  let instance = null, ended = false, asyncMain = false, settle = null, exitCode;
  const finished = new Promise((r) => { settle = (code) => { exitCode ??= code; r(exitCode); }; });
  const out = {
    write: (t) => write(t, false),
    error: (type, message, stack) => { write(`Unhandled exception. ${type}: ${message}${stack ? '\n' + stack : ''}\n`, true); ended = true; settle(3); },
  };
  const imports = { env: { memory } };
  if (isNode) {
    // Node: engine.mjs's imports (console, files, time; threads from the spawner on shared memory)
    const { il2wasmImports, threadImports } = await import('./engine.mjs');
    globalThis.__il2wasmArgs = [name, ...(options.args ?? [])];
    out.mainCanBlock = true;
    imports.il2wasm = { ...il2wasmImports(module, () => memory, out), ...(limits.shared ? threadImports(module, memory, out, () => {}) : {}) };
  } else {
    // (shared memory needs a cross-origin isolated page; a module with one thread whose memory is still shared, until shift 3's
    // IL2WASM_UNSHARED_MEMORY is the default, runs on the page as an unshared one does)
    if (limits.shared && !globalThis.crossOriginIsolated) throw new Error('il2wasm: this module\'s memory is shared (a build with threads), so the page must be cross-origin isolated: serve it with Cross-Origin-Opener-Policy: same-origin and Cross-Origin-Embedder-Policy: require-corp, or build it without threads (Il2WasmThreads=false)');
    if (WebAssembly.Module.exports(module).some((x) => x.name === '__thread_entry'))
      throw new Error('il2wasm: PROTOTYPE: a module with threads in a page is not in the prototype yet (piece B: the worker pool of host/web/run-module.mjs)');
    const { webImports } = await import('./web/il2wasm-web.mjs');
    out.mainCanBlock = false;
    imports.il2wasm = webImports(module, () => memory, out, {
      args: [name, ...(options.args ?? [])], env: options.env ?? {},
      exports: () => instance.exports, ended: () => ended,
      onMainAsync: () => { asyncMain = true; }, onMainFinished: (code) => settle(code),
    });
  }
  const natives = {};
  for (const l of nativeLibraries(module)) natives[l.file] = await readFile(l.file);
  Object.assign(imports, linkNatives(module, memory, (f) => natives[f]));
  Object.assign(imports, await loadHostImports(module, memory, fileUrl));
  for (const [m, given] of Object.entries(options.imports ?? {}))
    imports[m] = { ...imports[m], ...(typeof given === 'function' ? given({ memory, exports: () => instance.exports }) : given) };
  instance = await WebAssembly.instantiate(module, imports);
  bindNatives(instance.exports);
  let signatures = null;
  try { signatures = JSON.parse(new TextDecoder().decode(await readFile(name.replace(/\.wasm$/, '') + '.exports.json'))); } catch { /* (no exports beyond main: untyped) */ }
  instance.exports.init();
  let ran = false;
  return {
    raw: instance.exports, memory,
    exports: typedExports(instance.exports, signatures, () => ended),
    get ended() { return ended; },
    end() { ended = true; },
    /** Runs Main once; resolves with the exit code: a synchronous Main's at once, an async Main's when its task ends. */
    run(args) {
      if (ran) throw new Error('il2wasm: Main runs once per instance');
      if (args) throw new Error('il2wasm: give the arguments to load() (options.args): the module reads them at init');
      ran = true;
      if (!instance.exports.main) return Promise.resolve(0);
      try {
        const r = instance.exports.main();
        if (!asyncMain && !ended) settle(typeof r === 'number' ? r : 0);
      } catch (e) {
        if (!ended) { ended = true; write(`il2wasm: ${e?.stack ?? e}\n`, true); settle(3); }
      }
      return finished;
    },
  };
}

// node il2wasm.mjs <module.wasm> [-- args]: the loader as a command line (SHIFT-7.md 2.4, the node target's dotnet run)
if (isNode && process.argv[1] && import.meta.url === (await import('node:url')).pathToFileURL(process.argv[1]).href) {
  const a = process.argv.slice(2), dash = a.indexOf('--');
  const file = a[0];
  if (!file) { console.error('usage: node il2wasm.mjs <module.wasm> [-- program arguments]'); process.exit(2); }
  const app = await load(file, { args: dash >= 0 ? a.slice(dash + 1) : [] });
  const code = await app.run();
  if (code) process.exitCode = code;
}
