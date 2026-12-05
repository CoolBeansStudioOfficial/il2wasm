// NetWasm's test suite run against il2wasm, with .NET as the oracle (SPEC 13).
//
// NetWasm's main compiler suite (tests/NetWasm.Compiler.Tests) is under the NetWasm Community License, so none of it is
// ever copied into this repository: this harness fetches a pinned NetWasm commit into a cache outside the repository,
// extracts each differential case there into a standalone net11.0 console project (tools/netwasm-suite/Extract: the
// case's sources, unchanged, and a generated Main that calls its entry point over its inputs and prints every
// observation), runs each project under .NET to record the expected output (never NetWasm's stored expectations), then
// compiles the same project's IL with il2wasm and runs the module under host/run.mjs, comparing byte for byte, checked
// and as shipped, optionally under load. The open-source programs of eng/open-source-suts (MIT) are read from the same
// checkout.
//
//   node tools/netwasm-suite.mjs <command> [options]
// commands:
//   fetch      clone the pinned commit into the cache (git; nothing is written into this repository)
//   extract    turn the checkout's cases into projects in the work directory
//   setup      assemble the oracle's .NET runtime (win-x86 by default: wasm32 semantics, the owner's decision)
//   build      dotnet build every case (Release, the oracle's runtime identifier)
//   oracle     run each built case under .NET --runs times (default 3); record the expected output and flag the
//              cases whose output differs between runs (unstable)
//   run        compile each case with il2wasm (--compile) and run the module (--run); compare with the oracle
//   report     print the totals and failures from the last run; write report.json
//   all        fetch, extract, setup, build, oracle, run (if a compiler is given), report
//   merge-oracle --from <oracle dir> --as <name>   take another machine's oracle records (the netwasm-oracle
//                workflow's linux-x64 run, downloaded) as one more .NET answer: recorded under <name> where it differs
// options:
//   --cache <dir>       default %LOCALAPPDATA%/il2wasm/netwasm (or $IL2WASM_NETWASM_CACHE)
//   --commit <sha>      default the pinned commit below
//   --checkout <dir>    use an existing checkout of that commit instead of fetching
//   --filter <regex>    only the cases whose id matches
//   --shard <i>/<n>     only every n-th case from the i-th (a CI shard)
//   --par <n>           processes at once (builds, oracle runs, module runs); default half the cores
//   --runs <n>          oracle runs per case (default 3)
//   --rid <rid>         the oracle's runtime identifier (default win-x86; win-x64 to compare 64-bit .NET; linux-x64 on
//                       Linux, where the machine's own dotnet runs the cases)
//   --timeout <s>       per process (default 120)
//   --compile-timeout <s>  per il2wasm compile (default 600; the largest library cases take ~7 min on a desk, longer on a 4-core runner)
//   --compile "<cmd>"   il2wasm's compile step ($IL2WASM_COMPILE), with {dll} {project} {casedir} {out} {mode} {stress} {checked}
//                       ("dotnet-standin": no compiler, the .NET build stands in for the module, to prove the plumbing)
//   --run "<cmd>"       how a module runs (default "node host/run.mjs {out}")
//   --modes <list>      checked,shipped (default both)
//   --repeat <n>        run each module n times at once, every run must match (under load; default 1)
//   --force             redo oracle runs and compiles that already have results
//   --oracle-here       allow .NET runs of the cases on this machine (the oracle, and the dotnet-standin): on a machine
//                       set aside for it, or the netwasm-oracle workflow on GitHub Actions. Some cases call Debugger.Launch/Break, which opens the JIT
//                       debugger's dialog on a desk with Visual Studio; without the flag those steps are refused
import { spawn, execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync, readdirSync, cpSync, rmSync, statSync } from 'node:fs';
import { cpus, homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const PINNED = 'd0cecda45cc8b8bc82862af7a57e26da5f81bd00';
const REPO = 'https://github.com/zion-sati/NetWasm';
const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const argv = process.argv.slice(2);
const command = argv[0] ?? 'all';
const opt = (name, dflt) => { const i = argv.indexOf(name); return i >= 0 && i + 1 < argv.length ? argv[i + 1] : dflt; };
const flag = (name) => argv.includes(name);

const commit = opt('--commit', PINNED);
const cache = resolve(opt('--cache', process.env.IL2WASM_NETWASM_CACHE ?? join(process.env.LOCALAPPDATA ?? join(homedir(), '.cache'), 'il2wasm', 'netwasm')));
const checkout = resolve(opt('--checkout', join(cache, `checkout-${commit.slice(0, 12)}`)));
const work = join(cache, `work-${commit.slice(0, 12)}`);
const par = +opt('--par', Math.max(1, Math.floor(cpus().length / 2)));
const runs = +opt('--runs', 3);
const rid = opt('--rid', 'win-x86');
const timeoutMs = +opt('--timeout', 120) * 1000;
const compileTimeoutMs = +opt('--compile-timeout', 600) * 1000;
const filter = opt('--filter') ? new RegExp(opt('--filter')) : null;
const compileCmd = opt('--compile', process.env.IL2WASM_COMPILE);
// (the runner by its absolute path: a module runs in its case's directory, binDir, where host/run.mjs is not)
const runCmd = opt('--run', `node ${join(root, 'host', 'run.mjs').split('\\').join('/')} {out}`);
const modes = opt('--modes', 'checked,shipped').split(',');
const repeat = +opt('--repeat', 1);
const force = flag('--force');
const config = 'Release';

if (resolve(cache).toLowerCase().startsWith(root.toLowerCase())) {
  console.error(`the cache (${cache}) must be outside the repository: NetWasm's Community-licensed tests are never kept in it`);
  process.exit(2);
}

// ---- processes ----

function run(cmd, args, opts = {}) {
  // (a spawn whose stdio pipe fails to connect (ENOTCONN, seen on Windows under load) is made again, up to 3 times)
  return (async () => {
    let r;
    for (let attempt = 0; attempt < 3; attempt++) {
      r = await runOnce(cmd, args, opts);
      if (!r.pipeError) return r;
    }
    return r;
  })();
}

function runOnce(cmd, args, { cwd, env, timeout = timeoutMs, input } = {}) {
  return new Promise((done) => {
    const t0 = Date.now();
    if (process.env.NW_TRACE) console.error('spawn', cmd, args.join(' ').slice(0, 200), 'cwd', cwd);
    const e = { ...process.env, ...env };
    for (const k of Object.keys(e)) if (e[k] === undefined) delete e[k];   // undefined in env: unset it
    const p = spawn(cmd, args, { cwd, env: e, windowsHide: true });
    const out = [], err = [];
    let timedOut = false, pipeError = false;
    const timer = setTimeout(() => { timedOut = true; killTree(p.pid); }, timeout);
    const onPipe = (e) => { if (e?.code === 'ENOTCONN') { pipeError = true; try { killTree(p.pid); } catch { } } };
    p.stdout.on('error', onPipe); p.stderr.on('error', onPipe); p.stdin.on('error', onPipe);
    p.stdout.on('data', (d) => out.push(d));
    p.stderr.on('data', (d) => err.push(d));
    if (input !== undefined) p.stdin.end(input); else p.stdin.end();
    p.on('error', (e) => { clearTimeout(timer); done({ code: -1, stdout: '', stderr: String(e), ms: Date.now() - t0, timedOut }); });
    p.on('close', (code) => { clearTimeout(timer); done({ code, stdout: Buffer.concat(out).toString('latin1'), stderr: Buffer.concat(err).toString('utf8'), ms: Date.now() - t0, timedOut, pipeError }); });
  });
}

function killTree(pid) {
  try {
    if (process.platform === 'win32') execFileSync('taskkill', ['/pid', String(pid), '/t', '/f'], { stdio: 'ignore' });
    else process.kill(-pid, 'SIGKILL');
  } catch { }
}

async function pool(items, n, fn) {
  let next = 0, doneCount = 0;
  const t0 = Date.now();
  const worker = async () => {
    while (next < items.length) {
      const i = next++;
      await fn(items[i], i);
      doneCount++;
      if (process.stdout.isTTY && (doneCount % 10 === 0 || doneCount === items.length))
        process.stdout.write(`\r  ${doneCount}/${items.length} (${((Date.now() - t0) / 1000).toFixed(0)} s)   `);
    }
  };
  await Promise.all(Array.from({ length: Math.min(n, items.length) }, worker));
  if (process.stdout.isTTY) process.stdout.write('\n');
}

// Splits a command template into words (double quotes group) and fills its placeholders.
function template(cmd, vars) {
  const words = cmd.match(/"[^"]*"|\S+/g) ?? [];
  return words.map((w) => w.replace(/^"|"$/g, '').replace(/\{(\w+)\}/g, (_, k) => vars[k] ?? '')).filter((w) => w !== '');
}

const readJson = (p, dflt) => existsSync(p) ? JSON.parse(readFileSync(p, 'utf8')) : dflt;
const writeJson = (p, v) => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, JSON.stringify(v, null, 1)); };

// ---- fetch ----

async function fetchCheckout() {
  if (existsSync(join(checkout, 'tests', 'NetWasm.Compiler.Tests'))) {
    const head = await run('git', ['-C', checkout, 'rev-parse', 'HEAD']);
    if (head.stdout.trim() === commit || opt('--checkout')) { console.log(`checkout: ${checkout} (${head.stdout.trim().slice(0, 12)})`); return; }
  }
  console.log(`fetching ${REPO} ${commit} into ${checkout}`);
  mkdirSync(checkout, { recursive: true });
  for (const a of [['init', '-q'], ['remote', 'add', 'origin', REPO], ['fetch', '-q', '--depth', '1', 'origin', commit], ['checkout', '-q', 'FETCH_HEAD']]) {
    const r = await run('git', ['-C', checkout, ...a], { timeout: 600_000 });
    if (r.code !== 0 && !(a[0] === 'remote' && /exists/.test(r.stderr))) { console.error(`git ${a.join(' ')}: ${r.stderr}`); process.exit(1); }
  }
}

// ---- extract ----

async function extract() {
  const proj = join(root, 'tools', 'netwasm-suite', 'Extract');
  const b = await run('dotnet', ['build', proj, '-c', 'Release', '-v', 'q', '-nologo'], { timeout: 600_000 });
  if (b.code !== 0) { console.error(b.stdout + b.stderr); process.exit(1); }
  mkdirSync(work, { recursive: true });
  const r = await run('dotnet', [join(proj, 'bin', 'Release', 'net11.0', 'Extract.dll'), '--checkout', checkout, '--work', work, '--commit', commit, '--shim', join(root, 'tools', 'netwasm-suite', 'Shim', 'TUnitShim.cs')], { timeout: 600_000 });
  process.stdout.write(r.stdout);
  if (r.code !== 0) { console.error(r.stderr); process.exit(1); }
  // the build settings every case shares (the same for the .NET run and il2wasm's: one IL)
  writeFileSync(join(work, 'Directory.Build.props'), `<Project>
  <!-- generated by il2wasm's tools/netwasm-suite.mjs: the settings every case project shares -->
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <LangVersion>preview</LangVersion>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <InvariantGlobalization>true</InvariantGlobalization>
    <UseSystemResourceKeys>false</UseSystemResourceKeys>
    <Deterministic>true</Deterministic>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    <WarningLevel>0</WarningLevel>
    <NoWarn>$(NoWarn);CS8981;CS0618;CS0612;CS1998;CS8500;SYSLIB0050;SYSLIB0011;SYSLIB5005</NoWarn>
    <RuntimeIdentifier Condition="'$(Il2WasmRid)' != ''">$(Il2WasmRid)</RuntimeIdentifier>
    <SelfContained>false</SelfContained>
    <SatelliteResourceLanguages>en</SatelliteResourceLanguages>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
    <EnableNETAnalyzers>false</EnableNETAnalyzers>
  </PropertyGroup>
</Project>
`);
  writeFileSync(join(work, 'Directory.Build.targets'), '<Project />\n');
  writeFileSync(join(work, 'Directory.Packages.props'), '<Project />\n');
}

function loadCases() {
  const all = readJson(join(work, 'cases.json'), null);
  if (!all) { console.error(`no ${join(work, 'cases.json')}: run extract first`); process.exit(1); }
  const [si, sn] = (opt('--shard', '0/1')).split('/').map(Number);
  return all.filter((c, i) => (!filter || filter.test(c.id) || c.aliases.some((a) => filter.test(a))) && i % sn === si);
}

// ---- setup: the oracle's runtime ----

// Every .NET run of a case goes through tools/netwasm-suite/Launcher, which turns Windows' fault dialogs off for it
// (SetErrorMode, inherited): a crash (FailFast, a stack overflow, an access violation) ends the process with its exit
// code, recorded as the observation, and shows nothing on the desk.
const launcherProj = join(root, 'tools', 'netwasm-suite', 'Launcher');
const launcherDll = join(launcherProj, 'bin', 'Release', 'net11.0', 'launch.dll');
async function buildLauncher() {
  const b = await run('dotnet', ['build', launcherProj, '-c', 'Release', '-v', 'q', '-nologo'], { timeout: 600_000 });
  if (b.code !== 0 || !existsSync(launcherDll)) { console.error(b.stdout + b.stderr); process.exit(1); }
}
const runDotnet = (exe, o) => run('dotnet', [launcherDll, exe], o);

// A .NET root for the oracle's runtime identifier, assembled from the runtime pack NuGet restores (no machine-wide
// install): host/fxr/<v>/hostfxr.dll and shared/Microsoft.NETCore.App/<v>/. The case's apphost finds it through
// DOTNET_ROOT_<ARCH>.
const dotnetRoot = join(cache, `dotnet-${rid}`);
// (on Linux the machine's own dotnet is the oracle's runtime: no runtime pack to assemble, no root to point at)
const systemDotnet = rid.startsWith('linux') || flag('--system-dotnet');
async function setup() {
  await buildLauncher();
  if (!systemDotnet && !existsSync(join(dotnetRoot, 'host', 'fxr'))) await assembleRuntime();
  // the check: a framework-dependent program, built and run as the cases are, says which runtime it ran on
  const checkFile = join(dotnetRoot, 'check.txt');
  if (!existsSync(checkFile)) {
    const dir = join(cache, `runtime-check-${rid}`);
    mkdirSync(dir, { recursive: true });
    writeFileSync(join(dir, 'check.csproj'), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><RuntimeIdentifier>${rid}</RuntimeIdentifier><SelfContained>false</SelfContained><AssemblyName>check</AssemblyName></PropertyGroup></Project>\n`);
    writeFileSync(join(dir, 'Check.cs'), 'System.Console.WriteLine(".NET " + System.Environment.Version + ", " + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture + ", IntPtr.Size " + System.IntPtr.Size + ", from " + System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location));\n');
    const b = await run('dotnet', ['build', dir, '-c', config, '-v', 'q', '-nologo'], { timeout: 600_000 });
    if (b.code !== 0) { console.error(b.stdout + b.stderr); process.exit(1); }
    const r = await runDotnet(join(dir, 'bin', config, 'net11.0', rid, process.platform === 'win32' ? 'check.exe' : 'check'), { env: oracleEnv() });
    if (r.code !== 0) { console.error(`the oracle's runtime does not start: ${r.stdout}${r.stderr}`); process.exit(1); }
    mkdirSync(dotnetRoot, { recursive: true }); // (the machine's own dotnet: no runtime assembled there)
    writeFileSync(checkFile, r.stdout);
  }
  console.log(`oracle runtime: ${readFileSync(checkFile, 'utf8').trim()}`);
}

async function assembleRuntime() {
  const probe = join(cache, `runtime-probe-${rid}`);
  mkdirSync(probe, { recursive: true });
  writeFileSync(join(probe, 'probe.csproj'), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><RuntimeIdentifier>${rid}</RuntimeIdentifier><SelfContained>true</SelfContained></PropertyGroup></Project>\n`);
  writeFileSync(join(probe, 'Probe.cs'), 'System.Console.WriteLine(System.Environment.Version + " " + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture + " " + System.IntPtr.Size);\n');
  const r = await run('dotnet', ['restore', probe, '-nologo'], { timeout: 600_000 });
  if (r.code !== 0) { console.error(r.stdout + r.stderr); process.exit(1); }
  const assets = readJson(join(probe, 'obj', 'project.assets.json'));
  const folder = Object.keys(assets.packageFolders)[0];
  // (a runtime pack is a download dependency of the project, not a library of it)
  const name = `microsoft.netcore.app.runtime.${rid}`;
  const dep = Object.values(assets.project.frameworks)[0].downloadDependencies.find((d) => d.name.toLowerCase() === name);
  if (!dep) { console.error(`no Microsoft.NETCore.App.Runtime.${rid} in the restore`); process.exit(1); }
  const version = /\[([^,\]]+)/.exec(dep.version)[1].trim();
  const pack = join(folder, name, version, 'runtimes', rid);
  const fx = readdirSync(join(pack, 'lib'))[0];
  const shared = join(dotnetRoot, 'shared', 'Microsoft.NETCore.App', version);
  mkdirSync(shared, { recursive: true });
  for (const sub of [join(pack, 'lib', fx), join(pack, 'native')])
    for (const f of readdirSync(sub)) cpSync(join(sub, f), join(shared, f), { recursive: true });
  mkdirSync(join(dotnetRoot, 'host', 'fxr', version), { recursive: true });
  cpSync(join(shared, 'hostfxr.dll'), join(dotnetRoot, 'host', 'fxr', version, 'hostfxr.dll'));
  console.log(`oracle runtime: ${dotnetRoot} (${version})`);
}

// The oracle runs without the caller's heap cap: a cap sized for the compiler does not fit a 32-bit (win-x86) runtime.
const oracleEnv = () => systemDotnet ? { DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_GCHeapHardLimit: undefined } : ({
  DOTNET_GCHeapHardLimit: undefined,
  [`DOTNET_ROOT_${rid.split('-')[1].toUpperCase()}`]: dotnetRoot,
  ...(rid === 'win-x86' ? { 'DOTNET_ROOT(x86)': dotnetRoot } : {}),
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  // no just-in-time debugger for an unhandled exception (with the launcher's error mode: no dialog on the desk)
  DOTNET_DbgJITDebugLaunchSetting: '1',
  COMPlus_DbgJITDebugLaunchSetting: '1',
});

// ---- build ----

// (--cases <dir>: the built cases of another work directory, for a private run: its own results and modules)
const casesDir = resolve(opt('--cases', join(work, 'cases')));
const binDir = (c) => join(casesDir, c.dir, 'bin', config, 'net11.0', rid);
const exePath = (c) => join(binDir(c), process.platform === 'win32' ? 'case.exe' : 'case');
const dllPath = (c) => join(binDir(c), 'case.dll');
// the second .NET the oracle asks (x64, when the oracle's own is another): .NET's answers differ between its own
// targets where the platform's math or floating point does (win-x86's C runtime transcendentals, x87 conversions), and
// a module that gives either .NET's answer gives a .NET answer
const secondRid = rid === 'win-x86' && process.platform === 'win32' ? 'win-x64' : null;
// every other .NET answer a record may carry (the second .NET's, and those merge-oracle took from other machines)
const otherAnswers = ['win-x64', 'linux-x64'];
const secondExe = (c) => join(casesDir, c.dir, 'bin', config, 'net11.0', secondRid, process.platform === 'win32' ? 'case.exe' : 'case');

async function build(cases) {
  const todo = cases.filter((c) => !c.driverProblem);
  // one traversal project, one msbuild with -m: far faster than one dotnet build a project (a solution will not
  // do: every project is named case)
  const all = join(work, 'all.proj');
  writeFileSync(all, `<Project>
  <ItemGroup>
${todo.map((c) => `    <CaseProject Include="cases/${c.dir}/case.csproj" />`).join('\n')}
  </ItemGroup>
  <Target Name="Restore"><MSBuild Projects="@(CaseProject)" Targets="Restore" BuildInParallel="true" ContinueOnError="true" /></Target>
  <Target Name="Build"><MSBuild Projects="@(CaseProject)" Targets="Build" BuildInParallel="true" ContinueOnError="true" /></Target>
</Project>
`);
  console.log(`building ${todo.length} cases (${rid}, ${config}, -m:${par})`);
  const r = await run('dotnet', ['msbuild', all, '-restore', '-t:Build', `-p:Configuration=${config}`, `-m:${par}`, '-v:q', '-nologo', '-clp:NoSummary', `-p:Il2WasmRid=${rid}`, '-nodeReuse:false'], { cwd: work, timeout: 7_200_000 });
  // (the second .NET's build: the same projects for its runtime identifier; a failure only costs the oracle its second answer)
  if (secondRid) await run('dotnet', ['msbuild', all, '-restore', '-t:Build', `-p:Configuration=${config}`, `-m:${par}`, '-v:q', '-nologo', '-clp:NoSummary', `-p:Il2WasmRid=${secondRid}`, '-nodeReuse:false'], { cwd: work, timeout: 7_200_000 });
  const errors = {};
  for (const line of (r.stdout + r.stderr).split(/\r?\n/)) {
    const m = / error [^:]*:.*\[(.*case\.csproj)[^\]]*\]$/.exec(line);
    if (m) { const d = /cases[\\/]([^\\/]+)[\\/]case\.csproj/.exec(m[1])?.[1]; if (d) (errors[d] ??= new Set()).add(line.replace(/\s*\[[^\]]*\]$/, '').replace(/^.*cases[\\/][^\\/]+[\\/]/, '')); }
  }
  const status = {};
  for (const c of cases) {
    if (c.driverProblem) status[c.dir] = { ok: false, reason: `driver: ${c.driverProblem}` };
    else if (existsSync(dllPath(c)) && !errors[c.dir]) status[c.dir] = { ok: true };
    else status[c.dir] = { ok: false, reason: errors[c.dir] ? [...errors[c.dir]].slice(0, 8).join('\n') : 'no output (see the build log)' };
  }
  writeFileSync(join(work, 'build.log'), r.stdout + r.stderr);
  const prev = readJson(join(work, 'build.json'), {});
  writeJson(join(work, 'build.json'), { ...prev, ...status });
  const ok = Object.values(status).filter((s) => s.ok).length;
  console.log(`built ${ok} of ${cases.length}; ${cases.length - ok} did not build (build.json)`);
}

// ---- oracle ----

// (line endings compare as LF on both sides, as the IL tests' harness does: the oracle's .NET runs on Windows, whose Environment.NewLine is CRLF, and the target, wasm, is LF)
const lf = (t) => t.replaceAll('\r\n', '\n');
// (IL2WASM_MEMSTATS=1 at the compile: the module prints its heap report at exit, "memstats " lines, which are no part of what it prints)
const noHeapLines = (t) => process.env.IL2WASM_MEMSTATS === '1' ? t.split('\n').filter((l) => !l.startsWith('memstats ')).join('\n') : t;
const observed = (r) => lf(r.timedOut ? `${noHeapLines(r.stdout)}timeout\n` : `${noHeapLines(r.stdout)}exit ${r.code}\n`);

async function oracle(cases) {
  const built = readJson(join(work, 'build.json'), {});
  // (a record is redone when the case's program, its driver or the stand-in changed since: its hash)
  const todo = cases.filter((c) => built[c.dir]?.ok && (force || readJson(join(work, 'oracle', `${c.dir}.json`), {}).hash !== c.hash));
  console.log(`oracle: ${todo.length} cases x ${runs} runs under .NET ${rid} (${par} at once)`);
  await pool(todo, par, async (c) => {
    const results = [];
    for (let k = 0; k < runs; k++) results.push(await runDotnet(exePath(c), { cwd: binDir(c), env: oracleEnv() }));
    // the open-source programs: once more with hardware intrinsics off (a library's portable paths must agree)
    if (c.origin === 'sut') results.push({ ...(await runDotnet(exePath(c), { cwd: binDir(c), env: { ...oracleEnv(), DOTNET_EnableHWIntrinsic: '0' } })), variant: 'no-hw-intrinsics' });
    const outs = results.map(observed);
    const variants = [...new Set(outs.slice(0, runs))];
    const rec = {
      id: c.id, dir: c.dir, hash: c.hash,
      stable: variants.length === 1 && !results.slice(0, runs).some((r) => r.timedOut),
      timedOut: results.slice(0, runs).some((r) => r.timedOut),
      variants: variants.length,
      ms: results.map((r) => r.ms),
      exit: results.map((r) => r.code),
      stderr: results.map((r) => r.stderr.slice(-2000)).filter((s, i, a) => s && a.indexOf(s) === i),
      expected: outs[0],
      others: variants.slice(1),
    };
    if (c.origin === 'sut' && outs[runs] !== outs[0]) { rec.hwDependent = true; rec.noHwIntrinsics = outs[runs]; }
    // the second .NET (the machine's own dotnet, x64), recorded when its answer is another
    if (secondRid && rec.stable && existsSync(secondExe(c))) {
      const r2 = await run('dotnet', [launcherDll, secondExe(c)], { cwd: dirname(secondExe(c)), env: { DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_DbgJITDebugLaunchSetting: '1', COMPlus_DbgJITDebugLaunchSetting: '1' } });
      const o2 = observed(r2);
      if (!r2.timedOut && o2 !== outs[0]) rec[secondRid] = o2;
    }
    writeJson(join(work, 'oracle', `${c.dir}.json`), rec);
    mkdirSync(join(work, 'expected'), { recursive: true });
    writeFileSync(join(work, 'expected', `${c.dir}.txt`), outs[0]);
  });
}

// ---- run: il2wasm ----

async function runIl2wasm(cases) {
  if (!compileCmd) { console.log('run: no compiler given (--compile or IL2WASM_COMPILE); skipped'); return; }
  const standin = compileCmd === 'dotnet-standin';
  const results = readJson(join(work, 'results.json'), {});
  const todo = [];
  let stale = 0;
  for (const c of cases) {
    const o = readJson(join(work, 'oracle', `${c.dir}.json`), null);
    if (!o) continue;
    if (o.hash !== c.hash) { stale++; continue; } // recorded for another version of the case: run the oracle again
    for (const mode of modes) todo.push({ c, o, mode });
  }
  if (stale) console.log(`run: ${stale} cases have an oracle record for another version of the case (rerun the oracle with --oracle-here, or merge-oracle a fresh netwasm-oracle run)`);
  console.log(`run: ${todo.length} case-modes (${standin ? 'the .NET build standing in for the module' : compileCmd}), ${par} at once${repeat > 1 ? `, each run ${repeat} times at once` : ''}`);
  await pool(todo, par, async ({ c, o, mode }) => {
    const key = `${c.dir}|${mode}`;
    if (!force && results[key]?.status === 'pass' && results[key].compiler === compileCmd && results[key].hash === o.hash) return;
    const out = join(work, 'modules', mode, `${c.dir}.wasm`);
    mkdirSync(dirname(out), { recursive: true });
    const vars = { dll: dllPath(c), project: join(casesDir, c.dir, 'case.csproj'), casedir: join(casesDir, c.dir), out, mode, checked: mode === 'checked' ? '--checked' : '', stress: c.tags.includes('collects-at-every-allocation') ? '--gc-stress' : '', root };
    let compile = { code: 0, ms: 0, stderr: '', stdout: '' };
    if (!standin) {
      const words = template(compileCmd, vars);
      compile = await run(words[0], words.slice(1), { cwd: root, timeout: Math.max(timeoutMs, compileTimeoutMs) });
      if (compile.code !== 0 || !existsSync(out)) {
        results[key] = { status: 'compile-fail', compiler: compileCmd, ms: compile.ms, detail: ((compile.stdout + compile.stderr).slice(-3000) + `
(exit ${compile.code}${compile.timedOut ? `, timed out after ${Math.round(compile.ms / 1000)} s` : ''}, ${Math.round(compile.ms / 1000)} s)`) };
        return;
      }
    }
    const runOnce = () => {
      if (standin) return runDotnet(exePath(c), { cwd: binDir(c), env: oracleEnv() });
      const words = template(runCmd, vars);
      return run(words[0], words.slice(1), { cwd: binDir(c) });
    };
    // under load: the repeats at once, except for a case that uses state of the machine all its runs share
    // (isolated storage, drives): those one after another
    let rs = [];
    if (c.tags.includes('machine-state')) for (let k = 0; k < repeat; k++) rs.push(await runOnce());
    else rs = await Promise.all(Array.from({ length: repeat }, runOnce));
    const outs = rs.map(observed);
    // (IL2WASM_MEMSTATS=1 at the compile: the module's heap report at exit, kept: the objects still live and their types, a leak audit)
    const heap = process.env.IL2WASM_MEMSTATS === '1' ? memstatsOf(rs[0].stdout + '\n' + rs[0].stderr) : null;
    const expectedLf = lf(o.expected);
    // (either .NET's answer: the oracle's own, or the second .NET's where that differs; every repeat the same one)
    const answers = [['', expectedLf], ...otherAnswers.filter((k) => o[k]).map((k) => [k, lf(o[k])])];
    const match = answers.find(([, a]) => outs.every((x) => x === a));
    const accepted = match ? match[1] : null;
    const bad = accepted !== null ? -1 : Math.max(0, outs.findIndex((x) => x !== expectedLf));
    const status = bad < 0 ? 'pass' : rs[bad].timedOut ? 'timeout' : 'fail';
    results[key] = { status, compiler: compileCmd, hash: o.hash, compileMs: compile.ms, ms: rs.map((r) => r.ms), oracleStable: o.stable, ...(match && match[0] ? { matched: match[0] } : {}), ...(heap ? { heap } : {}), ...(bad >= 0 ? { diff: diff(expectedLf, outs[bad]), stderr: rs[bad].stderr.slice(-2000) } : {}) };
  });
  writeJson(join(work, 'results.json'), results);
}

/** The heap report a module built with IL2WASM_MEMSTATS=1 prints at exit: the objects live then, as a count and per type. */
function memstatsOf(stderr) {
  const all = (stderr ?? '').split(/\r?\n/);
  const lines = all.filter((l) => l.startsWith('memstats now '));
  const m = /objects (\d+)/.exec(lines.find((l) => /^memstats now objects /.test(l)) ?? '');
  const small = /small-live (\d+) KB \(objects (\d+) KB\)/.exec(lines[0] ?? '');
  const types = lines.filter((l) => l.startsWith('memstats now type ')).map((l) => l.slice('memstats now type '.length));
  // (the mark pass: the objects the statics reach and those they do not, the latter by type)
  const reach = all.find((l) => l.startsWith('memstats reach: ')) ?? '';
  const rm = /reachable from the statics (\d+), not reachable (\d+).*threads still running (\d+)/.exec(reach);
  const unreachable = {};
  for (const l of all) {
    const u = /^memstats unreachable type (.*) count (-?\d+)$/.exec(l);
    if (u) unreachable[u[1]] = (unreachable[u[1]] ?? 0) + 1;
  }
  return { objects: m ? +m[1] : null, smallLiveKB: small ? +small[1] : null, reachable: rm ? +rm[1] : null, unreachableCount: rm ? +rm[2] : null, threadsRunning: rm ? +rm[3] : null, unreachable, types };
}

function diff(expected, actual) {
  const e = expected.split('\n'), a = actual.split('\n');
  let i = 0;
  while (i < e.length && i < a.length && e[i] === a[i]) i++;
  return { line: i + 1, expectedLines: e.length, actualLines: a.length, expected: e.slice(i, i + 6), actual: a.slice(i, i + 6) };
}

// ---- report ----

function report(cases) {
  const built = readJson(join(work, 'build.json'), {});
  const results = readJson(join(work, 'results.json'), {});
  const cls = readJson(join(work, 'classification.json'), {});
  const notExtracted = readJson(join(work, 'not-extracted.json'), []);
  const rows = [];
  const t = { cases: cases.length, inputs: 0, built: 0, buildFailed: 0, oracle: 0, stable: 0, unstable: 0, oracleTimeout: 0, hwDependent: 0, modes: {} };
  for (const c of cases) {
    t.inputs += c.inputs;
    const b = built[c.dir];
    const o = readJson(join(work, 'oracle', `${c.dir}.json`), null);
    if (b?.ok) t.built++; else if (b) t.buildFailed++;
    if (o) { t.oracle++; if (o.stable) t.stable++; else if (o.timedOut) t.oracleTimeout++; else t.unstable++; if (o.hwDependent) t.hwDependent++; }
    const row = { id: c.id, dir: c.dir, origin: c.origin, file: c.file, tags: c.tags, aliases: c.aliases, build: b?.ok ? 'ok' : b ? b.reason : 'not built', oracle: o ? (o.stable ? 'stable' : o.timedOut ? 'timeout' : `unstable (${o.variants} outputs)`) : 'not run', results: {} };
    // what .NET itself did: exceptions that escaped an input, PlatformNotSupportedException among them, and the
    // library tests that fail under .NET (they assert NetWasm's behaviour, not .NET's: the expected output is .NET's)
    if (o) {
      const lines = o.expected.split('\n');
      row.dotnet = {
        throws: lines.filter((l) => / throw /.test(l)).length,
        platformNotSupported: lines.filter((l) => /PlatformNotSupportedException/.test(l)).length,
        libraryFails: lines.filter((l) => l.startsWith('FAIL ')).length,
        exit: o.exit?.[0],
        // how the process ended, when not by returning from Main
        ended: { 197: 'unhandled exception on another thread', [-1073741571]: 'stack overflow', 3221225725: 'stack overflow', [-2146232797]: 'Environment.FailFast', 2148734499: 'Environment.FailFast', [-1073741819]: 'access violation', 3221225477: 'access violation', [-532462766]: 'unhandled exception', 3762504530: 'unhandled exception' }[o.exit?.[0]],
      };
      if (row.dotnet.ended) (t.processEnded ??= {})[row.dotnet.ended] = ((t.processEnded ?? {})[row.dotnet.ended] ?? 0) + 1;
      if (row.dotnet.libraryFails) { t.libraryFailsUnderDotnet = (t.libraryFailsUnderDotnet ?? 0) + row.dotnet.libraryFails; }
      if (row.dotnet.platformNotSupported) t.casesWithDotnetPns = (t.casesWithDotnetPns ?? 0) + 1;
    }
    for (const mode of modes) {
      const r = results[`${c.dir}|${mode}`];
      if (!r) continue;
      const m = (t.modes[mode] ??= { pass: 0, fail: 0, compileFail: 0, timeout: 0, passOfStable: 0, stable: 0 });
      if (r.status === 'pass') m.pass++; else if (r.status === 'compile-fail') m.compileFail++; else if (r.status === 'timeout') m.timeout++; else m.fail++;
      if (r.oracleStable) { m.stable++; if (r.status === 'pass') m.passOfStable++; }
      row.results[mode] = r;
    }
    rows.push(row);
  }
  const rep = { commit, rid, config, date: new Date().toISOString(), totals: t, notExtracted: notExtracted.length, classification: Object.fromEntries(Object.entries(cls).filter(([k, v]) => Array.isArray(v) && k !== 'acceptedDifferences' && k !== 'specDeviationsDoc').map(([k, v]) => [k, v.length])), cases: rows };
  writeJson(join(work, 'report.json'), rep);
  if (opt('--json')) writeJson(resolve(opt('--json')), rep);
  console.log(`== NetWasm ${commit.slice(0, 12)} against .NET ${rid}: ${t.cases} cases (${t.inputs} inputs), ${notExtracted.length} test methods not extracted`);
  console.log(`   built ${t.built}, did not build ${t.buildFailed}; oracle ran ${t.oracle}: ${t.stable} stable over ${runs} runs, ${t.unstable} unstable, ${t.oracleTimeout} timed out${t.hwDependent ? `, ${t.hwDependent} differ without hardware intrinsics` : ''}`);
  console.log(`   classification (none skipped; expected output is .NET's): ${Object.entries(rep.classification).map(([k, n]) => `${k} ${n}`).join(', ')}`);
  if (t.libraryFailsUnderDotnet || t.casesWithDotnetPns) console.log(`   under .NET: ${t.libraryFailsUnderDotnet ?? 0} library tests fail (they assert NetWasm's behaviour), ${t.casesWithDotnetPns ?? 0} cases throw PlatformNotSupportedException`);
  for (const r of rows.filter((r) => r.dotnet?.ended)) console.log(`   ended under .NET: ${r.id}: ${r.dotnet.ended} (exit ${r.dotnet.exit})`);
  for (const [mode, m] of Object.entries(t.modes))
    console.log(`== ${mode}: ${m.pass} passed, ${m.fail} failed, ${m.compileFail} did not compile, ${m.timeout} timed out (${m.passOfStable} of ${m.stable} with a stable oracle)`);
  const show = +opt('--show', 40);
  // the oracle's own problems: cases that did not build, outputs that differ between .NET runs
  for (const r of rows.filter((r) => r.build !== 'ok' && r.build !== 'not built').slice(0, show))
    console.log(`NOBUILD ${r.id}: ${r.build.split('\n')[0].slice(0, 200)}`);
  for (const c of cases) {
    const o = readJson(join(work, 'oracle', `${c.dir}.json`), null);
    if (!o || (o.stable && !o.hwDependent)) continue;
    const d = o.others.length ? diff(o.expected, o.others[0]) : o.noHwIntrinsics ? diff(o.expected, o.noHwIntrinsics) : null;
    console.log(`${o.timedOut ? 'TIMEOUT' : o.stable ? 'HW-DEPENDENT' : 'UNSTABLE'} ${c.id} (${o.variants} outputs${o.hwDependent ? ', differs without hardware intrinsics' : ''})${d ? ` first at line ${d.line}: ${d.expected[0]?.slice(0, 120)} | ${d.actual[0]?.slice(0, 120)}` : ''}`);
  }
  let shown = 0;
  for (const r of rows) for (const [mode, x] of Object.entries(r.results)) {
    if (x.status === 'pass' || shown++ >= show) continue;
    console.log(`FAIL ${r.id} [${mode}] ${x.status}${x.diff ? ` at line ${x.diff.line}` : ''}`);
    if (x.diff) { for (const l of x.diff.expected.slice(0, 3)) console.log(`  - ${l}`); for (const l of x.diff.actual.slice(0, 3)) console.log(`  + ${l}`); }
    else if (x.detail) console.log(x.detail.split('\n').slice(-6).map((l) => '  ' + l).join('\n'));
  }
  console.log(`(report: ${join(work, 'report.json')})`);
  return rep;
}

// ---- main ----

if (command === 'merge-oracle') {
  // (records are matched by the case's directory: the checkouts' line endings may differ, so its hash may)
  const from = opt('--from'), as = opt('--as');
  if (!from || !as || !otherAnswers.includes(as)) { console.error(`usage: merge-oracle --from <oracle dir> --as <${otherAnswers.join('|')}>`); process.exit(2); }
  let added = 0, same = 0, missing = 0;
  for (const f of readdirSync(from).filter((f) => f.endsWith('.json'))) {
    const mine = readJson(join(work, 'oracle', f), null), theirs = readJson(join(from, f), null);
    if (!mine || !theirs) { missing++; continue; }
    delete mine[as];
    if (theirs.stable && !theirs.timedOut && lf(theirs.expected) !== lf(mine.expected)) { mine[as] = lf(theirs.expected); added++; } else same++;
    writeJson(join(work, 'oracle', f), mine);
  }
  console.log(`merge-oracle: ${added} records differ under ${as} (recorded), ${same} the same or unstable there, ${missing} without a record here`);
  // (no record at all: the wrong directory, which once made every run compare against the oracle's own answer alone)
  if (added + same + missing === 0) { console.error(`merge-oracle: no oracle records in ${from}`); process.exit(1); }
} else {
  const t0 = Date.now();
  if (command === 'fetch' || command === 'all') await fetchCheckout();
  if (command === 'extract' || command === 'all') await extract();
  if (command === 'setup' || command === 'all' || command === 'build' || command === 'oracle' || command === 'run') await setup();
  const cases = ['build', 'oracle', 'run', 'report', 'all'].includes(command) ? loadCases() : [];
  if (command === 'build' || command === 'all') await build(cases);
  const dotnetRuns = command === 'oracle' || command === 'all' || (command === 'run' && compileCmd === 'dotnet-standin');
  if (dotnetRuns && !flag('--oracle-here')) {
    console.error('the .NET runs of the cases (oracle, dotnet-standin) need --oracle-here (some cases call Debugger.Launch/Break: use a machine set aside for it, or the netwasm-oracle workflow)');
    process.exit(2);
  }
  if (command === 'oracle' || command === 'all') await oracle(cases);
  if (command === 'run' || command === 'all') await runIl2wasm(cases);
  if (['report', 'all', 'run', 'oracle'].includes(command)) {
    const rep = report(cases);
    if (command !== 'oracle' && Object.values(rep.totals.modes).some((m) => m.fail + m.compileFail + m.timeout > 0)) process.exitCode = 1;
  }
  console.log(`(${((Date.now() - t0) / 1000).toFixed(0)} s)`);
}
