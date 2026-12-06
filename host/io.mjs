// The I/O worker of a Node process (http.mjs): every fetch and WebSocket of the process lives here, on an event loop no
// module thread blocks (io-core.mjs's serveIo). IL2WASM_NET_LOG=1: the browser runtime's warnings (a WebSocket's
// error event...) go to stderr; otherwise they are not shown, as a browser shows them only in its console.
import { workerData } from 'node:worker_threads';
import { serveIo } from './io-core.mjs';

// (a pending Atomics.waitAsync does not keep a worker alive: this does, while the process lives; the engine
// unrefs the worker, so it does not keep the process)
setInterval(() => {}, 1 << 30);

const log = (text) => process.stderr.write(text + '\n');
serveIo(workerData.memory, workerData.ctl, { warn: process.env.IL2WASM_NET_LOG ? log : undefined, error: log });
