// What changes between rounds: reads the fingerprints IL2WASM_IL_ROUNDS_DUMP=<prefix> writes (one file per round,
// lines "w <static>", "a <method> <args>", "i <slot> <impls>", "r <method> <value>") and counts, per kind and per round
// step, the lines added, removed and changed (same key, other text), with a sample of each.
// usage: node tools/rounds-diff.mjs <prefix> [samples=3]
import { readFileSync, existsSync } from 'node:fs';
const prefix = process.argv[2], samples = +(process.argv[3] ?? 3);
const key = (l) => { const k = l[0]; const rest = l.slice(2); if (k === 'w') return [k, rest]; const sp = rest.indexOf(' '); return [k, sp < 0 ? rest : rest.slice(0, sp)]; };
// (a method's text has spaces: "a Ret Name(args) v,v": split at the last space of the key part, as the text is "a <M> <vals>")
function load(n) {
  const f = `${prefix}.${n}`;
  if (!existsSync(f)) return null;
  const m = new Map();
  for (const l of readFileSync(f, 'utf8').split('\n')) {
    if (!l || !'wair'.includes(l[0]) || l[1] !== ' ') continue;
    const k = l[0];
    if (k === 'w') { m.set('w ' + l.slice(2), ''); continue; }
    // the method's name ends at the first ") " (a signature's closing parenthesis) or at the last space
    const rest = l.slice(2);
    const p = rest.lastIndexOf(') ');
    const name = p >= 0 ? rest.slice(0, p + 1) : rest.slice(0, rest.indexOf(' '));
    m.set(k + ' ' + name, p >= 0 ? rest.slice(p + 2) : rest.slice(rest.indexOf(' ') + 1));
  }
  return m;
}
let prev = load(0);
for (let n = 1; ; n++) {
  const cur = load(n);
  if (!cur) break;
  const st = { w: [0, 0, 0], a: [0, 0, 0], i: [0, 0, 0], r: [0, 0, 0] };
  const ex = { w: [], a: [], i: [], r: [] };
  for (const [k, v] of cur) {
    const t = k[0];
    if (!prev.has(k)) { st[t][0]++; if (ex[t].length < samples) ex[t].push('+ ' + k.slice(2, 110) + ' ' + v.slice(0, 50)); }
    else if (prev.get(k) !== v) { st[t][2]++; if (ex[t].length < samples) ex[t].push('~ ' + k.slice(2, 110) + ' ' + prev.get(k).slice(0, 40) + ' -> ' + v.slice(0, 40)); }
  }
  for (const k of prev.keys()) if (!cur.has(k)) { const t = k[0]; st[t][1]++; if (ex[t].length < samples) ex[t].push('- ' + k.slice(2, 110)); }
  console.log(`round ${n - 1} -> ${n}: ` + Object.entries(st).map(([t, [a, r, c]]) => `${t}: +${a} -${r} ~${c} (of ${[...cur.keys()].filter((k) => k[0] === t).length})`).join('   '));
  for (const t of Object.keys(ex)) for (const s of ex[t]) console.log(`    ${t} ${s}`);
  prev = cur;
}
