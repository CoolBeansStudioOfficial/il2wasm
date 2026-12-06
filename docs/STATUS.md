# il2wasm: status and handoff (2026-12-05)

Read this first if you are picking the project up with no other context. It says what il2wasm is, what works, what
is open, how to build and check everything, the rules the owner set, and where everything is. The design is
docs/SPEC.md (read-only: change it only with the owner's say-so).

**Next phase (2026-12-05): read docs/PLAN.md.** It holds the owner's direction (fix root causes through six architectural
shifts, fanned out wide), how the work runs now, and every branch the 2026-12-05 fleet left. "Landed on main" below lists
what the integrator has merged since.

## What it is

il2wasm compiles a .NET project (what `dotnet build` produces, NuGet packages included) to one core WebAssembly
module, with no garbage collector and no .NET runtime. Memory is reference counting decided at compile time: the
compiler inserts the retains and releases (docs/MEMORY-IR.md), and cycles are freed by cycle groups found statically.
Finalizers run inline at the last release (SPEC 4.4). Threads use shared memory and wasm atomics. The core library
is dotnet/runtime's own sources at v11.0.0, built with il2wasm's runtime boundary (`src/Il2Wasm/Upstream`).

The goals in SPEC 1: anything compiles; no GC of any kind; plugins; faster, smaller and leaner than NativeAOT-LLVM's
WebAssembly build, with no frame spikes; the compiler self-hosts.

## State on main

Figures are from the last measured runs (2026-12-04 and the finish-frontend-4 merge, d993e472).

| Check | Result |
|---|---|
| Integrator's container run (Linux, 4 cores; 2026-12-06, work/integrate ff580a3a) | default 906 passed, checked 907; cycles 144/144 both modes; threads 215/215 shipped, 214 checked. The failures: f144 (Unix ANSI marshalling, fails on main too; nw-corpus has the fix), f131 once under load (.NET's own output: a 30 ms timer against a 5 ms wait), t035 checked (the exit heap check's LifoBlockerNode flake, open item 6). |
| IL tests, default and checked (`Il2Wasm.IL.Tests`, all) | 650 passed, 2 failed at 89bf75f2; both fixed since (f218 needed the oracle's Microsoft.CSharp; the f199 leak was fixed in finish-frontend-4). CI runs both modes on every push to main. |
| IL tests `cycles` | 88 passed, 0 failed |
| IL tests `threads` | 132 passed, 1 failed. The failure was t023_concurrent, a false report from the heap check, fixed in finish-frontend-3. |
| IL tests `plugins` | 21 passed, 0 failed |
| NetWasm suite (`tools/netwasm-suite.mjs`, shipped mode) | 445 of 470 stable cases pass. The bar is every case (see "Open"). |
| bench.mjs vs NativeAOT-LLVM wasm (GitHub baseline, bench.yml run 47549098189, 2026-12-05) | time geometric mean 1.02x (slowest: linked_list 1.30x, tree 1.28x; fastest: linq 0.70x, list_sort 0.79x); peak memory 16.0 MB vs 71.3 MB; size 500.5 KB vs 1328.4 KB plus 170 KB of JavaScript |
| frames.mjs (same run) | mean frame 0.84x NativeAOT's (geometric mean), medians 1.21x; worst frames 0.16x to 0.83x of NativeAOT's (no spikes) |
| frames-threads.mjs (same run) | threads scale 1.8x on 2 threads; pchurn/ptree at 4 and 8 threads spike (19 to 60 ms worst) on the 4-core runner, where arithmetic alone scales 2.85x/3.38x; the tree's replace part is 10x NativeAOT's |
| Self-hosting | il2wasm compiles itself to a 13 MB module, and the self-hosted build's output matches the .NET build's byte for byte (docs/SELFHOST-IL.md) |
| Determinism | the same module bytes on every run and machine (tools/determinism.sh; SPEC 7) |
| A page's main thread | a module with one thread (`--no-threads`) on a host whose main thread must not block is driven by the host's event loop, as .NET's single-threaded browser build (host/README.md, "A page's main thread"): f224-f226 (`// no-block`), the page variant of host-imports-check and tools/page-check.mjs (Chromium) pass, shipped and checked |

## Landed on main (integrator)

| Date | What | Verified |
|---|---|---|
| 2026-12-06 | work/integrate: brotli (Brotli over libbrotli as a side module; needs Emscripten at framework build, else Brotli stays PlatformNotSupported), heapcheck-flake, finalizer-identity (SPEC 4.4: finalizer thread 1, main 2), port-a/b/c/d (231 of 233 old conformance programs), nw-gcroots, ci.yml (no CI on work/** pushes), the host writing output whole; and work/uaf-spans (spans and refs into a collection's storage keep the old storage; replaceable chains reloaded by callers; the keeper ring per thread), which replaces a7092221's returned-address keepers (those cost dictionary 1.8x and word_count 2x in bench-ab). Test fixes: f660 and t482 printed what .NET does not fix across OSes (thread ids; Math.Cbrt's last bit). | the run in "State on main"; bench-ab and frames-ab against main within main's own round-to-round noise |

## Open

The bar is that every NetWasm case passes, apart from timing the spec allows. Open items, in the owner's order
(correctness before new subsystems):

1. **NetWasm failures (25 of 470).**
   - Three fail only because finalizers run inline (SPEC 4.4): DelegateInvocationGc, RuntimeCloneRootsGc and
     YoungCollectionGc. These are allowed, not bugs.
   - 17 cases now have a second .NET answer from the linux-x64 oracle (the netwasm-oracle workflow). Rerun them
     against the merged oracle: some may pass now.
   - Compile timeouts on the ComponentModel, Runtime and Text.Json library cases.
   - ImageSharp's WebP output: check it against 64-bit .NET.
   - Cases that need native libraries.

   `node tools/netwasm-triage.mjs` sorts the failures of the last run.
2. **Ported old-suite programs that fail.** 231 of tests/Conformance's 233 programs are ported into the IL tests
   (072_http and 145_size_hello are not). 20 of the ports are parked in tests/Il2Wasm.IL.Tests/PendingPrograms, which no
   suite runs, each with its cause in a PENDING line: make one pass, then move it to its suite's directory.
3. **Leaks still open:** the f69 leak of the self-hosted compiler, and the ParameterInfo leaks in naive mode. Naive
   mode is a measurement mode, not shipped.
4. **Proofs for the owner:** proof 4 (self-hosting as a product) and proof 5 (the Godot game, tests/Godot,
   tests/Godot/*/README.md). Also open: MSBuild restore in the browser.
5. **Finalizer thread identity (SPEC 4.4)** is implemented (Boundary/FinalizerThread.cs, docs/MEMORY-IR.md 6.9; tests
   f660-f664, t660); ids as .NET 11's (finalizer 1, main 2; SPEC 4.4). Open: thread statics of shared canonical code are not exchanged; with
   threads, a finalizer that waits for a lock held by a thread waiting to run a finalizer waits for ever.
6. **The exit heap check's LifoBlockerNode flake** is rarer since heapcheck-flake (the workers parked before the mark
   pass) but not gone: under load (4 test processes on 4 cores) t035 checked reports a `LowLevelLifoSemaphore+LifoBlockerNode`
   unreachable in about 1 run of 6, on main before the merge as after it (t598 once too). Not yet diagnosed further.
7. **The page's event loop, what is left** (host/README.md, "A page's main thread"):
   - `tools/host-imports-check.mjs` and `tools/page-check.mjs` are not in CI (page-check needs Chromium and Playwright).
   - Pre-existing on main, Node's loop inside waits (a one-thread build where the main thread may block): a wait nested in a
     wait the loop runs (a continuation that waits, run from the wait of `HandleAsyncEntryPoint`) ends the outer wait with
     `ThreadInterruptedException` (both use the thread's one `WaitSubsystem.ThreadWaitInfo`). The page mode does not nest waits.
8. **The network in a build with one thread whose main thread may block.** HttpClient and ClientWebSocket work on every
   host for a module with threads and for a module with one thread driven by the host's event loop (a page's own
   thread, `host/run.mjs --no-block`): .NET's browser builds over the host's fetch and WebSocket (docs/CORELIB.md 5.1,
   host/README.md "HTTP and WebSockets"; tests f240 to f243, f243 under `--no-block`; `tools/web-net-check.mjs` in a
   headless browser runs threaded modules in the page's workers and one-thread modules on the page's own thread through
   `run-page.mjs` and `pageNet`, against the Node host). A one-thread build run where the main thread may block (plain Node without
   `--no-block`) has no completion path: the pump thread cannot start, so its first request throws
   `PlatformNotSupportedException`. Serving it would mean polling the completions inside EventLoop.Wait32's pump.

The build cost is a known gap: the self-hosted compiler takes minutes and up to 8 GB to build, against NativeAOT-LLVM's
80 s. Don't re-measure it as a finding.

## Build and check

Requirements: .NET SDK 11, Node 24, and git. Measuring against NativeAOT needs the Emscripten SDK (`EMSDK`). The
framework build fetches dotnet/runtime's sources into `%LOCALAPPDATA%/il2wasm` (or `IL2WASM_CACHE`).

```bash
dotnet build il2wasm.sln -c Release
node tools/build-corelib.mjs                     # artifacts/framework; rerun when src/Il2Wasm/Upstream changes
src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm path/to/project -o out/app.wasm
node host/run.mjs out/app.wasm
```

Tests. Cap the heap: `DOTNET_GCHeapHardLimit=0x200000000` (8 GB). One heavy job at a time.

```bash
T=tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests
$T                               # everything except cycles and threads (also: a group or a program prefix: fw, f199, plugins)
$T cycles                        # cycle groups (by name only)
$T threads                       # threads (by name only; or one program: t023)
IL2WASM_IL_CHECKED=1 $T          # checked build: freed memory poisoned, counts verified
bash tools/gate-il.sh            # the gate before a merge: default, naive, verify, checked, cycles, each under a memory cap
```

Other checks. The header of each tool says how to run it.

| Tool | What it checks |
|---|---|
| `tools/netwasm-suite.mjs` | NetWasm's 470 test cases under .NET (the oracle) and il2wasm. The oracle's .NET runs need `--oracle-here`, because some cases call Debugger.Launch. Run them on a spare machine or through the `netwasm-oracle` workflow, then `merge-oracle`. |
| `tools/bench.mjs`, `tools/frames.mjs`, `tools/frames-threads.mjs` | Speed, memory and size against NativeAOT-LLVM's WebAssembly build, in the same engine. Compare against the wasm build, never the native exe. |
| `tools/selfhost-il.mjs` | The self-hosted compiler's output against the .NET build's, byte for byte (docs/SELFHOST-IL.md has the recipe). |
| `tools/packages.mjs`, `tools/host-imports-check.mjs` | NuGet packages, native libraries and package host imports (tests/Packages); host-imports-check also runs the probe as on a page's main thread (`host/run.mjs --no-block`). |
| `tools/page-check.mjs` | A module with one thread on a real Chromium page's main thread (`host/web/run-page.mjs`), through Playwright. |
| `tools/determinism.sh` | The module hashes. Run it twice on each machine and compare. |
| `tools/watch-run.mjs` | Runs a command under a memory and time cap. gate-il.sh uses it. |
| `tools/net-test-server.mjs`, `tools/web-net-check.mjs` | The local HTTP and WebSocket server of the network tests (the IL test runner starts it for f240 to f243), and the browser host's network in a headless Chromium: modules' output against the Node host's (a one-thread module on the page's own thread against `--no-block`), and the page-thread imports. |
| `tools/retired-check.mjs` | Fails if the retired compiler comes back. CI runs it first. |

Every suite runs on GitHub; the desk runs single programs only.
- `ci.yml` (push to main, pull requests, by hand): the retired check, then the IL tests sharded over 12 runners
  (`IL2WASM_SHARD=i/n`, 6 shards in shipped and checked mode), and cycles and threads in their own jobs. ~15 min.
  The account runs ~20 jobs at once (GitHub Free), so a work/** push runs nothing: agents run the suites in their cloud
  containers and run `gh workflow run ci.yml --ref <branch>` once, before a merge. Documentation-only pushes run nothing.
- `netwasm.yml` (run by hand, `-f filter=<regex> -f modes=checked,shipped`): the NetWasm suite on 16 runners with the
  win-x86, win-x64 and linux-x64 oracles; the summary job lists every failure.
- `bench.yml` (push to main, or by hand on a branch): `bench.mjs`, `frames.mjs` and `frames-threads.mjs` against
  NativeAOT-LLVM, both sides on the same runner. Read the ratios: a runner's absolute times are not the desk's.
  The table goes to the step summary, the JSON to the artifacts.
- `selfhost.yml` (push to main, or by hand): il2wasm compiles itself; the self-hosted module must compile the samples
  (tools/selfhost-il/Samples) to the .NET build's bytes.
- `probe.yml` (by hand): a few test programs by prefix, `-f programs="f223 t035" [-f checked=true] [-f repeat=20]
  [-f env="KEY=VALUE"]`, without a local build.
- `netwasm-oracle.yml` (by hand) records the NetWasm oracle under linux-x64.

## Where things are

| Path | What |
|---|---|
| `src/Il2Wasm/IL` | The compiler. `TypeSystem/` is NativeAOT's type system; `Ir/` the IL importer to the SSA IR and its IR passes (inlining, devirtualization); `Reach/` whole-program facts (type flow, SCCP, non-null returns); `Memory/` the memory model (`Solver.cs` the whole-program fixed point, `Groups.cs` cycle groups, `Idioms.cs` the idiom rules, `Plan.cs` places the retains and releases, `Verify.cs` checks the plan); `Lower/` lowering to wasm (`FunctionLowering.cs`, `IlCompiler.cs` the phases); `Plugins/` the plugin interface. Entry: `Il2WasmCompiler.Compile(CompileOptions)`. docs/IL-FRONTEND.md is the map. |
| `src/Il2Wasm/Wasm` | The back end: instructions, passes, the encoder and the validator. |
| `src/Il2Wasm/Upstream` | il2wasm's part of the core library (memory, counting, groups, exceptions, threads, host imports), plus manifests of what changes in dotnet/runtime's sources (docs/UPSTREAM.md, docs/CORELIB.md). |
| `src/Il2Wasm.Cli` | The `il2wasm` command line. |
| `build/Il2Wasm.targets` | `dotnet publish -p:Il2WasmPublish=true`. |
| `host/` | The JavaScript hosts: Node, the browser and Godot (host/README.md). A page's main thread: `host/run.mjs --no-block` (emulated), `host/web/run-page.mjs`; the runtime's side is `Upstream/System.Private.CoreLib/Boundary/EventLoop.cs`. |
| `tests/Il2Wasm.IL.Tests` | The test runner. Each program in `Programs`, `FrameworkPrograms` (f), `CyclePrograms` (c), `ThreadPrograms` (t) and `RuntimePrograms` (r) runs under .NET and il2wasm, the outputs are compared, and the heap is checked at exit. To add a test, add a file with the next number. |
| `tests/Packages`, `tests/Godot`, `tests/CoreLibNatives` | Package and native-library projects, the Godot proofs, and CoreLib's native-call coverage. |
| `tests/Conformance`, `tests/Load`, `tests/selfhost/csc` | The old suite's programs: an oracle still to port (tests/Conformance/README.md). |
| `samples/` | `publish-hello` (the MSBuild target) and `invisible-api` (a plugin that rewrites a game into a server's view of it). |
| `tools/` | Measurement, suites, the corelib build (`BuildCoreLib`, `CoreLibManifest`, `build-corelib.mjs`), and benchmark kernels (`*.cs`, cited by comments in the back end). |
| `docs/` | Listed in docs/README.md. Dated working notes (the audit, the finishing log) were removed on 2026-12-05; they are in git history before that date. |

## Unmerged work kept on branches

On 2026-12-05 every branch was checked against main before it was pruned. Three hold work that is not on main and may be
worth picking up. Each one is based on an older main, so rebase or port it rather than merging it as it is.

| Branch | What it holds |
|---|---|
| `claude/csc-lv` | A CsvHelper package probe (`tests/Packages/CsvProbe`) compared with .NET's output. |
| `claude/churn-phases` | Free by size class (`rt.free<size>`, a speed experiment), churn split into frame scenes, and `IL2WASM_MEMSTATS=1` in netwasm-suite.mjs to keep each case's heap report (a leak audit). |
| `claude/compile-speed` | Compile-time experiments: a rounds trace, a cap on the cast memo, per-section memory marks, and a converge mode (`IL2WASM_IL_CONVERGE`). |

## Rules the owner set

These are standing decisions. Follow them unless the owner changes them.

- **Behaviour must not differ** from .NET, including error paths, exception types and `GetType()`. The exception is
  finalizer timing (SPEC 4.4). No optimization may change behaviour.
- **No GC of any kind.**
  - Reference counting is compile-time only (Lobster-style analysis): no run-time checks of a shared bit for borrows,
    and no GC emulation or deferred-free workarounds.
  - Cycles: no run-time walk. The drop check and the bounded owner-chain search in the fallback stay, and the drop
    check is all-or-nothing.
  - GC APIs keep their observable meaning.
- **Patch by pattern.** A library case that breaks counting is fixed by an IL or IR idiom rule (docs/IDIOMS.md). Never
  by special-casing one method, and never by modifying the libraries. Port solved compiler work from NativeAOT (MIT)
  rather than reinventing it. Only the memory model is original.
- **No special treatment** for any module. Embedders restrict what a module can do in their own host. A P/Invoke with
  no wasm library becomes a DllNotFoundException at run time plus a build warning (SPEC 8).
- **Determinism is a must.** NaN canonicalization on float stores stays (SPEC 7.3).
- **Speed:** about 5% slower than NativeAOT on average is acceptable. Frame spikes are not. Measure time per phase
  before changing code for speed.
- **Threads** must be faster than no threads, and load flakes and hangs are bugs.
- **Fix forward:** a change that gains but has a rare flaw is merged and fixed, not reverted.
- **Machine limits:**
  - cap each test or build at 8 GB of heap (`DOTNET_GCHeapHardLimit=0x200000000`);
  - run one heavy job at a time;
  - kill only your own processes.

  A 40 GB run once filled the disk through the pagefile. The owner's laptop froze twice on 2026-12-04, from GPU driver
  timeouts, not from the compiler: the full gate peaks at 3.5 GB.
- **Commits** go to main and are pushed. docs/SPEC.md is not edited without permission.

## The retired compiler

This repository was **cs2wasm**: a compiler from C# *source*, through Roslyn's operation tree, to WebAssembly. It could
not compile projects with compiled packages, so on 2026-11-23 it was replaced by the IL front end and renamed il2wasm
(SPEC 12). Its front end was removed on 2026-12-04, and its leftovers (scripts for a retired build machine, the
"homelab", plus one-off probes) on 2026-12-05.

**cs2wasm is retired for good. Do not restore it from git history, port code back from it, or add a second front end
beside the IL one.** Every fix goes into the IL front end. `tools/retired-check.mjs` fails CI if its projects
(`src/Cs2Wasm*`, `tests/Cs2Wasm*`, `tests/Il2Wasm.Tests`, `src/Il2Wasm.IL.Cli`) or its names come back. What was worth
keeping is already in il2wasm: the runtime, the back end, the host, and the conformance programs. The GitHub repository is `il2wasm`; only older local
clones may still sit in a folder called `cs2wasm`. The old branches were pruned on 2026-12-05; main is the
only line of work.
