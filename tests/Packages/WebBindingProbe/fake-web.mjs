// A small fake "web" for tools/web-bindings-check.mjs (Node has no DOM): the interfaces WebBindingLib's members name,
// installed on globalThis before host/run.mjs loads the module (node --import). Not a DOM: just enough object model to
// exercise every member kind and marshalled type.
class Element {
  constructor(tagName) {
    this.tagName = String(tagName).toUpperCase();
    this.id = '';
    this.hidden = false;
    this.attrs = new Map();
    this.children = [];
    this.listeners = new Map();
  }
  setAttribute(name, value) { this.attrs.set(name, String(value)); }
  getAttribute(name) { return this.attrs.has(name) ? this.attrs.get(name) : null; }
  appendChild(child) { this.children.push(child); return child; }
  get childCount() { return this.children.length; }
  get firstChild() { return this.children[0] ?? null; }
  isSameNode(other) { return this === other; }
  fail(message) { throw new TypeError(message); }
  addEventListener(type, f) {
    const list = this.listeners.get(type) ?? [];
    if (!list.includes(f)) list.push(f); // (as the DOM: the same function twice is one listener)
    this.listeners.set(type, list);
  }
  removeEventListener(type, f) {
    const list = this.listeners.get(type) ?? [];
    const i = list.indexOf(f);
    if (i >= 0) list.splice(i, 1);
  }
  dispatch(type, detail) {
    const list = [...(this.listeners.get(type) ?? [])];
    for (const f of list) f({ type, detail, target: this });
    return list.length;
  }
}
class Document extends Element {
  createElement(tag) { return new Element(tag); }
}
globalThis.Element = Element;
globalThis.document = new Document('#document');
globalThis.Calc = {
  add: (a, b) => a + b,
  mix: (a, b, c, d, e, f, g) => `${a}|${b}|${c}|${d}|${e}|${f}|${g}`.length * 1000 + a + b + c + d + e + f + g,
  twice: (a) => a * 2,
  unsigned: (a) => a + 1,
  ulongText: (a) => `${typeof a} ${a}`,
  not: (a) => (typeof a === 'boolean' ? !a : 'not a boolean'),
  half: (a) => a / 2,
  mode: (m) => (m + 1) % 3,
  counter: 0,
  apply: (f, a, b) => f(a, b),
  map: (f, s) => `${f(s)}`,
  pick: (f, x, y) => f(x, y),
  makeChild: (f) => { const e = f('span'); return `${e instanceof Element} ${e.tagName}`; },
  callThrowing: (f) => f(1),
};
globalThis.Text = {
  upper: (s) => s.toUpperCase(),
  describe: (s) => (s === null ? 'null' : `"${s}" (${s.length})`),
  orNull: (s) => (s === '' ? null : s),
  repeat: (s, n) => s.repeat(n),
  length: (s) => s.length,
};
globalThis.Bytes = {
  sum: (a) => (a instanceof Uint8Array ? a.reduce((x, y) => x + y, 0) : -1),
  fill: (a, v) => { if (a instanceof Int32Array) a.fill(v); },
  total: (a) => (a instanceof Float64Array ? a.reduce((x, y) => x + y, 0) : -1),
  kind: (a) => `${a.constructor.name}:${a.length}:${Array.from(a).join(',')}`,
};
// (settled: false while the export that settles the promise runs; a microtask queued after the resolve, so after the
// glue's reaction, sets it: a continuation that ran inside the settle export would see false)
const later = (v) => new Promise((resolve) => setTimeout(() => { Timer.settled = false; resolve(v); Promise.resolve().then(() => { Timer.settled = true; }); }, 1));
globalThis.Timer = {
  settled: true,
  later: (v) => later(v + '!'),
  laterNumber: (v) => later(v * 10),
  laterElement: (tag) => later(new Element(tag)),
  tick: () => later(undefined),
  refuse: (why) => new Promise((_, reject) => setTimeout(() => reject(new RangeError(why)), 1)),
};
