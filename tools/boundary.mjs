// The cost of crossing between a module and its JavaScript host (SPEC 8: a boundary call should cost a few
// nanoseconds), against NativeAOT-LLVM's WebAssembly build of the same program, in the same engine (Node, V8).
// tools/boundary: the program (Bench.cs), its host imports (BoundaryLib: [WasmImportLinkage] P/Invokes and their
// JavaScript, boundary.imports.mjs), il2wasm's project (BoundaryBench) and NativeAOT's (naot, run by naot/run.cjs with
// the same JavaScript). Each case is ns per operation, the best of five in-process repetitions, then the best over the runs.
//   node tools/boundary.mjs [--runs N] [--aot-dir dir] [--no-aot] [--no-build] [--json file]
// il2wasm's side is built by the il2wasm command line (src/Il2Wasm.Cli, built Release); NativeAOT's needs the
// Emscripten SDK 3.1.56 (EMSDK), as tools/bench.mjs's.
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
const opt = (name, dflt) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : dflt; };
const runs = +opt('--runs', 3);
const src = join(root, 'tools', 'boundary');
const out = join(root, 'tests', 'out', 'boundary');
mkdirSync(out, { recursive: true });

// il2wasm
const wasm = join(out, 'il2wasm', 'bench.wasm');
if (!args.includes('--no-build')) {
  const cli = join(root, 'src', 'Il2Wasm.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2wasm.exe' : 'il2wasm');
  const c = spawnSync(cli, [join(src, 'BoundaryBench'), '-o', wasm], { encoding: 'utf8' });
  if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
}

// NativeAOT-LLVM, compiled to WebAssembly (as tools/bench.mjs builds it)
const noAot = args.includes('--no-aot');
const aotDir = opt('--aot-dir', null) ?? join(out, 'naot');
const aotWasm = join(aotDir, 'boundary-naot.wasm');
const newest = Math.max(...[src, join(src, 'BoundaryLib'), join(src, 'naot')].flatMap((d) => readdirSync(d).filter((f) => /\.(cs|csproj|mjs|cjs)$/.test(f)).map((f) => statSync(join(d, f)).mtimeMs)));
if (!noAot && !opt('--aot-dir', null) && (!existsSync(aotWasm) || statSync(aotWasm).mtimeMs < newest)) {
  const emsdk = process.env.EMSDK ?? (existsSync('C:/tools/emsdk') ? 'C:/tools/emsdk' : null);
  if (!emsdk) throw new Error('NativeAOT for WebAssembly links with Emscripten 3.1.56: set EMSDK to its directory');
  console.error('publishing the NativeAOT build for WebAssembly...');
  const sub = (d) => { const p = join(emsdk, d); return existsSync(p) ? join(p, readdirSync(p)[0]) : null; };
  const env = { ...process.env, EMSDK: emsdk, PATH: [emsdk, join(emsdk, 'upstream', 'emscripten'), process.env.PATH].join(process.platform === 'win32' ? ';' : ':') };
  const py = sub('python'), nd = sub('node');
  if (py) env.EMSDK_PYTHON = join(py, process.platform === 'win32' ? 'python.exe' : 'bin/python3');
  if (nd) env.EMSDK_NODE = join(nd, process.platform === 'win32' ? 'node.exe' : 'bin/node');
  execFileSync('dotnet', ['publish', join(src, 'naot', 'boundary-naot.csproj'), '-c', 'Release', '-o', aotDir, '-v', 'q', '--nologo'], { stdio: ['ignore', 'ignore', 'inherit'], env });
}

function parse(text, into) {
  for (const line of text.split(/\r?\n/)) {
    const m = /^boundary (\S+) ns=([\d.]+) check=(-?\d+)/.exec(line);
    if (!m) continue;
    const prev = into[m[1]];
    if (prev && prev.check !== m[3]) throw new Error(`${m[1]}: check ${m[3]}, before ${prev.check}`);
    if (!prev || +m[2] < prev.ns) into[m[1]] = { ns: +m[2], check: m[3] };
  }
}
const mod = {}, aot = {};
for (let r = 0; r < runs; r++) {
  const w = spawnSync(process.execPath, [join(root, 'host', 'run.mjs'), wasm], { encoding: 'utf8' });
  if (w.status !== 0) { console.error(w.stdout, w.stderr); throw new Error('il2wasm\'s module failed'); }
  parse(w.stdout, mod);
  if (noAot) continue;
  const a = spawnSync(process.execPath, [join(src, 'naot', 'run.cjs'), aotDir], { encoding: 'utf8' });
  if (a.status !== 0) { console.error(a.stdout, a.stderr); throw new Error('the NativeAOT WebAssembly build failed to run'); }
  parse(a.stdout, aot);
}
console.log('case               NativeAOT ns  il2wasm ns   ratio');
for (const k of Object.keys(mod)) {
  const a = aot[k], w = mod[k];
  const same = !a || a.check === w.check ? '' : `   (check differs: ${a.check} vs ${w.check})`;
  console.log(`${k.padEnd(18)} ${(a ? a.ns.toFixed(2) : '-').padStart(12)} ${w.ns.toFixed(2).padStart(11)} ${(a ? (w.ns / a.ns).toFixed(2) + 'x' : '').padStart(7)}${same}`);
}
const json = opt('--json', null);
if (json) writeFileSync(json, JSON.stringify({ aot, il2wasm: mod }, null, 1));
