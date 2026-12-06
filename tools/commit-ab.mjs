// commit-ab.mjs: tools/bench-ab.mjs and tools/frames-ab.mjs across two commits instead of two switch sets.
//   node commit-ab.mjs <bench|frames> --rounds N A=<root> B=<root> [scene...]
// Each build is compiled by its own root's compiler (ilBuild from that root), with the same framework; runs alternate
// as in the repository's scripts; the host is A's (host/ is identical between the two commits measured).
import { spawnSync } from 'node:child_process';
import { mkdirSync, statSync } from 'node:fs';
import { join } from 'node:path';
const args = process.argv.slice(2);
const kind = args[0];
const ri = args.indexOf('--rounds'); const rounds = ri >= 0 ? +args[ri + 1] : 3;
const builds = args.filter((a) => a.includes('=') && !a.startsWith('--')).map((a) => { const k = a.indexOf('='); return { name: a.slice(0, k), root: a.slice(k + 1) }; });
const scenesPicked = args.slice(1).filter((a, i) => !a.includes('=') && !a.startsWith('--') && args[i] !== '--rounds');
const out = process.env.AB_OUT; mkdirSync(out, { recursive: true });
const host = join(builds[0].root, 'host', 'run.mjs');
for (const b of builds) {
  const { ilBuild } = await import(join(b.root, 'tools', 'il-build.mjs'));
  b.wasm = join(out, `${kind}-${b.name}.wasm`);
  const src = join(b.root, 'tools', kind);
  b.compileMs = kind === 'bench'
    ? ilBuild(b.root, { sources: [join(src, 'Programs.cs')], main: 'static class IlMain { static void Main() => Bench.RunAll(); }', out: b.wasm, build: true })
    : ilBuild(b.root, { sources: [join(src, 'Frames.cs')], main: 'static class IlMain { static void Main(string[] args) => Frames.Run(args[0]); }', out: b.wasm, build: true });
  b.size = statSync(b.wasm).size;
}
console.log(`sizes: ${builds.map((b) => `${b.name} ${b.size} bytes (compile ${b.compileMs} ms)`).join(', ')}; delta ${builds[1].size - builds[0].size} bytes`);
let bad = 0;
if (kind === 'bench') {
  for (const b of builds) { b.times = new Map(); b.checks = new Map(); }
  const names = [];
  for (let r = 0; r < rounds; r++)
    for (let k = 0; k < builds.length; k++) {
      const b = builds[(k + r) % builds.length];
      const w = spawnSync(process.execPath, [host, b.wasm], { encoding: 'utf8' });
      if (w.status !== 0) { console.error(w.stdout.slice(-1000), w.stderr); throw new Error(`${b.name} failed`); }
      for (const m of w.stdout.matchAll(/^bench (\S+) best_us=(\d+) first_us=\d+ check=(-?\d+)/gm)) {
        if (!names.includes(m[1])) names.push(m[1]);
        if (!b.times.has(m[1])) b.times.set(m[1], []);
        b.times.get(m[1]).push(+m[2] / 1000); b.checks.set(m[1], m[3]);
      }
    }
  console.log(`benchmark     ${builds.map((b) => (b.name + ' ms').padStart(10)).join('')}   B/A    each round (${builds.map((b) => b.name).join(' | ')})`);
  let geo = 0;
  for (const n of names) {
    const best = builds.map((b) => Math.min(...b.times.get(n)));
    geo += Math.log(best[1] / best[0]);
    if (builds[1].checks.get(n) !== builds[0].checks.get(n)) { bad++; console.log(`${n}: checksum differs`); }
    console.log(`${n.padEnd(13)} ${best.map((v) => v.toFixed(2).padStart(10)).join('')}  ${(best[1] / best[0]).toFixed(3)}   ${builds.map((b) => b.times.get(n).map((v) => v.toFixed(2)).join(' ')).join(' | ')}`);
  }
  console.log(`geometric mean B/A: ${Math.exp(geo / names.length).toFixed(3)}x over ${names.length} benchmarks, ${rounds} rounds`);
} else {
  const scenes = scenesPicked.length ? scenesPicked : ['churn', 'collections', 'strings', 'tree', 'bigdrop'];
  const stats = (text, scene) => { const m = new RegExp(`^frames ${scene} (.*)$`, 'm').exec(text); if (!m) return null; const t = m[1].split(',').map(Number).sort((a, b) => a - b); const q = (p) => t[Math.min(t.length - 1, Math.floor(p * t.length))]; return { median: q(0.5), p99: q(0.99), p999: q(0.999), worst: t[t.length - 1], check: new RegExp(`^check ${scene} (-?\\d+)`, 'm').exec(text)?.[1] }; };
  const ms = (ns) => (ns / 1e6).toFixed(4);
  console.log('scene        build  median ms   p99 ms  p99.9 ms  worst ms   each round\'s median; each round\'s p99.9');
  for (const scene of scenes) {
    const res = builds.map(() => ({ medians: [], p999s: [], median: Infinity, p99: Infinity, p999: Infinity, worst: Infinity, check: null }));
    for (let r = 0; r < rounds; r++)
      for (let k = 0; k < builds.length; k++) {
        const i = (k + r) % builds.length;
        const w = spawnSync(process.execPath, [host, builds[i].wasm, '--', scene], { encoding: 'utf8', maxBuffer: 1 << 26 });
        const s = w.status === 0 && stats(w.stdout, scene);
        if (!s) { console.error(w.stdout.slice(-1000), w.stderr); throw new Error(`${builds[i].name} failed on ${scene}`); }
        const x = res[i]; x.medians.push(s.median); x.p999s.push(s.p999); x.median = Math.min(x.median, s.median); x.p99 = Math.min(x.p99, s.p99); x.p999 = Math.min(x.p999, s.p999); x.worst = Math.min(x.worst, s.worst); x.check = s.check;
      }
    if (res[1].check !== res[0].check) { bad++; console.log(`${scene}: checksum differs`); }
    for (let i = 0; i < builds.length; i++)
      console.log(`${(i === 0 ? scene : '').padEnd(12)} ${builds[i].name.padEnd(5)} ${ms(res[i].median).padStart(9)} ${ms(res[i].p99).padStart(8)} ${ms(res[i].p999).padStart(9)} ${ms(res[i].worst).padStart(9)}   ${res[i].medians.map(ms).join(' ')}; ${res[i].p999s.map((v) => (v / 1e6).toFixed(3)).join(' ')}`);
  }
}
process.exit(bad ? 1 : 0);
