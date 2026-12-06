// The network of a module in Node (SPEC section 8: every module gets HTTP and WebSockets as .NET's browser target
// does): the il2wasm.http_* and il2wasm.ws_* imports, served by io-core.mjs (the browser runtime's http.ts and
// web-socket.ts, ported) in one I/O worker (io.mjs) over Node's global fetch and WebSocket. Every thread's import is a
// synchronous call into the worker; a settled operation is a completion in a shared ring, which the module's pump
// thread (Il2Wasm.Runtime.HostOps) takes through host_next_completion. io-core.mjs says how.
import { Worker } from 'node:worker_threads';
import { IO, IO_BYTES, usesNet, netImports, ioCaller, completionImports } from './io-core.mjs';

export { IO };

/** The process's I/O state (shared with every thread: worker.mjs). */
export function ioShared() {
  return globalThis.__il2wasmIo ??= { ctl: new SharedArrayBuffer(IO_BYTES) };
}

/** Starts the I/O worker for a module that imports the network (once, on the engine thread). */
export function startIo(module, memory) {
  if (!usesNet(module)) return;
  const shared = ioShared();
  if (shared.started) return;
  shared.started = true;
  const w = new Worker(new URL('./io.mjs', import.meta.url), { workerData: { memory, ctl: shared.ctl } });
  w.on('error', (e) => { process.stderr.write(String(e && e.stack || e) + '\n'); process.exit(4); });
  w.unref(); // (pending operations do not keep the process alive once the program is done)
}

export function httpImports(getMemory) {
  const call = (fn, ...args) => ioCaller(ioShared().ctl)(fn, ...args);
  return {
    ...netImports(call),
    host_next_completion: (r, l) => completionImports(ioShared().ctl, getMemory, call).host_next_completion(r, l),
    host_completion_message: (op, buf, len) => { call(IO.message, op, buf, len); },
  };
}

/** A module driven by the host's event loop (host/run.mjs --no-block; Boundary/HostOps.cs): no pump thread waits for the
 * completions. Each import that starts an operation counts it (one completion each: OPS says which, and when the
 * import's answer means none, as a WebSocket call resolved at once or a fetch that threw); while any is pending this loop
 * looks at the ring every millisecond (which keeps the process alive, until mainDone() says an async Main has ended: then, as in
 * .NET, an operation still pending does not, e.g. a WebSocket receive that was cancelled, whose promise the browser runtime
 * leaves pending) and hands each completion to complete(op, result, messageLength), the export il2wasm_host_complete, from the
 * host's own loop. */
export function hostDrivenCompletions(imports, complete, ended, mainDone = () => false) {
  if (!imports.http_fetch && !imports.ws_create) return;
  let pending = 0, polling = null;
  const poll = () => {
    polling = null;
    const c = new Int32Array(ioShared().ctl);
    while (!ended() && c[2] !== Atomics.load(c, 1)) {
      const r = c[2], e = IO.RING + 3 * (r % IO.RING_SIZE);
      const op = c[e], result = c[e + 1], length = c[e + 2];
      Atomics.store(c, 2, r + 1);
      pending--;
      complete(op, result, length);
    }
    if (pending > 0 && !ended()) later();
  };
  const later = () => { polling = setTimeout(poll, 1); if (mainDone()) polling.unref(); };
  for (const [name, starts] of Object.entries(OPS)) {
    const f = imports[name];
    if (!f) continue;
    imports[name] = (...a) => { const r = f(...a); if (starts(r)) { pending++; if (!polling) later(); } return r; };
  }
}

// the imports that start an operation, and whether an answer means its completion will come (io-core.mjs)
const always = () => true, ifPending = (r) => r === 0;
const OPS = {
  http_fetch: ifPending, http_body_length: always, http_stream_read: always, http_stream_write: always, http_stream_close: always,
  ws_open: always, ws_send: ifPending, ws_receive: ifPending, ws_close: ifPending,
};
