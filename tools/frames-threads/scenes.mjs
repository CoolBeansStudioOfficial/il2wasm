// What tools/frames-threads.mjs, tools/frames-threads-quick.mjs and tools/threads-ab.mjs share about the threads scenes:
// how many threads a scene keeps busy, the machine's baseline for it (spinN), the cap at the machine's cores and the
// frame target of shift 3 (docs/design/SHIFT-3.md section 5): for N <= cores, every scene's worst frame <= spinN's
// worst + 1 ms; for N > cores, reported, not a target.
import { spawnSync } from 'node:child_process';
import { availableParallelism } from 'node:os';
import { join } from 'node:path';

export const cores = availableParallelism();

/** The number of threads a scene keeps busy: N for pchurnN, ptreeN, sharedN, lockN, spinN; N + 1 for handoffN (N
 *  workers spin on the queue while the main thread helps); 1 for idle_<scene> (its worker waits); 0 for a scene of
 *  the program without threads. */
export function busy(scene) {
  const m = /^([a-z_]+?)(\d+)$/.exec(scene);
  if (!m) return scene.startsWith('idle_') || scene.startsWith('aidle_') ? 1 : 0;
  const n = +m[2];
  if (n === 0) return 0;
  return m[1] === 'handoff' ? n + 1 : n;
}

/** The scenes of each group of the program with threads, capped at the machine's cores unless oversubscribe. */
export function groupScenes(group, oversubscribe) {
  const all = {
    private: ['pchurn', 'ptree'].flatMap((k) => [1, 2, 4, 8].map((n) => k + n)),
    shared: [1, 2, 4, 8].map((n) => 'shared' + n),
    handoff: [1, 3, 7].map((n) => 'handoff' + n),
    lock: [1, 2, 4, 8].map((n) => 'lock' + n),
  }[group] ?? [];
  return all.filter((s) => oversubscribe || busy(s) <= cores);
}

/** The scene of the program without threads that does the same work (pchurn4 -> pchurn0). */
export const baseOf = (scene) => scene.replace(/\d+$/, '0');

/** The statistics of one run's output: median, p99, p99.9 and worst frame (ns), the wall time (ns), the checksum. */
export function stats(text, memory = 0) {
  const m = /^frames (\S+) (.*)$/m.exec(text);
  if (!m) return null;
  const t = m[2].split(',').map(Number).sort((a, b) => a - b);
  const q = (p) => t[Math.min(t.length - 1, Math.floor(p * t.length))];
  return { median: q(0.5), p99: q(0.99), p999: q(0.999), worst: t[t.length - 1], wall: +(/^wall \S+ (-?\d+)/m.exec(text)?.[1] ?? NaN), peak: memory, check: /^check \S+ (-?\d+)/m.exec(text)?.[1] };
}

/** The lowest of each statistic over runs (a: the running result or null). */
export function low(a, b) {
  if (!a) return { ...b };
  for (const k of ['median', 'p99', 'p999', 'worst', 'wall', 'peak']) if (!(a[k] <= b[k])) a[k] = b[k];
  return a;
}

// (spinN runs with V8's optimizing tier from the start: its frame is a tight loop, and whether the engine's tier-up of
// it lands during the warm-up varies with N, so spin1 measured 0.99 ms and spin4 0.50 ms a frame by default, and every
// spinN 0.50 ms with --no-liftoff; the scenes with real work show no such difference and run as they are)
export const spinFlags = ['--no-liftoff'];

/** One run of a scene by a host (the checkout whose host/run.mjs runs it). Throws with the output on failure. */
export function runScene(hostRoot, module, scene, nodeFlags = []) {
  const flags = scene.startsWith('spin') ? [...nodeFlags, ...spinFlags] : nodeFlags;
  const w = spawnSync(process.execPath, [...flags, join(hostRoot, 'host', 'run.mjs'), module, scene], { encoding: 'utf8', env: { ...process.env, IL2WASM_PRINT_MEMORY: '1' }, maxBuffer: 1 << 27 });
  const s = w.status === 0 && stats(w.stdout, +(/memory: (\d+) pages/.exec(w.stderr)?.[1] ?? 0) * 65536);
  if (!s) { console.error(w.stdout.slice(-1000), w.stderr.slice(-3000)); throw new Error(`${module} failed on ${scene}`); }
  return s;
}

/** The target line of a scene against the machine's spinN (N its busy threads): "worst <= spinN worst + 1 ms". */
export function target(scene, s, spin) {
  const n = busy(scene);
  if (!spin) return { ok: null, text: `no spin${n} to compare with` };
  const limit = spin.worst + 1e6, ok = s.worst <= limit;
  const text = `target worst <= spin${n} worst + 1 ms: ${(s.worst / 1e6).toFixed(3)} ${ok ? '<=' : '>'} ${(spin.worst / 1e6).toFixed(3)} + 1`;
  if (n > cores) return { ok: null, text: `${text} (${n} threads on ${cores} cores: reported, not a target)` };
  return { ok, text: `${text}: ${ok ? 'ok' : 'MISSED'}` };
}
