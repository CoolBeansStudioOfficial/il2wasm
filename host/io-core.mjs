// A module's network (SPEC section 8: every module gets HTTP and WebSockets as .NET's browser target does): the
// il2wasm.http_* imports of System.Net.Http's browser handler (src/Il2Wasm/Upstream/System.Net.Http/Boundary/
// BrowserHttpInterop.cs) and the il2wasm.ws_* imports of System.Net.WebSockets.Client's browser WebSocket
// (src/Il2Wasm/Upstream/System.Net.WebSockets.Client/Boundary/BrowserWebSocketInterop.cs), over the global fetch and
// WebSocket. Plain JavaScript, for every host: Node (http.mjs, io.mjs) and the browser (web/io-worker.mjs, web/net.mjs).
//
// The handlers are ports of the browser runtime's own JavaScript (dotnet/runtime v11.0.0, src/mono/browser/runtime/
// http.ts and web-socket.ts), so that what a program sees (states, errors and their messages, the order things settle
// in) is what it sees under .NET in a browser. A promise of those is a host operation here: an id the module gave
// (Il2Wasm.Runtime.HostOps), completed through `complete(op, result, message)`; a rejection's message is the error's
// toString(), as the browser runtime marshals a JSException. A JSImport that throws at once answers -(length + 1)
// with the message in the error buffer it was given.
//
// Where the handlers run:
// - a module with threads: in an I/O worker whose event loop no module thread blocks (a fetch settles on the event loop
//   of the JavaScript thread that started it, and a module's threads seldom return to theirs). Each thread's import is
//   a synchronous call into it over shared memory (`ioCaller`: a request slot, Atomics.wait for the answer; the worker
//   reads and writes the module's memory itself, `serveIo`). A completion goes into a shared ring; the module's pump
//   thread (HostOps) takes them through host_next_completion.
// - a module on a page's main thread, which may not block (`inlineNet`): the handlers run on the page itself, and each
//   completion is handed to the module from the page's loop through the export il2wasm_host_complete (the host-driven
//   event loop of a build with one thread: Boundary/EventLoop.cs).
//
// The control block (Int32 words): [0] request count (the worker waits on it), [1] completions written,
// [2] completions read, [16..) the completion ring (op, result, message length), [SLOTS..) the request slots
// (state, function, arguments..., result).

export const IO = {
  RING: 16, RING_SIZE: 1024, SLOTS: 16 + 3 * 1024, SLOT_WORDS: 16, SLOT_COUNT: 64,
  // functions
  create_controller: 1, abort: 2, dispose: 3, fetch: 4, status: 5, type: 6, headers: 7, body_length: 8, body: 9, message: 10, stream_read: 11,
  stream_write: 12, stream_close: 13, supports_streaming_request: 14, supports_streaming_response: 15,
  ws_create: 32, ws_state: 33, ws_open: 34, ws_send: 35, ws_receive: 36, ws_close: 37, ws_abort: 38, ws_protocol: 39, ws_close_status: 40,
  ws_close_description: 41, ws_release: 42,
};

/** The control block's size in bytes. */
export const IO_BYTES = 4 * (IO.SLOTS + IO.SLOT_WORDS * IO.SLOT_COUNT);

/** Whether a module imports the network (and so needs an I/O worker). */
export const usesNet = (module) => WebAssembly.Module.imports(module).some((i) => i.module === 'il2wasm' && (i.name === 'http_fetch' || i.name === 'ws_create'));

// the import's name, its function, and whether its answer is the module's (else it returns nothing)
const NET = [
  ['http_create_controller', IO.create_controller, true], ['http_abort', IO.abort, false], ['http_dispose', IO.dispose, false],
  ['http_fetch', IO.fetch, true], ['http_status', IO.status, true], ['http_type', IO.type, true], ['http_headers', IO.headers, true],
  ['http_body_length', IO.body_length, false], ['http_body', IO.body, true], ['http_stream_read', IO.stream_read, false],
  ['http_stream_write', IO.stream_write, false], ['http_stream_close', IO.stream_close, false],
  ['http_supports_streaming_request', IO.supports_streaming_request, true], ['http_supports_streaming_response', IO.supports_streaming_response, true],
  ['ws_create', IO.ws_create, true], ['ws_state', IO.ws_state, true], ['ws_open', IO.ws_open, true], ['ws_send', IO.ws_send, true],
  ['ws_receive', IO.ws_receive, true], ['ws_close', IO.ws_close, true], ['ws_abort', IO.ws_abort, false], ['ws_protocol', IO.ws_protocol, true],
  ['ws_close_status', IO.ws_close_status, true], ['ws_close_description', IO.ws_close_description, true], ['ws_release', IO.ws_release, false],
];

/** The http_* and ws_* imports over a call(function, ...arguments) (into the I/O worker, or the handlers themselves). */
export function netImports(call) {
  const imports = {};
  for (const [name, fn, answers] of NET) imports[name] = answers ? (...a) => call(fn, ...a) : (...a) => { call(fn, ...a); };
  return imports;
}

/** A synchronous call into the I/O worker over the control block (any thread of the module but a page's main one). */
export function ioCaller(ctlBuffer) {
  const c = new Int32Array(ctlBuffer);
  return (fn, ...args) => {
    for (;;) {
      for (let s = 0; s < IO.SLOT_COUNT; s++) {
        const at = IO.SLOTS + s * IO.SLOT_WORDS;
        if (Atomics.compareExchange(c, at, 0, 1) !== 0) continue;
        c[at + 1] = fn;
        args.forEach((a, i) => { c[at + 2 + i] = a; });
        Atomics.store(c, at, 2);
        Atomics.add(c, 0, 1); Atomics.notify(c, 0);
        while (Atomics.load(c, at) !== 3) Atomics.wait(c, at, 2, 50);
        const r = c[at + 15];
        Atomics.store(c, at, 0);
        return r;
      }
      Atomics.wait(c, 0, Atomics.load(c, 0), 1); // every slot busy: try again shortly
    }
  };
}

/** The pump's imports for a module with threads (completions from the I/O worker's ring). */
export function completionImports(ctlBuffer, getMemory, call) {
  const c = new Int32Array(ctlBuffer);
  return {
    /** The pump's wait for the next completion: its operation, with the result and message length written at the
     * pointers (a message of length 0 or more is then read with host_completion_message). */
    host_next_completion: (resultPtr, lenPtr) => {
      for (;;) {
        const w = Atomics.load(c, 1), r = c[2];
        if (r !== w) {
          const e = IO.RING + 3 * (r % IO.RING_SIZE);
          const dv = new DataView(getMemory().buffer);
          dv.setInt32(resultPtr >>> 0, c[e + 1], true);
          dv.setInt32(lenPtr >>> 0, c[e + 2], true);
          const op = c[e];
          Atomics.store(c, 2, r + 1);
          return op;
        }
        Atomics.wait(c, 1, w);
      }
    },
    host_completion_message: (op, buf, len) => { call(IO.message, op, buf, len); },
  };
}

/** The I/O worker's loop: answers the threads' requests (slots in state 2, answered in place: state 3) and reports
 * settled operations in the ring; between scans its event loop runs (the fetches' and sockets' callbacks).
 * options: { warn(text) (the browser runtime's mono_log_warn) }. */
export async function serveIo(memory, ctlBuffer, options = {}) {
  const c = new Int32Array(ctlBuffer);
  const messages = new Map();
  const complete = (op, result, message) => {
    if (message !== undefined) messages.set(op, message);
    // (a full ring: the pump is behind; wait for it on this worker's loop)
    while (c[1] - Atomics.load(c, 2) >= IO.RING_SIZE) await_(1);
    const w = c[1];
    const e = IO.RING + 3 * (w % IO.RING_SIZE);
    c[e] = op; c[e + 1] = result; c[e + 2] = message === undefined ? -1 : message.length;
    Atomics.store(c, 1, w + 1);
    Atomics.notify(c, 1);
  };
  const await_ = (ms) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
  const handlers = netHandlers(() => memory, complete, options);
  handlers[IO.message] = (op, buf, len) => {
    const s = messages.get(op) ?? ''; messages.delete(op);
    writeChars(() => memory, s, buf, len);
    return 0;
  };
  const tick = globalThis.setImmediate ? () => new Promise((r) => setImmediate(r)) : () => new Promise((r) => setTimeout(r, 0));
  for (;;) {
    const now = Atomics.load(c, 0);
    for (let s = 0; s < IO.SLOT_COUNT; s++) {
      const at = IO.SLOTS + s * IO.SLOT_WORDS;
      if (Atomics.load(c, at) !== 2) continue;
      const args = Array.from(c.subarray(at + 2, at + 14));
      let r = 0;
      try { r = handlers[c[at + 1]](...args) | 0; } catch (e) { (options.error ?? console.error)(`il2wasm I/O: ${e && e.stack || e}`); }
      c[at + 15] = r;
      Atomics.store(c, at, 3);
      Atomics.notify(c, at);
    }
    if (Atomics.load(c, 0) !== now) { await tick(); continue; }
    // (no Atomics.waitAsync, as in some browsers: look again shortly)
    if (typeof Atomics.waitAsync === 'function') { const w = Atomics.waitAsync(c, 0, now); if (w.async) await w.value; }
    else await new Promise((r) => setTimeout(r, 1));
  }
}

/** The network on a page's main thread, which may not block: the handlers run inline, and each completion is handed
 * to the module from the page's own loop (never inside a call into the module), as the host-driven event loop takes
 * it (Boundary/HostOps.cs, EventLoop.cs): options.deliver(op, result, messageLength), normally a call of the export
 * il2wasm_host_complete; a failure's message is then read through host_completion_message. Without deliver the
 * completions wait in a queue (take()). options: { warn, deliver }. Returns { imports, take() (the next completion
 * { op, result, message }, or undefined), pending() (how many are queued) }. */
export function inlineNet(getMemory, options = {}) {
  const queue = [], messages = new Map();
  let scheduled = false;
  const drain = () => {
    scheduled = false;
    while (queue.length) {
      const c = queue.shift();
      if (c.message !== undefined) messages.set(c.op, c.message);
      options.deliver(c.op, c.result, c.message === undefined ? -1 : c.message.length);
    }
  };
  const handlers = netHandlers(getMemory, (op, result, message) => {
    queue.push({ op, result, message });
    if (options.deliver && !scheduled) { scheduled = true; setTimeout(drain, 0); }
  }, options);
  const imports = netImports((fn, ...args) => handlers[fn](...args) | 0);
  // (no pump thread waits here: the completions come through the loop)
  imports.host_next_completion = () => { throw new Error('il2wasm: host_next_completion on a thread that may not block (the completions come through the event loop)'); };
  imports.host_completion_message = (op, buf, len) => { const s = messages.get(op) ?? ''; messages.delete(op); writeChars(getMemory, s, buf, len); };
  return { imports, take: () => queue.shift(), pending: () => queue.length };
}

// ---- memory

const buffer = (getMemory, end) => {
  const m = getMemory();
  let b = m.buffer;
  if (end > b.byteLength) { m.grow(0); b = m.buffer; } // (this thread's view of a memory another one grew)
  return b;
};
const bytesAt = (getMemory, p, n) => new Uint8Array(buffer(getMemory, (p >>> 0) + n), p >>> 0, n);
const readChars = (getMemory, p, len) => {
  if (len <= 0) return '';
  const dv = new DataView(buffer(getMemory, (p >>> 0) + 2 * len));
  let s = '';
  for (let i = 0; i < len; i++) s += String.fromCharCode(dv.getUint16((p >>> 0) + 2 * i, true));
  return s;
};
// the string's characters into the buffer when they fit: its length
const writeChars = (getMemory, s, buf, size) => {
  if (buf && size > 0) {
    const n = Math.min(s.length, size);
    const dv = new DataView(buffer(getMemory, (buf >>> 0) + 2 * n));
    for (let i = 0; i < n; i++) dv.setUint16((buf >>> 0) + 2 * i, s.charCodeAt(i), true);
  }
  return s.length;
};
const setI32 = (getMemory, p, v) => new DataView(buffer(getMemory, (p >>> 0) + 4)).setInt32(p >>> 0, v, true);
// a string block: the count, then each string's length and characters
const readBlock = (getMemory, p, len) => {
  if (len <= 0) return [];
  const dv = new DataView(buffer(getMemory, (p >>> 0) + 2 * len));
  const at = (i) => dv.getUint16((p >>> 0) + 2 * i, true);
  const n = at(0); const r = []; let k = 1;
  for (let i = 0; i < n; i++) { const l = at(k++); let s = ''; for (let j = 0; j < l; j++) s += String.fromCharCode(at(k + j)); r.push(s); k += l; }
  return r;
};
const blockString = (strings) => {
  let s = String.fromCharCode(strings.length);
  for (const x of strings) s += String.fromCharCode(x.length) + x;
  return s;
};
// a JSImport that threw: -(length + 1), its message in the error buffer
const thrown = (getMemory, e, err, errSize) => { const s = String(e); writeChars(getMemory, s, err, errSize); return -(Math.min(s.length, errSize) + 1); };

// ---- the handlers: http.ts and web-socket.ts

/** The functions of IO, by number, over the module's memory; complete(op, result, message) settles an operation. */
export function netHandlers(getMemory, complete, options = {}) {
  const warn = options.warn ?? (() => {});
  const ok = (op, value = 0) => complete(op, value | 0);
  const fail = (op, e) => complete(op, 0, String(e ?? new Error()));
  // a promise settled as the operation (wrap_as_cancelable_promise)
  const settle = (op, promise) => promise.then((v) => ok(op, typeof v === 'number' ? v : 0), (e) => fail(op, e));

  const controllers = new Map();
  let nextHandle = 1;
  const mute = (promise) => { promise?.catch?.(() => {}); };

  // web-socket.ts's state per socket
  const sockets = new Map();
  const WS_OPEN = 1, WS_CLOSING = 2, WS_CLOSED = 3;
  const sendBlockingThreshold = 65536;
  const RESOLVED = 1, PENDING = 0;

  const handlers = {
    // ---- http.ts
    [IO.supports_streaming_request]: () => {
      if (typeof Request !== 'undefined' && 'body' in Request.prototype && typeof ReadableStream === 'function' && typeof TransformStream === 'function') {
        let duplexAccessed = false;
        const hasContentType = new Request(globalThis.location?.href ?? 'http://localhost/', {
          body: new ReadableStream(), method: 'POST',
          get duplex() { duplexAccessed = true; return 'half'; },
        }).headers.has('Content-Type');
        return duplexAccessed && !hasContentType ? 1 : 0;
      }
      return 0;
    },
    [IO.supports_streaming_response]: () => (typeof Response !== 'undefined' && 'body' in Response.prototype && typeof ReadableStream === 'function' ? 1 : 0),
    [IO.create_controller]: () => { const h = nextHandle++; controllers.set(h, { abortController: new AbortController() }); return h; },
    [IO.abort]: (h) => {
      const ctr = controllers.get(h);
      if (!ctr) return 0;
      try {
        if (!ctr.isAborted) {
          if (ctr.streamWriter) { mute(ctr.streamWriter.abort()); ctr.isAborted = true; }
          if (ctr.streamReader) { mute(ctr.streamReader.cancel()); ctr.isAborted = true; }
        }
        if (!ctr.isAborted && !ctr.abortController.signal.aborted) ctr.abortController.abort('AbortError');
      } catch { /* ignore */ }
      return 0;
    },
    [IO.dispose]: (h) => { controllers.delete(h); return 0; },
    // (bodyLen: -1 no body, -2 a streamed body written with stream_write and stream_close)
    [IO.fetch]: (h, op, uri, ulen, block, blen, body, bodyLen, err, errSize) => {
      const ctr = controllers.get(h);
      const all = readBlock(getMemory, block, blen);
      const hn = Number(all[0]); const names = all.slice(1, 1 + hn), values = all.slice(1 + hn, 1 + 2 * hn);
      const rest = all.slice(1 + 2 * hn); const on = Number(rest[0]);
      let options;
      try {
        if (typeof globalThis.fetch !== 'function' || typeof globalThis.AbortController !== 'function') throw new Error("This browser doesn't support fetch API. Please use a modern browser. See also https://learn.microsoft.com/aspnet/core/blazor/supported-platforms");
        let payload = null;
        if (bodyLen === -2) {
          const transformStream = new TransformStream();
          ctr.streamWriter = transformStream.writable.getWriter();
          mute(ctr.streamWriter.closed); mute(ctr.streamWriter.ready);
          payload = transformStream.readable;
        } else if (bodyLen >= 0) payload = bytesAt(getMemory, body, bodyLen).slice();
        const headers = new Headers();
        for (let i = 0; i < hn; i++) headers.append(names[i], values[i]);
        options = { body: payload, headers, signal: ctr.abortController.signal };
        if (typeof ReadableStream !== 'undefined' && payload instanceof ReadableStream) options.duplex = 'half';
        for (let i = 0; i < on; i++) {
          // (a value's JavaScript type is its first character: s string, b boolean, d number, n null)
          const v = rest[1 + on + i];
          options[rest[1 + i]] = v[0] === 'n' ? null : v[0] === 'b' ? v === 'btrue' : v[0] === 'd' ? Number(v.slice(1)) : v.slice(1);
        }
      } catch (e) { return thrown(getMemory, e, err, errSize); }
      const url = readChars(getMemory, uri, ulen);
      ctr.responsePromise = (async () => fetch(url, options))().then((res) => {
        ctr.response = res;
        ctr.responseHeaderNames = []; ctr.responseHeaderValues = [];
        if (res.headers && res.headers.entries) for (const [n, v] of res.headers.entries()) { ctr.responseHeaderNames.push(n); ctr.responseHeaderValues.push(v); }
        return null;
      });
      settle(op, ctr.responsePromise);
      return 0;
    },
    [IO.stream_write]: (h, op, buf, len) => {
      const ctr = controllers.get(h);
      const copy = bytesAt(getMemory, buf, len).slice();
      settle(op, (async () => {
        try { await ctr.streamWriter.ready; await ctr.streamWriter.write(copy); } catch { throw new Error('BrowserHttpWriteStream.Rejected'); }
      })());
      return 0;
    },
    [IO.stream_close]: (h, op) => {
      const ctr = controllers.get(h);
      settle(op, (async () => {
        try { await ctr.streamWriter.ready; await ctr.streamWriter.close(); } catch { throw new Error('BrowserHttpWriteStream.Rejected'); }
      })());
      return 0;
    },
    [IO.status]: (h) => controllers.get(h)?.response?.status ?? 0,
    // (-1: undefined, no response)
    [IO.type]: (h, buf, size) => { const t = controllers.get(h)?.response?.type; return t === undefined ? -1 : writeChars(getMemory, t, buf, size); },
    [IO.headers]: (h, buf, size) => {
      const ctr = controllers.get(h);
      return writeChars(getMemory, blockString([...(ctr?.responseHeaderNames ?? []), ...(ctr?.responseHeaderValues ?? [])]), buf, size);
    },
    [IO.body_length]: (h, op) => {
      const ctr = controllers.get(h);
      settle(op, (async () => {
        const ab = await ctr.response.arrayBuffer();
        ctr.responseBuffer = ab; ctr.currentBufferOffset = 0;
        return ab.byteLength;
      })());
      return 0;
    },
    [IO.body]: (h, buf, size) => {
      const ctr = controllers.get(h);
      if (!ctr?.responseBuffer || ctr.currentBufferOffset === ctr.responseBuffer.byteLength) return 0;
      const source = new Uint8Array(ctr.responseBuffer, ctr.currentBufferOffset);
      const n = Math.min(size, source.byteLength);
      bytesAt(getMemory, buf, n).set(source.subarray(0, n));
      ctr.currentBufferOffset += n;
      return n;
    },
    [IO.stream_read]: (h, op, buf, size) => {
      const ctr = controllers.get(h);
      settle(op, (async () => {
        await ctr.responsePromise;
        if (!ctr.response.body) return 0; // (in Firefox a HEAD's body is null)
        if (!ctr.streamReader) { ctr.streamReader = ctr.response.body.getReader(); mute(ctr.streamReader.closed); }
        if (!ctr.currentStreamReaderChunk || ctr.currentBufferOffset === undefined) {
          ctr.currentStreamReaderChunk = await ctr.streamReader.read();
          ctr.currentBufferOffset = 0;
        }
        if (ctr.currentStreamReaderChunk.done) {
          if (ctr.isAborted) throw new Error('OperationCanceledException');
          return 0;
        }
        const chunk = ctr.currentStreamReaderChunk.value;
        const remaining = chunk.byteLength - ctr.currentBufferOffset;
        const n = Math.min(remaining, size);
        bytesAt(getMemory, buf, n).set(chunk.subarray(ctr.currentBufferOffset, ctr.currentBufferOffset + n));
        ctr.currentBufferOffset += n;
        if (remaining === n) ctr.currentStreamReaderChunk = undefined;
        return n;
      })());
      return 0;
    },

    // ---- web-socket.ts
    [IO.ws_create]: (uri, ulen, protocols, plen, statusPtr, err, errSize) => {
      const url = readChars(getMemory, uri, ulen);
      const subProtocols = plen >= 0 ? readBlock(getMemory, protocols, plen) : null;
      let ws;
      try {
        if (typeof globalThis.WebSocket !== 'function') throw new Error("This browser doesn't support WebSocket API. Please use a modern browser. See also https://learn.microsoft.com/aspnet/core/blazor/supported-platforms");
        try {
          ws = new globalThis.WebSocket(url, subProtocols || undefined);
        } catch (error) {
          warn('WebSocket error in ws_wasm_create: ' + error.toString());
          throw error;
        }
      } catch (e) { return thrown(getMemory, e, err, errSize); }
      const h = nextHandle++;
      const s = {
        ws, receiveEvents: [], receivePromises: [], openOp: undefined, openUsed: false, sendPromises: [], closePromises: [],
        statusPtr, released: false, aborted: false, closeSent: false, closeReceived: false, pendingError: undefined,
        sendBuffer: null, sendBufferOffset: 0, sendBufferType: 0, closeStatus: undefined, closeStatusDescription: undefined,
      };
      sockets.set(h, s);
      ws.binaryType = 'arraybuffer';
      const status = (count, type, end) => {
        if (s.released) return; // (the handle was released: nothing waits on the status any more)
        setI32(getMemory, s.statusPtr, count); setI32(getMemory, s.statusPtr + 4, type); setI32(getMemory, s.statusPtr + 8, end);
      };
      s.status = status;
      const onOpen = () => {
        try {
          if (s.aborted) return;
          s.opened = true;
          if (s.openOp !== undefined) { const op = s.openOp; s.openOp = undefined; ok(op); }
        } catch (error) { warn('failed to propagate WebSocket open event: ' + error.toString()); }
      };
      const onMessage = (ev) => {
        try {
          if (s.aborted) return;
          onSocketMessage(s, ev);
        } catch (error) { warn('failed to propagate WebSocket message event: ' + error.toString()); }
      };
      const onClose = (ev) => {
        try {
          ws.removeEventListener('message', onMessage);
          if (s.aborted) return;
          s.closeReceived = true;
          s.closeStatus = ev.code;
          s.closeStatusDescription = ev.reason;
          if (s.openUsed && s.openOp !== undefined) { const op = s.openOp; s.openOp = undefined; fail(op, new Error(ev.reason)); }
          for (const op of s.closePromises.splice(0)) ok(op);
          // send close to any pending receivers, to wake them
          setTimeout(() => {
            for (const r of s.receivePromises.splice(0)) { status(0, 2, 1); ok(r.op); }
          }, 0);
        } catch (error) { warn('failed to propagate WebSocket close event: ' + error.toString()); }
      };
      const onError = (ev) => {
        try {
          if (s.aborted) return;
          ws.removeEventListener('message', onMessage);
          const message = ev.message ? 'WebSocket error: ' + ev.message : 'WebSocket error';
          warn(message);
          s.pendingError = message;
          rejectAll(s, new Error(message));
        } catch (error) { warn('failed to propagate WebSocket error event: ' + error.toString()); }
      };
      ws.addEventListener('message', onMessage);
      ws.addEventListener('open', onOpen, { once: true });
      ws.addEventListener('close', onClose, { once: true });
      ws.addEventListener('error', onError, { once: true });
      return h;
    },
    [IO.ws_state]: (h) => {
      const s = sockets.get(h);
      if (!s) return -1;
      const ws = s.ws;
      if (ws.readyState != WS_CLOSED) return ws.readyState ?? -1;
      if (s.receiveEvents.length == 0) return ws.readyState ?? -1;
      return s.closeSent ? WS_CLOSING : WS_OPEN;
    },
    [IO.ws_open]: (h, op) => {
      const s = sockets.get(h);
      if (s.pendingError) { rejected(op, s.pendingError); return PENDING; }
      s.openUsed = true;
      // (the open promise was made at create: if it has settled, so does this)
      if (s.opened) ok(op);
      else s.openOp = op;
      return PENDING;
    },
    [IO.ws_send]: (h, op, buf, len, type, end) => {
      const s = sockets.get(h);
      if (s.pendingError) { rejected(op, s.pendingError); return PENDING; }
      if (s.aborted || s.closeSent) { rejected(op, 'InvalidState: The WebSocket is not connected.'); return PENDING; }
      // a server-initiated close but not a partial close: CloseOutputAsync_ServerInitiated_CanSend expects no failure here
      if (s.ws.readyState == WS_CLOSED) return RESOLVED;
      const view = len > 0 ? bytesAt(getMemory, buf, len) : new Uint8Array(0);
      const whole = sendBuffering(s, view, type, end !== 0);
      if (!end || !whole) return RESOLVED;
      return sendAndWait(s, op, whole);
    },
    [IO.ws_receive]: (h, op, buf, len) => {
      const s = sockets.get(h);
      if (s.pendingError) { rejected(op, s.pendingError); return PENDING; }
      // (no quick return when the close was received: messages may still be queued)
      if (s.aborted) { s.status(0, 2, 1); return RESOLVED; }
      if (s.receiveEvents.length) { receiveBuffering(s, buf, len); return RESOLVED; }
      if (s.closeReceived) { s.status(0, 2, 1); return RESOLVED; }
      s.receivePromises.push({ op, buf, len });
      return PENDING;
    },
    [IO.ws_close]: (h, op, code, reason, rlen, wait, err, errSize) => {
      const s = sockets.get(h);
      if (s.aborted || s.closeSent || s.ws.readyState == WS_CLOSED) return RESOLVED;
      if (s.pendingError) { rejected(op, s.pendingError); return PENDING; }
      s.closeSent = true;
      const text = rlen >= 0 ? readChars(getMemory, reason, rlen) : null;
      try {
        if (typeof text === 'string') s.ws.close(code, text); else s.ws.close(code);
      } catch (e) { return thrown(getMemory, e, err, errSize); }
      if (wait) { s.closePromises.push(op); return PENDING; }
      return RESOLVED;
    },
    [IO.ws_abort]: (h) => {
      const s = sockets.get(h);
      if (!s || s.aborted || s.closeSent) return 0;
      s.aborted = true;
      rejectAll(s, new Error('OperationCanceledException'));
      try {
        // this is different from Managed implementation
        s.ws.close(1000, 'Connection was aborted.');
      } catch (error) { warn('WebSocket error in ws_wasm_abort: ' + error.toString()); }
      return 0;
    },
    // (GetPropertyAsString("protocol"))
    [IO.ws_protocol]: (h, buf, size) => { const p = sockets.get(h)?.ws.protocol; return p == null ? -1 : writeChars(getMemory, p, buf, size); },
    // (HasProperty("closeStatus"): set by the close event)
    [IO.ws_close_status]: (h) => sockets.get(h)?.closeStatus ?? -1,
    [IO.ws_close_description]: (h, buf, size) => { const d = sockets.get(h)?.closeStatusDescription; return d == null ? -1 : writeChars(getMemory, d, buf, size); },
    // (releasing the proxy: the socket itself is left as it is, as the browser runtime leaves it)
    [IO.ws_release]: (h) => { const s = sockets.get(h); if (s) s.released = true; sockets.delete(h); return 0; },
  };

  // a rejected promise (rejectedPromise): settled on a later turn, as a promise is
  const rejected = (op, message) => { Promise.reject(new Error(message)).catch((e) => fail(op, e)); };

  function rejectAll(s, error) {
    // (an open promise nobody asked for yet is not rejected: ws_open gives the pending error then)
    if (s.openUsed && s.openOp !== undefined) { const op = s.openOp; s.openOp = undefined; fail(op, error); }
    for (const op of s.closePromises.splice(0)) fail(op, error);
    for (const p of s.sendPromises.splice(0)) { p.done = true; fail(p.op, error); }
    for (const r of s.receivePromises.splice(0)) fail(r.op, error);
  }

  function sendAndWait(s, op, data) {
    const ws = s.ws;
    ws.send(data);
    s.sendBuffer = null;
    // if the remaining send buffer is small, don't block, so the throughput doesn't suffer; otherwise block, so the
    // application sending large data gets some back pressure (this is different from Managed implementation)
    if (ws.bufferedAmount < sendBlockingThreshold) return RESOLVED;
    const p = { op, done: false };
    s.sendPromises.push(p);
    let nextDelay = 1;
    const finish = (error) => {
      if (p.done) return;
      p.done = true;
      const i = s.sendPromises.indexOf(p);
      if (i > -1) s.sendPromises.splice(i, 1);
      if (error) fail(op, error); else ok(op);
    };
    const check = () => {
      try {
        if (p.done) return;
        if (ws.bufferedAmount === 0) finish();
        else {
          const readyState = ws.readyState;
          if (readyState != WS_OPEN && readyState != WS_CLOSING) finish(new Error(`InvalidState: ${readyState} The WebSocket is not connected.`));
          else { setTimeout(check, nextDelay); nextDelay = Math.min(nextDelay * 1.5, 1000); }
        }
      } catch (error) {
        warn('WebSocket error in web_socket_send_and_wait: ' + error.toString());
        finish(error);
      }
    };
    setTimeout(check, 0);
    return PENDING;
  }

  function onSocketMessage(s, event) {
    if (typeof event.data === 'string') {
      // unpaired surrogates become U+FFFD (the encoding standard's UTF-8 encode, which never throws)
      s.receiveEvents.push({ type: 0, data: new TextEncoder().encode(event.data), offset: 0 });
    } else {
      if (event.data.constructor.name !== 'ArrayBuffer') throw new Error('ERR19: WebSocket receive expected ArrayBuffer');
      s.receiveEvents.push({ type: 1, data: new Uint8Array(event.data), offset: 0 });
    }
    if (s.receivePromises.length && s.receiveEvents.length > 1) throw new Error('ERR21: Invalid WS state');
    while (s.receivePromises.length && s.receiveEvents.length) {
      const r = s.receivePromises.shift();
      receiveBuffering(s, r.buf, r.len);
      ok(r.op);
    }
  }

  function receiveBuffering(s, buf, len) {
    const event = s.receiveEvents[0];
    const count = Math.min(len, event.data.length - event.offset);
    if (count > 0) {
      bytesAt(getMemory, buf, count).set(event.data.subarray(event.offset, event.offset + count));
      event.offset += count;
    }
    const end = event.data.length === event.offset ? 1 : 0;
    if (end) s.receiveEvents.shift();
    s.status(count, event.type, end);
  }

  function sendBuffering(s, view, type, end) {
    let buffer = s.sendBuffer;
    let offset = 0;
    const length = view.byteLength;
    if (buffer) {
      offset = s.sendBufferOffset;
      // match desktop WebSocket behavior by copying message_type of the first part
      type = s.sendBufferType;
      if (length !== 0) {
        if (offset + length > buffer.length) {
          const grown = new Uint8Array(Math.trunc((offset + length + 50) * 1.5));
          grown.set(buffer, 0);
          grown.subarray(offset).set(view);
          s.sendBuffer = buffer = grown;
        } else buffer.subarray(offset).set(view);
        offset += length;
        s.sendBufferOffset = offset;
      }
    } else if (!end) {
      if (length !== 0) {
        buffer = view.slice();
        offset = length;
        s.sendBufferOffset = offset;
        s.sendBuffer = buffer;
      }
      s.sendBufferType = type;
    } else if (length !== 0) {
      buffer = view.slice(); // (a copy: the module's memory is shared)
      offset = length;
    }
    if (end) {
      if (offset == 0 || buffer == null) return new Uint8Array(0);
      // text: UTF-8 bytes to a string, unvalidated (dotnet/runtime#59214)
      if (type === 0) return new TextDecoder('utf-8', { fatal: false }).decode(buffer.subarray(0, offset));
      return buffer.subarray(0, offset);
    }
    return null;
  }

  return handlers;
}
