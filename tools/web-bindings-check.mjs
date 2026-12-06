// Web API bindings (docs/WEB-BINDINGS.md): tests/Packages/WebBindingProbe uses WebBindingLib, whose [WebMember] and
// [JSBody] P/Invokes the JavaScript binding backend binds through a generated web.glue.mjs. Node has no DOM, so the
// probe runs on host/run.mjs with a small fake web installed on globalThis first (WebBindingProbe/fake-web.mjs). The
// probe is compiled from its project file, as shipped and checked, and its output compared with the output the fake
// web defines. Also checked: the generated glue and the module's imports hold exactly the members the program
// reaches (a member never called is in neither), the glue is listed in il2wasm.hostimports, an unbindable member is a
// build warning at its call, an exception escaping a callback is reported as an export's, and two compiles give the
// same module and glue bytes. Then the page variant (built with --no-threads, run as on a browser page's main thread:
// host/run.mjs --no-block -- page): the promises, settled from the host's loop, and what awaits them goes on only after the
// settle export has returned (RunContinuationsAsynchronously, as .NET's interop). (No .NET oracle: under .NET the library
// "web" does not exist.)
//   node tools/web-bindings-check.mjs
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const cli = join(root, 'src', 'Il2Wasm.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2wasm.exe' : 'il2wasm');
const probe = join(root, 'tests', 'Packages', 'WebBindingProbe');
const expected = `document: #DOCUMENT
class: box, title: (null)
id: main, tag: DIV
hidden: True
constructed: P
children: 1
counter: 42
add: 42
mix: 4000096945.75
twice: 2199023255552
unsigned: 4000000001
ulong: number 18000000000000000000
not: True False
half: 2.5
mode: Auto Off
upper: HÉLLO WÖRLD
upper empty: []
describe: "a😀b" (4) null
orNull: (null) x
repeat: 15000 abc😀a True
length: 15000 70
sum: 256 0
fill: 0,7,7,7,0
total: 7
kind: Int16Array:3:-1,2,300
after growth: GROWN 18 1
dispatch: 1 clicks 1
after remove: 0 clicks 1
apply: 142
map: héllo/5 null
pick: True
makeChild: true SPAN
callThrowing: 0
identity: True False True False
still held: P
reused after Dispose: True
reused after finalizer: True
released handle: JSException True
error: TypeError: no such thing
not bindable: NotSupportedException
add3: 6
tagOf: DIV:x
other thread: InvalidOperationException True
main returns
`;
// the page variant: no thread, no callback that throws; the promises settle from the host's loop, and what awaits them
// goes on after the settle export has returned
const expectedPage = expected.replace('callThrowing: 0\n', '').replace('other thread: InvalidOperationException True\n', '') + `later: hi! after the settle: True
laterNumber: 40
laterElement: LI
tick
refused: RangeError: nope
`;
// the members the probe calls, by import field (entry/kind/plan): exactly these are bound
const fields = [
  'Bytes.fill/M/[iiv', 'Bytes.kind/M/{ss', 'Bytes.sum/M/{Ai', 'Bytes.total/M/[dd',
  'Calc.add/M/iii', 'Calc.apply/M/c1(ii)iiii', 'Calc.callThrowing/M/c5(i)ii', 'Calc.counter/G/i', 'Calc.counter/S/iv', 'Calc.half/M/ff',
  'Calc.makeChild/M/c4(s)hs', 'Calc.map/M/c2(s)sss', 'Calc.mix/M/iiiiufdd', 'Calc.mode/M/ii', 'Calc.not/M/bb', 'Calc.pick/M/c3(dj)bdjb',
  'Calc.twice/M/jj', 'Calc.ulongText/M/ks', 'Calc.unsigned/M/uu',
  'Document.createElement/m/hsh', 'Element.addEventListener/m/hsc0(h)vv', 'Element.appendChild/m/hhv', 'Element.childCount/g/hi',
  'Element.constructor/c/sh', 'Element.dispatch/m/hssi', 'Element.fail/m/hsv', 'Element.firstChild/g!/hh', 'Element.firstChild/g/hh',
  'Element.getAttribute/m/hss', 'Element.hidden/g/hb', 'Element.hidden/s/hbv', 'Element.id/g/hs', 'Element.id/s/hsv',
  'Element.isSameNode/m/hhb', 'Element.removeEventListener/m/hsc0(h)vv', 'Element.setAttribute/m/hssv', 'Element.tagName/g/hs',
  'JSHandle.release/r/hv', 'Text.describe/M/ss', 'Text.length/M/si', 'Text.orNull/M/ss', 'Text.repeat/M/sis', 'Text.upper/M/ss',
  'Timer.laterElement/M/sth', 'Timer.laterNumber/M/iti', 'Timer.later/M/sts', 'Timer.refuse/M/sts', 'Timer.tick/M/tv',
  'Timer.settled/G/b', 'globalThis.document/G/h', 'probe.add3/js/iiii/', 'probe.tagOf/js/hss/',
];
let bad = 0;
const fail = (what) => { console.error(what); bad++; };
const compile = (out, checked, page = false) => {
  const c = spawnSync(cli, [probe, '-o', out, ...(checked ? ['--checked'] : []), ...(page ? ['--no-threads'] : [])], { encoding: 'utf8' });
  if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
  return c.stderr;
};
for (const checked of [false, true]) {
  const mode = checked ? 'checked' : 'shipped';
  const out = join(root, 'tests', 'out', 'web-bindings', mode, 'probe.wasm');
  const stderr = compile(out, checked);
  // the member il2wasm cannot bind: a warning at the call's source line
  if (!/Program\.cs\(\d+,\d+\): warning IL2W1006: P\/Invoke \[WebBindingLib\]WebBindingLib\.Native\.TakesObject\(object\): il2wasm does not bind parameter 1/.test(stderr)) fail(`${mode}: no IL2W1006 warning:\n${stderr}`);
  const gluePath = join(dirname(out), 'web.glue.mjs');
  if (!existsSync(gluePath)) { fail(`${mode}: no web.glue.mjs beside the module`); continue; }
  const glue = readFileSync(gluePath, 'utf8');
  const mod = new WebAssembly.Module(readFileSync(out));
  const section = (n) => WebAssembly.Module.customSections(mod, n).map((b) => new TextDecoder().decode(b));
  if (section('il2wasm.hostimports').join() !== 'web.glue\tweb.glue.mjs\n') fail(`${mode}: il2wasm.hostimports: ${JSON.stringify(section('il2wasm.hostimports'))}`);
  // exactly the reached members: in the module's imports and in the glue's functions
  const imported = WebAssembly.Module.imports(mod).filter((i) => i.module === 'web.glue').map((i) => i.name).sort();
  const want = [...fields].sort();
  const norm = (f) => f.replace(/\/[0-9a-f]{8}$/, '/'); // (a JSBody's field ends in a hash of its body)
  if (JSON.stringify(imported.map(norm)) !== JSON.stringify(want)) fail(`${mode}: the module's web.glue imports:\n  got  ${imported.join(' ')}\n  want ${want.join(' ')}`);
  const glueFns = (await import(pathToFileURL(gluePath).href + `?${mode}`)).default({ memory: new WebAssembly.Memory({ initial: 1 }), exports: () => null });
  if (JSON.stringify(Object.keys(glueFns).sort()) !== JSON.stringify(imported)) fail(`${mode}: the glue's functions are not the module's imports: ${Object.keys(glueFns).join(' ')}`);
  if (glue.includes('neverCalled') || imported.some((f) => f.includes('neverCalled'))) fail(`${mode}: a member never called was bound`);
  const r = spawnSync(process.execPath, ['--import', pathToFileURL(join(probe, 'fake-web.mjs')).href, join(root, 'host', 'run.mjs'), out], { encoding: 'utf8' });
  const got = r.stdout.replace(/\r\n/g, '\n');
  // (the exception that escapes the callback is reported, as an export's is: SPEC 6.2; the host's exit code says so)
  const reported = /^Unhandled exception\. System\.InvalidOperationException: from the callback\n/.test(r.stderr.replace(/\r\n/g, '\n'));
  if (!reported) fail(`${mode}: the callback's exception was not reported:\n${r.stderr}`);
  const ok = r.status === 3 && got === expected && reported;
  console.log(`${mode}: ${ok ? 'pass' : 'FAIL'}`);
  if (!ok) { bad++; console.log(`exit ${r.status}\n${got}\n${r.stderr}`); }
}
// the page variant (a browser page's main thread, emulated: --no-threads, host/run.mjs --no-block): promises
for (const checked of [false, true]) {
  const mode = checked ? 'page-checked' : 'page';
  const out = join(root, 'tests', 'out', 'web-bindings', mode, 'probe.wasm');
  compile(out, checked, true);
  const mod = new WebAssembly.Module(readFileSync(out));
  const imported = WebAssembly.Module.imports(mod).filter((i) => i.module === 'web.glue').map((i) => i.name.replace(/\/[0-9a-f]{8}$/, '/')).sort();
  if (JSON.stringify(imported) !== JSON.stringify([...fields].sort())) fail(`${mode}: the module's web.glue imports: ${imported.join(' ')}`);
  const r = spawnSync(process.execPath, ['--import', pathToFileURL(join(probe, 'fake-web.mjs')).href, join(root, 'host', 'run.mjs'), out, '--no-block', '--', 'page'], { encoding: 'utf8' });
  const got = r.stdout.replace(/\r\n/g, '\n');
  const ok = r.status === 0 && got === expectedPage && r.stderr === '';
  console.log(`${mode}: ${ok ? 'pass' : 'FAIL'}`);
  if (!ok) { bad++; console.log(`exit ${r.status}\n${got}\n${r.stderr}`); }
}
// determinism (SPEC 7): a second compile gives the same module and glue
{
  const a = join(root, 'tests', 'out', 'web-bindings', 'shipped', 'probe.wasm');
  const b = join(root, 'tests', 'out', 'web-bindings', 'again', 'probe.wasm');
  compile(b, false);
  if (!readFileSync(a).equals(readFileSync(b))) fail('determinism: the module differs between two compiles');
  if (!readFileSync(join(dirname(a), 'web.glue.mjs')).equals(readFileSync(join(dirname(b), 'web.glue.mjs')))) fail('determinism: web.glue.mjs differs between two compiles');
  console.log(`determinism: ${bad ? 'see above' : 'pass'}`);
}
process.exit(bad ? 1 : 0);
