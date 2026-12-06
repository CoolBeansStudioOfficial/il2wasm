// The threads scenes (tools/frames-threads) built by two or more il2wasm compilers (main and a branch, or one compiler
// with and without switches), run in turn as tools/bench-ab.mjs does for the benchmarks: per scene and build the median,
// worst frame and wall time, each the lowest over the rounds, the ratio to the first build, the ratio to the same
// build's program without threads (the owner's "threads faster than no threads"), and every round's median and worst.
// Beside every scene, the build's spinN and shift 3's frame target "worst <= spinN worst + 1 ms" (SHIFT-3.md 5).
//   node tools/threads-ab.mjs [--rounds N] [--oversubscribe] [--no-build] [--js-young MB] [--json file] <name>=<source>[,SWITCH=1,...] ... [scene|group...]
//   node tools/threads-ab.mjs --rounds 5 main=origin/main branch=.
//   node tools/threads-ab.mjs on=. off=.,IL2WASM_NO_RC_FAST_PLAIN=1 shared lock4
// <source>: empty or `.` is this checkout; a directory is that checkout; anything else is a git ref, checked out as a
// worktree in tests/out/threads-ab/src-<name> and built there (the IL tests and the framework, once per commit). Each
// build uses its own compiler, framework and host (host/run.mjs); every build compiles this checkout's scene sources, so
// a scene added here runs on main too. Groups: private shared handoff lock idle (default: private shared handoff
// lock), each capped at the machine's cores unless --oversubscribe; a scene of the program without threads (pchurn0,
// shared0, ...) and the spinN a scene needs are run for every build alongside.
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, isAbsolute, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { baseOf, busy, cores, groupScenes, low, runScene, target } from './frames-threads/scenes.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
const opt = (name, dflt) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : dflt; };
const valued = new Set(['--rounds', '--js-young', '--json']);
const rounds = +opt('--rounds', 3);
const young = opt('--js-young', '32');
const nodeFlags = [`--min-semi-space-size=${+young}`, `--max-semi-space-size=${+young}`];
const oversubscribe = args.includes('--oversubscribe'), noBuild = args.includes('--no-build');
const rest = args.filter((a, i) => !a.startsWith('--') && !valued.has(args[i - 1]));
const builds = rest.filter((a) => a.includes('=')).map((a) => {
  const k = a.indexOf('='), parts = a.slice(k + 1).split(',').filter(Boolean);
  const source = parts.length && !parts[0].includes('=') ? parts.shift() : '.';
  return { name: a.slice(0, k), source, env: Object.fromEntries(parts.map((s) => [s.slice(0, s.indexOf('=')), s.slice(s.indexOf('=') + 1)])) };
});
if (builds.length < 1) { console.error('usage: node tools/threads-ab.mjs [--rounds N] <name>=<source>[,SWITCH=1,...] ... [scene|group...]'); process.exit(2); }
const picked = rest.filter((a) => !a.includes('='));
const groupNames = ['private', 'shared', 'handoff', 'lock', 'idle'];
const idleScenes = ['churn', 'collections', 'strings', 'tree', 'bigdrop'].map((s) => 'idle_' + s);
const scenes = [];
for (const p of picked.length ? picked : ['private', 'shared', 'handoff', 'lock'])
  for (const s of p === 'idle' ? idleScenes : groupNames.includes(p) ? groupScenes(p, oversubscribe) : [p])
    if (!scenes.includes(s)) scenes.push(s);
const skipped = scenes.filter((s) => busy(s) > cores && !oversubscribe);
for (const s of skipped) console.log(`${s}: skipped, ${busy(s)} busy threads on ${cores} cores (--oversubscribe to run it)`);
const threaded = scenes.filter((s) => busy(s) > 0 && !skipped.includes(s) && !s.startsWith('spin'));
const bases = [...new Set([...scenes.filter((s) => busy(s) === 0), ...threaded.map((s) => s.startsWith('idle_') || s.startsWith('aidle_') ? s.replace(/^a?idle_/, '') : baseOf(s))])];
const spinScenes = [...new Set([...threaded.map((s) => 'spin' + busy(s)), ...scenes.filter((s) => s.startsWith('spin') && !skipped.includes(s))])];

const out = join(root, 'tests', 'out', 'threads-ab');
mkdirSync(out, { recursive: true });

// each build's checkout: this one, a directory, or a git ref in a worktree of its own (built once per commit)
const git = (cwd, ...a) => execFileSync('git', a, { cwd, encoding: 'utf8' }).trim();
function checkout(b) {
  if (b.source === '.' || b.source === '') return root;
  const dir = isAbsolute(b.source) ? b.source : resolve(process.cwd(), b.source);
  if (existsSync(join(dir, 'host', 'run.mjs'))) return dir;
  const commit = git(root, 'rev-parse', '--verify', b.source + '^{commit}');
  const wt = join(out, 'src-' + b.name);
  if (!existsSync(join(wt, '.git'))) git(root, 'worktree', 'add', '--detach', wt, commit);
  else if (git(wt, 'rev-parse', 'HEAD') !== commit) git(wt, 'checkout', '-q', '--detach', commit);
  return wt;
}
function prepare(dir, b) {
  const marker = join(dir, 'tests', 'out', 'threads-ab-built');
  const head = git(dir, 'rev-parse', 'HEAD');
  const isRoot = dir === root;
  // (this checkout: the IL tests are built as tools/il-build.mjs does, the framework is the caller's; another
  // checkout: both, once per commit, unless --no-build)
  if (noBuild) return;
  if (!isRoot && existsSync(marker) && readFileSync(marker, 'utf8') === head) return;
  console.error(`building ${b.name} (${dir === root ? 'this checkout' : `${b.source} at ${head.slice(0, 9)}`})...`);
  execFileSync('dotnet', ['build', join(dir, 'tests', 'Il2Wasm.IL.Tests'), '-c', 'Release', '-v', 'q', '--nologo'], { cwd: dir, stdio: ['ignore', 'ignore', 'inherit'] });
  if (isRoot) return;
  execFileSync(process.execPath, [join(dir, 'tools', 'build-corelib.mjs')], { cwd: dir, stdio: ['ignore', 'ignore', 'inherit'] });
  mkdirSync(dirname(marker), { recursive: true });
  writeFileSync(marker, head);
}

// the two programs of tools/frames-threads.mjs, from this checkout's sources, by each build's compiler and framework
const src = join(root, 'tools', 'frames-threads'), frames = join(root, 'tools', 'frames', 'Frames.cs');
function program(sources) {
  const usings = [], body = [];
  for (const f of sources)
    for (const line of readFileSync(f, 'utf8').replace(/^﻿/, '').split(/\r?\n/))
      if (/^using [A-Za-z0-9_.= ]+;\s*$/.test(line)) { if (!usings.includes(line.trim())) usings.push(line.trim()); } else body.push(line);
  return [...usings, ...body, 'static class IlMain { static void Main() { } }', ''].join('\n');
}
const singleCs = program([frames, join(src, 'Work.cs'), join(src, 'WasmMainSingle.cs')]);
const threadsCs = program([frames, join(src, 'Work.cs'), join(src, 'Threaded.cs'), join(src, 'WasmMainThreads.cs')]);
const built = new Map();
for (const b of builds) {
  b.dir = checkout(b);
  if (!built.has(b.dir)) { prepare(b.dir, b); built.set(b.dir, true); }
  const tests = join(b.dir, 'tests', 'Il2Wasm.IL.Tests', 'bin', 'Release', 'net11.0', 'Il2Wasm.IL.Tests.dll');
  const framework = b.dir === root ? (process.env.IL2WASM_FRAMEWORK ?? join(root, 'artifacts', 'framework')) : join(b.dir, 'artifacts', 'framework');
  if (!existsSync(join(framework, 'System.Private.CoreLib.dll'))) throw new Error(`no framework at ${framework}: node tools/build-corelib.mjs in ${b.dir}`);
  for (const [kind, cs] of [['single', singleCs], ['threads', threadsCs]]) {
    const wasm = join(out, `${kind}-${b.name}.wasm`), file = wasm.replace(/\.wasm$/, '.cs');
    writeFileSync(file, cs);
    const t0 = Date.now();
    execFileSync('dotnet', [tests, 'framework', framework, file, wasm], { stdio: ['ignore', 'ignore', 'inherit'], env: { ...process.env, ...b.env } });
    b[kind] = wasm;
    console.error(`${b.name}: ${kind} built in ${Date.now() - t0} ms`);
  }
  b.res = {};
}

// the rounds: every scene, base and spin once a round for every build, the builds' order turned each round
const items = [...bases.map((s) => ({ s, kind: 'single' })), ...threaded.map((s) => ({ s, kind: 'threads' })), ...spinScenes.map((s) => ({ s, kind: 'threads' }))];
for (let r = 0; r < rounds; r++)
  for (const it of items)
    for (let k = 0; k < builds.length; k++) {
      const b = builds[(k + r) % builds.length];
      const e = b.res[it.s] ??= { best: null, medians: [], worsts: [], checks: new Set(), failed: null };
      if (e.failed) continue;
      try {
        const s = runScene(b.dir, b[it.kind], it.s, nodeFlags);
        e.best = low(e.best, s); e.medians.push(s.median); e.worsts.push(s.worst); e.checks.add(s.check);
      } catch (err) { e.failed = err.message; console.error(`${b.name}: ${err.message}`); }
    }

// the table
const ms = (ns) => (ns / 1e6).toFixed(3);
const x = (a, b) => (a / b).toFixed(2) + 'x';
let bad = 0, rows = [];
console.log(`threads-ab: ${builds.map((b) => `${b.name}=${b.dir === root ? '.' : b.source}${Object.keys(b.env).length ? ',' + Object.entries(b.env).map(([k, v]) => `${k}=${v}`).join(',') : ''}`).join('  ')}; ${rounds} rounds, ${cores} cores${oversubscribe ? ', oversubscribed' : ''}; ms, lowest of the rounds`);
console.log(`${'scene'.padEnd(13)} ${'build'.padEnd(10)} ${'median'.padStart(8)} ${'worst'.padStart(8)} ${'wall'.padStart(7)}  ${`against ${builds[0].name}`.padEnd(24)} ${'against no threads'.padEnd(24)} each round's median; worst`);
for (const s of [...bases, ...threaded]) {
  const base = busy(s) === 0 ? null : s.startsWith('idle_') || s.startsWith('aidle_') ? s.replace(/^a?idle_/, '') : baseOf(s);
  const first = builds[0].res[s];
  builds.forEach((b, i) => {
    const e = b.res[s], name = (i === 0 ? s : '').padEnd(13);
    if (!e?.best) { console.log(`${name} ${b.name.padEnd(10)} failed: ${e?.failed ?? 'not run'}`); return; }
    const v = e.best, ref = i > 0 && first?.best ? `${x(v.median, first.best.median)} median, ${x(v.worst, first.best.worst)} worst` : '';
    const nb = base && b.res[base]?.best;
    const vsBase = nb ? `${x(v.median, nb.median)} median, ${x(v.wall, nb.wall)} wall` : '';
    console.log(`${name} ${b.name.padEnd(10)} ${ms(v.median).padStart(8)} ${ms(v.worst).padStart(8)} ${(v.wall / 1e6).toFixed(0).padStart(7)}  ${ref.padEnd(24)} ${vsBase.padEnd(24)} ${e.medians.map(ms).join(' ')}; ${e.worsts.map((w) => (w / 1e6).toFixed(2)).join(' ')}`);
    // (checksums: the same in every round and every build; N private worlds or lock threads differ from one by seeds)
    if (e.checks.size > 1) { bad++; console.log(`${''.padEnd(13)} ${b.name}'s checksum differs between rounds: ${[...e.checks].join(' ')}`); }
    if (i > 0 && first?.best && first.best.check !== v.check) { bad++; console.log(`${''.padEnd(13)} ${b.name}'s checksum ${v.check} is not ${builds[0].name}'s ${first.best.check}`); }
    if (nb && !/^(pchurn|ptree|lock)([2-9]|\d\d)/.test(s) && nb.check !== v.check) { bad++; console.log(`${''.padEnd(13)} ${b.name}'s checksum ${v.check} is not its program without threads' ${nb.check}`); }
    rows.push({ scene: s, build: b.name, ...v, medians: e.medians, worsts: e.worsts, base, baseMedian: nb?.median, baseWall: nb?.wall });
  });
  if (busy(s) > 0) {
    const n = busy(s);
    const parts = builds.map((b) => {
      const v = b.res[s]?.best, spin = b.res['spin' + n]?.best;
      if (!v || !spin) return `${b.name} -`;
      const t = target(s, v, spin);
      return `${b.name} ${ms(v.worst)} vs ${ms(spin.worst)} ${t.ok === true ? 'ok' : t.ok === false ? 'MISSED' : '(not a target)'}`;
    });
    console.log(`${''.padEnd(13)} ${'target'.padEnd(10)} worst <= spin${n} worst + 1 ms: ${parts.join('; ')}`);
  }
}
for (const s of spinScenes) builds.forEach((b, i) => {
  const v = b.res[s]?.best;
  if (v) console.log(`${(i === 0 ? s : '').padEnd(13)} ${b.name.padEnd(10)} ${ms(v.median).padStart(8)} ${ms(v.worst).padStart(8)} ${(v.wall / 1e6).toFixed(0).padStart(7)}  the machine: arithmetic alone on ${s.slice(4)} thread${s.slice(4) === "1" ? "" : "s"}`);
});
const json = opt('--json', null);
if (json) writeFileSync(json, JSON.stringify({ builds: builds.map((b) => ({ name: b.name, source: b.source, env: b.env })), cores, rounds, rows, spins: Object.fromEntries(builds.map((b) => [b.name, Object.fromEntries(spinScenes.map((s) => [s, b.res[s]?.best]))])) }, null, 1));
process.exit(bad ? 1 : 0);
