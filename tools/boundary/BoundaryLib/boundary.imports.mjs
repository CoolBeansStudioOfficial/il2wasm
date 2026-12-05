// The host side of the boundary micro-benchmark (tools/boundary.mjs): the "boundary" import module. The same file
// serves il2wasm's module (host/natives.mjs loads it: { memory, exports }) and NativeAOT-LLVM's build
// (tools/boundary/naot/run.cjs gives it the Emscripten instance's memory and exports).
export default function ({ memory, exports }) {
  const utf8 = new TextDecoder('utf-8'), utf16 = new TextDecoder('utf-16le');
  let next = 1, live = 0, sink = 0;
  // (a decoder refuses a view of a SharedArrayBuffer in a browser; Node's takes one, the same on both sides)
  const u8 = () => new Uint8Array(memory.buffer), u16 = () => new Uint16Array(memory.buffer);
  let buf = null, U8 = null, U16 = null;
  const chunks = (a, i, e) => {
    let s = '';
    for (; i + 8 <= e; i += 8) s += String.fromCharCode(a[i], a[i + 1], a[i + 2], a[i + 3], a[i + 4], a[i + 5], a[i + 6], a[i + 7]);
    for (; i < e; i++) s += String.fromCharCode(a[i]);
    return s;
  };
  const views = () => { const b = memory.buffer; if (b !== buf) { buf = b; U8 = new Uint8Array(b); U16 = new Uint16Array(b); } };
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
    // (what a page's glue would do: views made again only when the memory grows; a short string decoded eight
    // chars to a String.fromCharCode, a long one by a TextDecoder over a view, never a copy: a TextDecoder call costs
    // about 100 ns, a typed array's slice of a SharedArrayBuffer makes a new one, microseconds)
    utf8z_fast(p) {
      views(); const b = U8; let e = p, ascii = true;
      for (let c; (c = b[e]) !== 0; e++) if (c >= 0x80) ascii = false;
      const s = ascii && e - p <= 64 ? chunks(b, p, e) : utf8.decode(b.subarray(p, e));
      sink ^= s.length; return s.length;
    },
    utf16_fast(p, n) {
      views();
      const s = n <= 64 ? chunks(U16, p >> 1, (p >> 1) + n) : utf16.decode(U8.subarray(p, p + 2 * n));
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
