// A quick look at one module of tools/frames-threads.mjs's scenes, without NativeAOT's side: per scene the median,
// p99, p99.9 and worst frame, the wall time and the memory, lowest of the runs. Beside every scene with threads, spinN
// (N threads of arithmetic alone, N the scene's busy threads) and the target "worst <= spinN worst + 1 ms"
// (docs/design/SHIFT-3.md section 5); a scene of more busy threads than the machine has cores is skipped unless
// --oversubscribe. --no-spin leaves spinN out (a module without the spin scenes, or for speed).
//   node tools/frames-threads-quick.mjs <module.wasm> [--runs N] [--oversubscribe] [--no-spin] scene...
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { busy, cores, low, runScene, target } from './frames-threads/scenes.mjs';
const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
const wasm = args[0];
const ri = args.indexOf('--runs');
const runs = ri >= 0 ? +args[ri + 1] : 3;
const oversubscribe = args.includes('--oversubscribe'), withSpin = !args.includes('--no-spin');
const scenes = args.slice(1).filter((a, i, l) => !a.startsWith('--') && l[i - 1] !== '--runs');
const flags = ['--min-semi-space-size=32', '--max-semi-space-size=32'];
const ms = (ns) => (ns / 1e6).toFixed(3).padStart(8);
const show = (name, s) => console.log(`${name.padEnd(18)} median ${ms(s.median)}  p99 ${ms(s.p99)}  p99.9 ${ms(s.p999)}  worst ${ms(s.worst)}  wall ${(s.wall / 1e6).toFixed(0).padStart(6)} ms  ${(s.peak / 1048576).toFixed(1).padStart(6)} MB  check ${s.check}`);
const measure = (scene) => { let best = null; for (let i = 0; i < runs; i++) best = low(best, runScene(root, wasm, scene, flags)); return best; };
const spins = {};
for (const scene of scenes) {
  const n = busy(scene);
  if (n > cores && !oversubscribe) { console.log(`${scene.padEnd(18)} skipped: ${n} busy threads on ${cores} cores (--oversubscribe to run it)`); continue; }
  const s = measure(scene);
  show(scene, s);
  if (!withSpin || n === 0 || scene.startsWith('spin')) continue;
  const spin = spins[n] ??= measure('spin' + n);
  show(`  spin${n}`, spin);
  console.log(`${''.padEnd(18)} ${target(scene, s, spin).text}`);
}
