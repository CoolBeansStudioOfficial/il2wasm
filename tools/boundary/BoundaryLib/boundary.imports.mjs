// The host side of the boundary micro-benchmark (tools/boundary.mjs): the "boundary" import module. The same file
// serves il2wasm's module (host/natives.mjs loads it: { memory, exports }) and NativeAOT-LLVM's build
// (tools/boundary/naot/run.cjs gives it the Emscripten instance's memory and exports).
export default function ({ memory, exports }) {
  const utf8 = new TextDecoder('utf-8'), utf16 = new TextDecoder('utf-16le');
  let next = 1, live = 0, sink = 0;
  // (a decoder refuses a view of a SharedArrayBuffer in a browser; Node's takes one, the same on both sides)
  const u8 = () => new Uint8Array(memory.buffer), u16 = () => new Uint16Array(memory.buffer);
  return {
    noop() {},
    add_i: (a, b) => (a + b) | 0,
    add_d: (a, b) => a + b,
    mix: (a, b, c, d) => (a + c + (b + d)) | 0,
    str_take: (p) => p & 1,
    utf8z_decode(p) {
      const b = u8(); let e = p; while (b[e]) e++;
      const s = utf8.decode(b.subarray(p, e)); sink ^= s.length; return s.length;
    },
    utf16z_decode(p) {
      const w = u16(); let e = p >> 1; while (w[e]) e++;
      const s = utf16.decode(u8().subarray(p, e << 1)); sink ^= s.length; return s.length;
    },
    utf16_decode(p, n) {
      const s = n < 32 ? String.fromCharCode.apply(null, u16().subarray(p >> 1, (p >> 1) + n)) : utf16.decode(u8().subarray(p, p + 2 * n));
      sink ^= s.length; return s.length;
    },
    bytes: (p, n) => p & 1,
    export_loop(n) {
      const f = exports().boundary_export;
      let acc = 0;
      const t0 = performance.now();
      for (let i = 0; i < n; i++) acc = (acc + f(i, 1.5)) | 0;
      const t = performance.now() - t0;
      sink ^= acc;
      return t * 1e6;
    },
    handle_new() { live++; return next++; },
    handle_free(h) { if (h) live--; },
    handles_live: () => live,
  };
}
