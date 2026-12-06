// Saving and restoring an il2wasm instance completely, and re-running from a restored state (SPEC 11.2, docs/SNAPSHOT.md).
// A module's whole state is its linear memory and its mutable globals (SPEC 4.6). The host keeps both:
//
//   const inst = makeInstance(bytes, out);    // instantiated, init not yet run (inst.exports.init())
//   const s = captureState(inst);             // the memory in use and every mutable global
//   ... run more ...
//   restoreState(inst, s);                    // the same instance, or another made with makeInstance and not initialized
//
// A module built with state exports (IL2WASM_STATE_EXPORTS=1, or a plugin's ExportState()) says where its memory in use
// ends (il2wasm_state_end), so a snapshot costs in proportion to that, not to the memory's size; without them the whole
// memory is kept. With worker threads, `park` brings every worker to a safe point first (the module's
// il2wasm_park_request, il2wasm_parked, il2wasm_workers); `unpark` lets them go.
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const PAGE = 65536;
const here = dirname(fileURLToPath(import.meta.url));
let engine = null;

/** The memory a module asks for (its import of env.memory): [initial pages, maximum pages, shared]. */
function memoryLimits(bytes) {
  let pages = 256, maxPages = 65536, shared = true;
  const leb = (p) => { let r = 0, s = 0, b; do { b = bytes[p.i++]; r += (b & 0x7f) * 2 ** s; s += 7; } while (b & 0x80); return r; };
  const p = { i: 8 };
  while (p.i < bytes.length) {
    const id = bytes[p.i++], size = leb(p), end = p.i + size;
    if (id === 2) {
      for (let k = leb(p); k > 0; k--) {
        const name = () => { const l = leb(p); const s = Buffer.from(bytes.subarray(p.i, p.i + l)).toString('utf8'); p.i += l; return s; };
        const mod = name(), field = name(), kind = bytes[p.i++];
        if (kind === 0) leb(p);
        else if (kind === 1) { p.i++; const f = leb(p); leb(p); if (f & 1) leb(p); }
        else if (kind === 2) { const f = leb(p), min = leb(p), max = f & 1 ? leb(p) : 65536; if (mod === 'env' && field === 'memory') { pages = Math.max(pages, min); maxPages = max; shared = (f & 2) !== 0; } }
        else if (kind === 3) p.i += 2;
        else if (kind === 4) { p.i++; leb(p); }
      }
      break;
    }
    p.i = end;
  }
  return [pages, maxPages, shared];
}

/** A module instantiated against a memory of its own and the engine's imports, not initialized.
 * `out`: { write(text), error(type, message, stack) } receives what the module prints and its unhandled exceptions. */
export async function makeInstance(bytes, out) {
  engine ??= await import('file://' + join(here, 'engine.mjs').replace(/\\/g, '/'));
  const module = new WebAssembly.Module(bytes);
  const [pages, maxPages, shared] = memoryLimits(bytes);
  const memory = new WebAssembly.Memory({ initial: pages, maximum: maxPages, shared });
  const host = { mainCanBlock: true, ...out };
  const imports = { env: { memory }, il2wasm: { ...engine.il2wasmImports(module, () => memory, host), ...engine.threadImports(module, memory, host, () => {}) } };
  for (const imp of WebAssembly.Module.imports(module)) {
    if (imp.kind !== 'function') continue;
    imports[imp.module] ??= {};
    imports[imp.module][imp.name] ??= () => 0;
  }
  const instance = new WebAssembly.Instance(module, imports);
  return { instance, memory, exports: instance.exports };
}

/** Where the memory in use ends: the module's own answer, else all of it. */
export function stateEnd(inst) {
  const end = inst.exports.il2wasm_state_end;
  return end ? Math.min(end() >>> 0, inst.memory.buffer.byteLength) : inst.memory.buffer.byteLength;
}

/** Every mutable global the module exports (those a restore must put back). */
function mutableGlobals(inst) {
  const r = {};
  for (const [name, g] of Object.entries(inst.exports)) {
    if (!(g instanceof WebAssembly.Global)) continue;
    const v = g.value;
    try { g.value = v; } catch { continue; } // (not mutable: the instantiation gives it)
    r[name] = v;
  }
  return r;
}

/** The instance's whole state: the memory below the end of what is in use (a copy), the memory's size, the mutable
 * globals. Take it with no worker running (park them first), at a point no export is executing. */
export function captureState(inst) {
  const end = stateEnd(inst);
  return { end, pages: inst.memory.buffer.byteLength / PAGE, bytes: new Uint8Array(inst.memory.buffer, 0, end).slice(), globals: mutableGlobals(inst) };
}

/** Puts a captured state back: the memory the state covers copied in, everything the instance used beyond it zeroed (a
 * fresh page is zero to the allocator), the globals set. The instance may be the one captured from, run on since, or
 * another of the same module that has not run init. */
export function restoreState(inst, state) {
  const have = inst.memory.buffer.byteLength / PAGE;
  if (state.pages > have) inst.memory.grow(state.pages - have);
  const u8 = new Uint8Array(inst.memory.buffer);
  const now = Math.max(stateEnd(inst), state.end);
  u8.set(state.bytes, 0);
  if (now > state.end) u8.fill(0, state.end, now);
  for (const [name, v] of Object.entries(state.globals)) inst.exports[name].value = v;
  inst.exports.il2wasm_park_reset?.();
}

/** Two states equal: the same memory in use, the same globals (what a restore must make true). */
export function sameState(a, b) {
  if (a.end !== b.end) return `the memory in use ends at ${a.end} and ${b.end}`;
  for (let i = 0; i < a.end; i++) if (a.bytes[i] !== b.bytes[i]) return `memory differs at ${i}`;
  for (const k of new Set([...Object.keys(a.globals), ...Object.keys(b.globals)])) if (a.globals[k] !== b.globals[k]) return `global ${k}: ${a.globals[k]} and ${b.globals[k]}`;
  return null;
}

/** Asks every worker to park at its next safe point and waits until all alive are parked (true), or the time is up
 * (false: a worker is in code with no safe point; try again, or release). A module with no threads has none to wait for. */
export function park(inst, timeoutMs = 1000) {
  const x = inst.exports;
  if (!x.il2wasm_park_request) return true;
  x.il2wasm_park_request();
  const until = performance.now() + timeoutMs;
  const sleep = new Int32Array(new SharedArrayBuffer(4));
  while (x.il2wasm_parked() < x.il2wasm_workers()) {
    if (performance.now() > until) return false;
    Atomics.wait(sleep, 0, 0, 1);
  }
  return true;
}

/** Lets the parked workers go. */
export function unpark(inst) { inst.exports.il2wasm_park_release?.(); }
