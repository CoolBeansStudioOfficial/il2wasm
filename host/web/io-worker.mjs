// The I/O worker of a module run in a browser (run-module.mjs starts it, before the module runs): every fetch and
// WebSocket of the module lives here, on an event loop no thread of the module blocks, as in Node (host/io.mjs). The
// threads' http_* and ws_* imports are synchronous calls into it over shared memory (host/io-core.mjs). The browser
// runtime's warnings go to the console, as dotnet.js's do.
import { serveIo } from '../io-core.mjs';

self.onmessage = (ev) => {
  const { memory, ctl } = ev.data;
  serveIo(memory, ctl, { warn: (text) => console.warn(text), error: (text) => console.error(text) });
};
