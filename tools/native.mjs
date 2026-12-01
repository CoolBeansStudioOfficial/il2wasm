// Native libraries as WebAssembly side modules, built with Emscripten's clang and il2wasm's small C library (native/libc):
//   node tools/native.mjs libc          the libc probe: tests/Packages/LibcProbe, a P/Invoke into libcprobe.wasm
// Everything is written under tests/out/native. Environment: EMSDK (default C:/tools/emsdk), IL2WASM_FRAMEWORK.
import { copyFileSync, existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { root, sideModule, hasClang } from './native-build.mjs';

const out = join(root, 'tests', 'out', 'native');
const env = { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_ROLL_FORWARD: process.env.DOTNET_ROLL_FORWARD ?? 'Major', MSBUILDDISABLENODEREUSE: '1' };
function must(cmd, args) {
  const r = spawnSync(cmd, args, { encoding: 'utf8', env, timeout: 900_000, maxBuffer: 1 << 28 });
  if (r.error) throw r.error;
  if (r.status !== 0) { console.error(`native: ${cmd} ${args.join(' ')} failed (${r.status})\n${r.stdout}\n${r.stderr}`); process.exit(1); }
  return r;
}
function framework() {
  for (const d of [process.env.IL2WASM_FRAMEWORK, join(root, 'artifacts', 'framework'), join(root, '..', '..', '..', 'artifacts', 'framework')])
    if (d && existsSync(join(d, 'System.Private.CoreLib.dll'))) return d;
  throw new Error('no framework: node tools/build-corelib.mjs, or set IL2WASM_FRAMEWORK');
}
const cli = () => ['Release', 'Debug'].map((c) => join(root, 'src', 'Il2Wasm.IL.Cli', 'bin', c, 'net11.0', process.platform === 'win32' ? 'il2wasm-il.exe' : 'il2wasm-il')).find(existsSync)
  ?? (() => { throw new Error('no il2wasm-il: dotnet build src/Il2Wasm.IL.Cli -c Release'); })();
const lines = (t) => t.replaceAll('\r\n', '\n');

/** A probe project with a native library: the library built, copied beside the project's assembly, the project compiled and run. */
function probe(project, libName, sources, checked) {
  const dir = join(root, 'tests', 'Packages', project);
  const wasm = join(out, libName + '.wasm');
  console.log(`${libName}.wasm: ${sideModule({ out: wasm, sources: sources.map((s) => join(dir, s)) })} bytes`);
  must('dotnet', ['build', dir, '-c', 'Release', '-nologo', '-v', 'q']);
  const asmDir = join(dir, 'bin', 'Release', 'net8.0');
  copyFileSync(wasm, join(asmDir, libName + '.wasm'));
  const run = join(out, 'run-' + project + (checked ? '-checked' : ''));
  mkdirSync(run, { recursive: true });
  const module = join(run, 'probe.wasm');
  const c = spawnSync(cli(), [dir, '--no-build', '-o', module, '--framework', framework(), ...(checked ? ['--checked'] : [])], { encoding: 'utf8', env, maxBuffer: 1 << 28 });
  for (const l of (c.stderr ?? '').split('\n').filter((x) => x.startsWith('warning:'))) console.log('  ' + l);
  if (c.status !== 0) { console.log(`il2wasm-il failed (${c.status})\n${c.stderr}`); return false; }
  const r = spawnSync('node', [join(root, 'host', 'run.mjs'), module], { encoding: 'utf8', env, timeout: 120_000 });
  const got = lines(r.stdout ?? '');
  writeFileSync(join(run, 'output.txt'), got);
  const want = lines(readFileSync(join(dir, 'expected.txt'), 'utf8'));
  const same = got === want && r.status === 0;
  console.log(`${project}${checked ? ' checked' : ''}: ${readFileSync(module).length} bytes; output ${same ? 'equals' : 'DIFFERS from'} expected.txt`);
  if (!same) { console.log(got); console.log((r.stderr ?? '').split('\n').slice(0, 15).join('\n')); }
  return same;
}

/** libbrotli over il2wasm's C library, as the one libSystem.IO.Compression.Native.wasm the Brotli library imports from
 * (its entry points are libbrotli's own: BrotliEncoderCreateInstance and the rest). `root` holds dotnet/runtime's
 * src/native/external/brotli. */
function brotli(root, wasm) {
  const c = join(root, 'src', 'native', 'external', 'brotli', 'c');
  const sources = ['common', 'dec', 'enc'].flatMap((d) => readdirSync(join(c, d)).filter((f) => f.endsWith('.c')).sort().map((f) => join(c, d, f)));
  return sideModule({ out: wasm, sources, includes: [join(c, 'include')], defines: ['BROTLI_SHARED_COMPILATION', 'NDEBUG'], flags: ['-Wno-unused-command-line-argument'] });
}

mkdirSync(out, { recursive: true });
const what = process.argv[2] ?? 'libc';
let ok = true;
if (what === 'framework') {
  // node tools/native.mjs framework <framework dir> <runtime sources root>: tools/BuildCoreLib's step (Native.cs)
  if (!hasClang()) { console.error('native: no Emscripten clang (EMSDK)'); process.exit(3); }
  const wasm = join(process.argv[3], 'libSystem.IO.Compression.Native.wasm');
  console.log(`libSystem.IO.Compression.Native.wasm: libbrotli, ${brotli(process.argv[4], wasm)} bytes`);
  process.exit(0);
}
if (what === 'brotli') {
  // node tools/native.mjs brotli [runtime sources root]: the library alone
  const root = process.argv[3] ?? join(process.env.IL2WASM_CACHE ?? join(process.env.LOCALAPPDATA ?? join(homedir(), '.cache'), 'il2wasm'), 'runtime-v11.0.0-extra');
  console.log(`${brotli(root, join(out, 'libSystem.IO.Compression.Native.wasm'))} bytes`);
  process.exit(0);
}
if (what === 'libc') ok = probe('LibcProbe', 'libcprobe', ['libcprobe.c'], false) & probe('LibcProbe', 'libcprobe', ['libcprobe.c'], true);
else { console.error('node tools/native.mjs libc'); process.exit(2); }
process.exit(ok ? 0 : 1);
