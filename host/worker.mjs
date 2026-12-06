// A worker thread: a new instance of the module on the shared memory, started at __thread_entry (section 4.5). Made by
// the thread starter (host/spawner.mjs), with its thread's start or ready for the next one.
import { workerData, parentPort } from 'node:worker_threads';
import { writeSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { linkNatives, bindNatives, loadHostImports } from './natives.mjs';
import { pathToFileURL } from 'node:url';
import { il2wasmImports, threadImports, writeAll } from './engine.mjs';

const { module, memory } = workerData;
globalThis.__il2wasmFs = workerData.fs; // (the process's file system state: fs.mjs)
globalThis.__il2wasmIo = workerData.io; // (and its I/O worker's: http.mjs)
globalThis.__il2wasmArgs = workerData.argv; // (and its command line)
globalThis.__il2wasmRing = workerData.ring; // (and the thread starter's requests: engine.mjs)
const out = {
  write: (s) => writeAll(1, s),
  error: (type, message, stack) => parentPort.postMessage({ unhandled: `Unhandled exception. ${type}: ${message}${stack ? '\n' + stack : ''}\n` }),
};
const imports = { env: { memory }, il2wasm: { ...il2wasmImports(module, () => memory, out), ...threadImports(module, memory, out) } };
Object.assign(imports, linkNatives(module, memory, (f) => readFileSync(join(dirname(workerData.argv[0]), f)), { worker: true })); // (host/natives.mjs)
Object.assign(imports, await loadHostImports(module, memory, (f) => pathToFileURL(join(dirname(workerData.argv[0]), f)).href));
for (const imp of WebAssembly.Module.imports(module)) {
  if (imp.kind !== 'function') continue;
  imports[imp.module] ??= {};
  imports[imp.module][imp.name] ??= () => 0;
}
const trace = process.env.IL2WASM_TRACE_THREADS ? (m) => writeSync(2, `[worker ${m}]\n`) : () => {};
const instance = new WebAssembly.Instance(module, imports);
bindNatives(instance.exports);
function run({ args, background }) {
  trace(`run thread ${args[2]}`);
  // (the memory may have grown since it was sent to this worker: growing it by nothing makes this thread's instance see
  // its current size, which bulk memory operations check against)
  memory.grow(0);
  try { instance.exports.__thread_entry(...args); trace(`thread ${args[2]} ended`); }
  catch (e) {
    // the engine thread may be busy in a wait and never see a message: report here and end the process
    writeSync(2, `worker failed: ${e && e.stack || e}\n`);
    process.kill(process.pid);
  }
  // (one fewer thread that keeps the process alive: engine.mjs, __mainReturned)
  if (!background) { const c = new Int32Array(workerData.ring); Atomics.sub(c, 1, 1); Atomics.notify(c, 1); }
}
// A worker made ahead of its thread (the starter keeps one ready) waits here for the thread's start.
if (workerData.start) run(workerData.start); else parentPort.once('message', run);
