// The engine imports of a module (module "il2wasm": host/engine.mjs has their Node form and their list) in a browser:
// console, time, the command line and environment, stack traces, and optionally files (vfs.mjs) and threads (a pool of
// workers on the shared memory, threads.mjs) and the network (HttpClient and ClientWebSocket over the page's fetch and
// WebSocket, host/io-core.mjs: from a module's worker through the page's I/O worker, run-module.mjs; for a module on
// the page's own thread, pageNet below).
import { debugInfo } from './debuginfo.mjs';
import { inlineNet, usesNet } from '../io-core.mjs';

/** The network for a module run on the page's own thread, which may not block (a build with one thread, driven by the
 * page's event loop: Boundary/EventLoop.cs): the http_* and ws_* imports run the fetches and sockets on the page, and
 * each completion is handed to the module from the page's loop through its export il2wasm_host_complete.
 * getExports: () => the instance's exports (the imports are made before the instance). Returns { imports (pass them as
 * webImports' options.net), take(), pending() } (io-core.mjs's inlineNet; options.deliver replaces the export call). */
export function pageNet(getMemory, getExports, options = {}) {
  const deliver = getExports ? (op, result, length) => getExports().il2wasm_host_complete(op, result, length) : undefined;
  return inlineNet(getMemory, { warn: (text) => console.warn(text), deliver, ...options });
}

// (the ABI check of host/engine.mjs, for the browser: the module's il2wasm.version section)
const abiVersions = [1];
function checkAbi(module) {
  const s = WebAssembly.Module.customSections(module, 'il2wasm.version');
  if (!s.length) return;
  const m = /^abi (\d+)$/m.exec(new TextDecoder().decode(s[0]));
  if (!m || !abiVersions.includes(+m[1])) throw new Error(`this host understands il2wasm ABI ${abiVersions.join(', ')}; the module says: ${new TextDecoder().decode(s[0]).trim().replace(/\n/g, ', ')}`);
}

/** The memory a module imports (env.memory: its least and greatest size in pages, and whether it is shared: the limits'
 * flag 2, which a module with threads sets; a module that runs no thread may import unshared memory), read from its bytes. */
export function memoryLimits(bytes) {
  const leb = (p) => { let r = 0, s = 0, x; do { x = bytes[p.i++]; r += (x & 0x7f) * 2 ** s; s += 7; } while (x & 0x80); return r; };
  const p = { i: 8 };
  while (p.i < bytes.length) {
    const id = bytes[p.i++], size = leb(p), end = p.i + size;
    if (id === 2) {
      for (let n = leb(p); n > 0; n--) {
        const name = () => { const l = leb(p); const s = new TextDecoder().decode(bytes.subarray(p.i, p.i + l)); p.i += l; return s; };
        const mod = name(), field = name(), kind = bytes[p.i++];
        if (kind === 0) leb(p);
        else if (kind === 1) { p.i++; const f = leb(p); leb(p); if (f & 1) leb(p); }
        else if (kind === 2) { const f = leb(p), min = leb(p), max = f & 1 ? leb(p) : 65536; if (mod === 'env' && field === 'memory') return { initial: min, maximum: max, shared: (f & 2) !== 0 }; }
        else if (kind === 3) p.i += 2;
        else if (kind === 4) { p.i++; leb(p); }
      }
      break;
    }
    p.i = end;
  }
  return { initial: 256, maximum: 16384, shared: true };
}

/** out: { write(text), error(type, message, stack), mainCanBlock }; options: { args: [string], env: { name: value },
 * epoch (performance.timeOrigin of the page, so every thread's clock is one clock), fs (vfs imports),
 * threads ({ processor_count, thread_spawn }), and for a module with one thread on the page's own thread (mainCanBlock false:
 * this page's event loop drives it, run-page.mjs, Boundary/EventLoop.cs): exports() (the instance's exports once it exists),
 * ended() (true once the program has ended: no more calls), onMainAsync(), onMainFinished(exitCode); net (the http_*, ws_* and completion imports: module-worker.mjs's, or pageNet's,
 * which webImports makes itself for a module on the page's own thread that imports the network) }. */
export function webImports(module, getMemory, out, options = {}) {
  checkAbi(module);
  let infoCache = null;
  const info = () => (infoCache ??= debugInfo(module));
  // (a copy: TextDecoder takes no view of shared memory)
  const utf8Decoder = new TextDecoder();
  const utf8 = (ptr, len) => utf8Decoder.decode(new Uint8Array(getMemory().buffer, ptr >>> 0, len).slice());
  const str = (ptr, len) => {
    const u16 = new Uint16Array(getMemory().buffer, ptr >>> 0, len);
    let s = '';
    for (let i = 0; i < len; i += 4096) s += String.fromCharCode.apply(null, u16.subarray(i, Math.min(len, i + 4096)));
    return s;
  };
  const visibleFrames = () => {
    const saved = Error.stackTraceLimit;
    Error.stackTraceLimit = Infinity;
    const stack = new Error().stack ?? '';
    Error.stackTraceLimit = saved;
    const result = [], walk = {};
    for (const line of stack.split('\n')) {
      const m = /wasm-function\[(\d+)\]:0x([0-9a-f]+)/.exec(line);
      if (!m) continue;
      result.push(...info().framesAt(+m[1], parseInt(m[2], 16), walk));
    }
    return result;
  };
  const epoch = options.epoch ?? performance.timeOrigin;
  // (the page's event loop, for a module with one thread on the page's thread: the export calls it makes run from the loop, one at
  // a time, never inside a call into the module; setTimeout 0 as .NET's browser runtime schedules its background job)
  let hostTimer = null;
  const callExport = (name) => { if (!options.ended?.()) options.exports()[name](); };
  const imports = {
    write: (ptr, len) => out.write(str(ptr, len)),
    write_utf8: (ptr, len) => out.write(utf8(ptr, len)),
    env_block: (buf, size) => {
      const bytes = new TextEncoder().encode(Object.entries(options.env ?? {}).map(([k, v]) => `${k}=${v}\0`).join(''));
      if (buf && size >= bytes.length) new Uint8Array(getMemory().buffer).set(bytes, buf >>> 0);
      return bytes.length;
    },
    args_block: (buf, size) => {
      const args = options.args ?? [''];
      const chars = [args.length];
      for (const a of args) { chars.push(a.length); for (let i = 0; i < a.length; i++) chars.push(a.charCodeAt(i)); }
      if (buf && size >= chars.length) new Uint16Array(getMemory().buffer, buf >>> 0, chars.length).set(chars);
      return chars.length;
    },
    report_exception: (tp, tl, mp, ml, sp, sl) => out.error(str(tp, tl), str(mp, ml), str(sp, sl)),
    main_can_block: () => (out.mainCanBlock ? 1 : 0),
    schedule_timer: (ms) => { clearTimeout(hostTimer); hostTimer = setTimeout(() => { hostTimer = null; callExport('il2wasm_timers'); }, ms); },
    schedule_work: () => { setTimeout(() => callExport('il2wasm_work'), 0); },
    main_async: () => options.onMainAsync?.(),
    main_finished: (code) => options.onMainFinished?.(code),
    now_ms: () => Date.now(),
    monotonic_ns: () => BigInt(Math.round((performance.timeOrigin - epoch + performance.now()) * 1e6)),
    // the CPU time (Environment.CpuUsage): a page has no CPU clock, so its time since the page started is user time
    cpu_time_ns: (kernel) => (kernel ? 0n : BigInt(Math.round(performance.now() * 1e6))),
    // sleeps the calling thread (a worker waits; a page's main thread has no wait, it spins for the time)
    sleep_ms: (ms) => { const end = performance.now() + ms; try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms); } catch { while (performance.now() < end) { } } },
    // Console.Clear (Natives/InternalCalls.cs: as Mono's browser runtime, the console's own clear)
    console_clear: () => console.clear(),
    // Mono's JavaScript interop (Natives/InternalCalls.cs): its JavaScript side is not implemented in this host
    js_bind_import: () => { throw new Error('il2wasm host: [JSImport] (Mono\'s JavaScript interop) is not implemented'); },
    js_invoke_import: () => { throw new Error('il2wasm host: [JSImport] (Mono\'s JavaScript interop) is not implemented'); },
    js_invoke_function: () => { throw new Error('il2wasm host: Mono\'s JavaScript interop is not implemented'); },
    js_cancel_promise: () => { throw new Error('il2wasm host: Mono\'s JavaScript interop is not implemented'); },
    js_resolve_or_reject_promise: () => { throw new Error('il2wasm host: Mono\'s JavaScript interop is not implemented'); },
    js_release_cs_owned_object: () => { throw new Error('il2wasm host: Mono\'s JavaScript interop is not implemented'); },
    random_seed: () => 12345,
    utc_offset_minutes: () => 0,
    capture_stack: (ptr, cap) => {
      const text = visibleFrames().map((f) => `   at ${f.name}` + (f.loc ? ` in ${f.loc.file}:line ${f.loc.line}` : '')).join('\n');
      const n = Math.min(text.length, cap);
      const u16 = new Uint16Array(getMemory().buffer, ptr >>> 0, n);
      for (let i = 0; i < n; i++) u16[i] = text.charCodeAt(i);
      return n;
    },
    stack_depth: () => visibleFrames().length,
    processor_count: () => 1,
    thread_spawn: () => { out.error('NotSupportedException', 'this host starts no threads for the module', ''); return -1; },
    ...(options.fs ?? {}),
    ...(options.threads ?? {}),
    // (the network: given, or, for a module with one thread on the page's own thread, the page's own: pageNet)
    ...(options.net ?? (!out.mainCanBlock && options.exports && usesNet(module)
      ? pageNet(getMemory, null, { deliver: (op, result, length) => { if (!options.ended?.()) options.exports().il2wasm_host_complete(op, result, length); } }).imports
      : {})),
  };
  // what the module imports and this host was not given (the network, when no net was passed): said when called
  for (const imp of WebAssembly.Module.imports(module))
    if (imp.module === 'il2wasm' && imp.kind === 'function' && !imports[imp.name])
      imports[imp.name] = () => { throw new Error(`il2wasm.${imp.name} is not available in this host (${/^(http|ws|host)_/.test(imp.name) ? 'the network was not given: run the module with run-module.mjs, or pass pageNet\'s imports as options.net' : 'not implemented'})`); };
  return imports;
}
