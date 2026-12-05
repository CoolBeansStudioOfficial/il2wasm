// The module's sourceMappingURL custom section is what browsers read to find the source map (DevTools, VS Code's
// js-debug): its payload must be a string as the WebAssembly tool conventions write one, its UTF-8 length (LEB128) then
// the bytes. Without the length Chromium ignored the section (docs/design/SHIFT-7.md 1.2). This check compiles a small
// program with --source-map-url and reads the section back; without --source-map-url the module has no such section.
//
// usage: node tools/sourcemap-section-check.mjs   (needs the Release build of src/Il2Wasm.Cli and artifacts/framework)
import { execFileSync } from 'node:child_process';
import { mkdtempSync, writeFileSync, readFileSync, existsSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = join(dirname(fileURLToPath(import.meta.url)), '..');
const cli = join(repo, 'src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll');
const framework = process.env.IL2WASM_FRAMEWORK ?? join(repo, 'artifacts/framework');
if (!existsSync(cli)) { console.error(`no compiler at ${cli}: dotnet build il2wasm.sln -c Release`); process.exit(2); }

const dir = mkdtempSync(join(tmpdir(), 'il2wasm-smap-'));
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'pass' : 'FAIL'}  ${what}`); if (!ok) failed++; };
try {
  writeFileSync(join(dir, 'Smap.csproj'), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>`);
  writeFileSync(join(dir, 'Program.cs'), 'System.Console.WriteLine("map");\n');
  const compile = (out, extra) => execFileSync('dotnet', [cli, dir, '-o', join(dir, out), '--framework', framework, ...extra], { cwd: dir, stdio: ['ignore', 'pipe', 'inherit'] });
  // a URL past 127 bytes, so the length takes two LEB128 bytes; and a non-ASCII character, so bytes and characters differ
  const url = 'https://example.test/' + 'maps/'.repeat(24) + 'Smáp.wasm.map';
  compile('a.wasm', ['--source-map-url', url]);
  const module = new WebAssembly.Module(readFileSync(join(dir, 'a.wasm')));
  const sections = WebAssembly.Module.customSections(module, 'sourceMappingURL');
  check(sections.length === 1, 'one sourceMappingURL section');
  if (sections.length === 1) {
    const b = new Uint8Array(sections[0]);
    let len = 0, shift = 0, i = 0, x;
    do { x = b[i++]; len += (x & 0x7f) * 2 ** shift; shift += 7; } while (x & 0x80);
    const expected = new TextEncoder().encode(url);
    check(len === expected.length && i + len === b.length, `payload is a length-prefixed string (length ${len}, ${i} LEB bytes, section ${b.length} bytes)`);
    check(new TextDecoder().decode(b.subarray(i)) === url, 'the string is the URL given');
  }
  check(existsSync(join(dir, 'a.wasm.map')), 'the map is written beside the module');
  compile('b.wasm', []);
  check(WebAssembly.Module.customSections(new WebAssembly.Module(readFileSync(join(dir, 'b.wasm'))), 'sourceMappingURL').length === 0, 'no section without --source-map-url');
} finally {
  rmSync(dir, { recursive: true, force: true });
}
console.log(failed ? `${failed} failed` : 'all passed');
process.exit(failed ? 1 : 0);
