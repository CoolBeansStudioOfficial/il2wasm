// Builds a native library as a WebAssembly side module (docs/PACKAGES.md section 2) with Emscripten's clang from
// EMSDK (default C:/tools/emsdk) and il2wasm's small C library (native/libc), the one a library such as libbrotli or
// libzstd links. Used by tools/native.mjs; usable on its own:
//   import { sideModule } from './native-build.mjs';
//   sideModule({ out: 'x.wasm', sources: ['x.c'], includes: ['inc'], defines: ['NDEBUG'] });
import { existsSync, mkdirSync, statSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const emsdk = process.env.EMSDK ?? 'C:/tools/emsdk';
const bin = join(emsdk, 'upstream', 'bin');
const exe = (n) => join(bin, process.platform === 'win32' ? n + '.exe' : n);
export const hasClang = () => existsSync(exe('clang'));
export const libc = join(root, 'native', 'libc');

/** Compiles `sources` and il2wasm's libc into one side module at `out`; exports every non-hidden symbol
 * (the libraries mark their entry points visible; -fvisibility=hidden keeps the rest private). */
export function sideModule({ out, sources, includes = [], defines = [], flags = [] }) {
  if (!existsSync(exe('clang'))) throw new Error(`no clang at ${exe('clang')}: install Emscripten (EMSDK=${emsdk})`);
  mkdirSync(dirname(out), { recursive: true });
  const args = ['--target=wasm32', '-O2', '-fPIC', '-ffreestanding', '-nostdlib', '-matomics', '-mbulk-memory', '-fvisibility=hidden',
    '-isystem', join(libc, 'include'), ...includes.flatMap((i) => ['-I', i]), ...defines.map((d) => '-D' + d), ...flags,
    '-Wl,-shared', '-Wl,--shared-memory', '-Wl,--no-entry', '-Wl,--export-dynamic',
    '-o', out, ...sources, join(libc, 'libc.c'), join(libc, 'libm.c')];
  const r = spawnSync(exe('clang'), args, { encoding: 'utf8', maxBuffer: 1 << 28 });
  if (r.status !== 0) throw new Error(`clang failed (${r.status})\n${r.stdout}\n${r.stderr}`);
  if (r.stderr) process.stderr.write(r.stderr);
  return statSync(out).size;
}
