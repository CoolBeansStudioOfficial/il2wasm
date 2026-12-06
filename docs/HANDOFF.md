# Handoff: the six-shift fanout, stopped 2026-12-06 03:18 UTC

Every agent of the first fanout was stopped at about 03:18 UTC. This file is the state they left, built from the
message board (branch `coord`) and the branches on origin. A new flow starts here: read this, then docs/AGENTS.md,
docs/PLAN.md and the shift's `docs/design/SHIFT-<n>.md` (on `work/shift-<n>`).

At 03:15 the lead asked every session to push and post a cold-pickable checkpoint. Most did. Where a session did not,
its last pushed commit is the state, and the "lost" lines say what existed only in its container.

Main is at 6e7e9cf8. Nothing below is on main unless it says so.

## 1. Integration (the path to main)

**work/integrate efaf617e** = main 85f30ce3 + the LINQ fix (09585589, ed51edc9) + nw-corpus's marshalling commits
(05d18095, 1211cea9) + hook E (work/shift-2-acyclic 2c23e691). Run i4: default shipped 931 passed, 1 failed (f144,
fails on main too). Checked, cycles and threads were still running. Steps left, in order:

1. Finish i4: default, cycles, threads, shipped and `IL2WASM_IL_CHECKED=1`. Expected failures: f144; f670 without
   Emscripten (see section 9).
2. On work/integrate merge: 36505fcd (renames only: c581-c583, f587); origin/main (c4202737, 6e7e9cf8);
   work/getting-started 554bcea2 (approved); work/web-ci 3ad995b9 (READY TO MERGE; run `node tools/web-checks.mjs`
   first); work/readme ba338a98 after the lead's two edits (link docs/GETTING-STARTED.md; add the self-host speed line:
   22-25x slower than NativeAOT-LLVM's wasm build, 3-4x the memory). STATUS rows. bench-ab and frames-ab. Fast-forward
   main.
3. Run f720, f742, f760, f761 and f16 (from work/nw-corpus, nw-suts, nw-libraries) on the new main; they feed the
   FindBases item (section 7).
4. **work/integrate-next ae5a8c65** = efaf617e + PLAN 3.2's dynamic-reflection, frames-firstchance, groups-arrays,
   nw-extract, linux-ci, docs-polish, proof4, proof5, and 36505fcd. Conflicts resolved; never built. Rebase onto the
   new work/integrate, build, `node tools/build-corelib.mjs`, all suites both modes, bench-ab, frames-ab, then main.

Queued behind that, each verified on its own branch:
- **work/shift-2-runtime 6b899fbd** (main + shift 2's four runtime fixes + 5a638433, their speed fix): bench 0.922,
  frames 0.987 against main, +1.5 KB. cycles 153/0 both modes; threads and default were running. Ruling: the runtime
  fixes go to main only together with 5a638433.
- **hook E's per-D union 9d4cfde3** (work/shift-2-hooke-union; merged into work/shift-2 83c0907a): its own READY TO
  MERGE after hook E lands. Pseudo off: cycles and threads byte-identical; the default byte check was running.
- **work/canon-cone f0cc2344** (the __Canon empty-cone miscompile: Solver.ConeOf plus a canonical-receiver rule;
  tests f596-f598, f598 is wrong on main): suites were running.
- **work/intern 217ff2a9** (WIP: string.Intern/IsInterned as .NET's pool): unfinished.
- **work/synchronized 477b77b7** (WIP, section 8).
- **ddc0f23** on work/shift-3-monitor: corrects main's 67e9d0e (MsReach sizes its mark bitmap after the park); main
  needs it too.
- host/run.mjs's memory-flag patch, posted as text in coord backlog 024936 (never committed).

Cleanup 2026-12-06: the branches already in main (uaf-spans, web-bindings, web-eventloop, web-http) are deleted, and the desk's local worktrees and local-only branches are gone (every local commit was on origin first; work/speed-dispatch's diverged local WIP 8f68d299 is saved as work/speed-dispatch-local-wip). After step 2, work/shift-2-acyclic, work/getting-started and work/web-ci can be deleted too.

## 2. Shift 1: compile caching and parallelism (work/shift-1 a1f04b6b)

Merged: store (piece 1), measure, the parallel import half (ImportExecutor, harness, tests 540-544; off by default),
and hooks for shifts 2, 3 and 4.

- **import (piece 2), work/shift-1-import 18b74c0e.** Last commit drops both gates at ImportCache.cs:125 (the store
  answers in any round; recorded reads decide; SymbolCodec.LoadsModules off makes an unloaded module a miss) and adds
  per-round stats and stale entries by first differing read. Not verified. design-lead-1's scratch test of the same
  change: byte-identical in all four modes, warm hello 0 misses, but little time saved on today's pipeline (lowering,
  solve and encode dominate) and warm rounds 3-5 slower than off. Left: the full suite off/cold/verify/warm; the stale
  breakdown (512 hello, 1303 bench); cold overhead (4-6%); why warm r0 is not faster. Then PIECE DONE.
- **parallel 5b, work/shift-1-parallel e07dc1a1.** SymbolLog buffering and LoweringWaves done on fakes (tests 545-547),
  reviewed, not merged. The real wiring waits on shift 6's single lowering; the five cold steps are in
  coord/shift-1-parallel/20261206-031606-impl-1-parallel.md.
- Shift 4's compile-time measurement (backlog 023313) was half done: sizes main vs shift 4 are hello 218,136 vs
  212,429 B, bench 561,526 vs 544,046, DiProbe 3,234,367 vs 3,167,119; times not posted. Method in
  coord/backlog/20261206-031612-impl-1-parallel.md.

## 3. Shift 2: uniqueness and reference counting (work/shift-2 83c0907a)

Merged: measure, acyclic (hook E; on its way to main), moves, borrows, 5a638433, work/shift-2-univ (shift 4's cone
hook), shift 4's item 5 sites (Summary Box, Groups Trackable Box, Borrows MayAlias), hook E's per-D union. Shares against
main equal except linked_list +1.5 points, frames collections +0.4, frames bigdrop +16.5. Core's facts are not yet
wired into the consumers.

- **core, work/shift-2-core 9812b5f2.** Byte check with owners off was half done (709 passed, 21 failed: f55x by
  construction, f144, f663, f664; the base half was running). Left: module cmp, default/checked/cycles/threads in both
  modes, 5-run self-build timing, PIECE DONE.
- **address sites:** designed by impl-2-core (coord/shift-2-hubs/20261206-025402-impl-2-core.md), step 1 approved
  (the rule plus R1-R3 in Groups.cs, switches IL2WASM_NO_ADDRESS_SITES / _BREAK, tests c591-c594). **Lost:** coding had
  just started; work/shift-2-address was never pushed. The TypeSets hook needs design-lead-5's OK.
- **hubs, work/shift-2-hubs f684bd9a.** cycles 163/0; checked fails only c738 (fixed by the runtime fixes); default
  checked not run. Then PIECE DONE.
- **arena 4b, work/shift-2-arena 18a0225a.** Steps 1-3 merged; step 4 (compile-time: groups whose tokens are all Local
  take no lock) was being lowered against t904. **Lost:** that lowering. It changes nothing on the self-compile until the
  Instr.Ref saturation (section 6) is fixed.
- **canon:** work/canon-cone (section 1). impl-2-canon's audit of __UniversalCanon-as-struct sites is in
  coord/shift-4/20261206-024518-impl-2-canon.md; its root is now fixed by shift 4's UniversalTemplateHook.
- **Borrows' token proof, work/shift-3-borrow-tokens b742262c** (WIP; shift 2's file, built by impl-3-handoff):
  ContainersLocal before the type-level keys, switch IL2WASM_NO_TOKEN_BORROWS, tests t645-t647; frames-threads borrowed
  loads 693 -> 746. Left: suites, stress on t600-t609 and t649, final commit, READY TO MERGE to design-lead-2.

## 4. Shift 3: threads (work/shift-3 fc1e03bb), ready except for the final run

All five pieces merged (bench, handoff with t292, monitor, tokens, counts) plus main 85f30ce3. t600-t649 pass, shipped
and checked. The thread-exit family (t035, t023, t022, t200, f129, t187) is fixed by 87a94ea (in work/shift-3) plus
ddc0f23 (on work/shift-3-monitor, not yet in work/shift-3): 0 failures in 40 runs each.

To READY TO MERGE (one session, about 2-2.5 h of machine time): merge ddc0f23; rebuild the framework; full suites
(threads, cycles, default) both modes; `node tools/threads-ab.mjs --rounds 5 main=origin/main branch=.` (targets in
SHIFT-3.md 5); bench-ab and frames-ab (expect a byte diff only in Monitor's exception messages); compile time on
frames-threads (budget 3%). Full list: coord/lead/20261206-031610-design-lead-3.md.

Open, not blocking: lock4 worst frames (WIP 409a5dec on work/shift-3-monitor: at most half the cores spin, unmeasured);
the site-token cap (WIP 82614a8a on work/shift-3-counts: one stderr line past IL2WASM_SITE_TOKEN_MAX; the self-compile
has 56-59k sites against a 60k cap, so raise it about 2x); counts' addendum (pchurn1 ratio); clone-token prediction
(WIP ed63ab5b on work/shift-3-tokens).

## 5. Shift 4: generics (work/shift-4 f9e143b8)

Merged: piece A (dictionaries), share phase 1 (f685-f693; families and dispatch cases stay inert until the shift 6
meeting commit, with work/shift-4-share-hooks 2b78c395), main 6e7e9cf8. Verified on the share merge: default 691/2
(f144, f62), cycles 88/0, threads 135/0.

- **univ (piece B), work/shift-4-univ 42f1182c** (WIP: IlContext.UniversalCallee). The Importer hooks are on
  work/shift-6 d36d17e. Still needed in shift 6's files: sizeof over a universal T (Importer ~1196), PureCalls Generics.*
  (~57), and a partial UniversalGenericsHook in IlCompiler (~1333); the hunks are in
  coord/shift-4/20261206-025428-impl-4-univ.md.
- **arrays (piece C), work/shift-4-arrays d893d21d.** Ruling (design-lead-4, 02:53): rule (a) stays; the +20 KB is
  refused, so the rank-generic md-array templates (one set of __Canon md functions reading the rank from the object;
  per rank only data) land in the GetType commit. **Lost:** the GetType commit itself was not pushed. Step 2 (value
  arrays over impl-4-univ's UniversalSizeOf) follows.
- **Open bug, backlog 024702:** a virtual call in shared canonical code over a run-time-made type throws
  PlatformNotSupportedException (repro in the item; test f694). Unclaimed.
- Phase 2 of share is parked until the lead's go.

## 6. Shift 5: self-host split by typed edges (work/shift-5 ea5a05e4)

All pieces merged (split, holder, reflect, delegates, roots). SHIFT-5.md 2.8 (a component tag per delegate object)
is proposed and approved in principle, gated on a measurement: is the self-compile's A->B witness after the per-D union a
split delegate? Steps: coord/shift-5-wide/20261206-031556-impl-5-wide.md step 3.

Two open problems, both blocking proof 3:
- **Out of memory.** The self-compile of ec0387b dies at the 12.5 GB cap after 2 solves (1214 s, 12.9 GB); c0bcfd5
  fitted (8 rounds, 8.7 GB). Bisect over work/shift-5's first-parent merges: 5f804f6, 9d6918e, f31cc4c, d10ef67,
  872db6a (was running), 9299240, 6e42133, f34ce9f, ec0387b, with tools/selfhost-bisect.sh on work/shift-5-proof3
  f25f31b1 (about 20 min each). Steps: coord/shift-5/20261206-031611-impl-5-reflect.md.
- **Instr.Ref saturation**, which makes all 10,530 constructed types Shared on the self-compile (every count atomic,
  every group locked). Cause found by impl-4-share (coord/lead/20261206-031458-impl-4-share.md): an `out var` local of
  reference type is address-taken, and TypeSets.cs:1503 returns Top for any taken local because the per-local key model
  is off by default (IL2WASM_LOCAL_KEYS != "1", TypeSets.cs:888). The store is StaticLoads.cs:74-76. design-lead-3
  recommends turning the local keys on by default after gating them (suites, determinism), plus a regression test (an
  `out var` object stored into a struct's object field in a List, reached by a worker; assert the "N of M constructed
  types shared" line). Not decided by design-lead-5 yet.

Also: c707 (work/shift-5-c707 a625f5c3) waits for design-lead-5's merge. impl-5-roots' full suite rerun of ec0387b
against main (backlog 023241) was running; its earlier counts missed shard 0.

## 7. Shift 6: one optimistic fixed point (work/shift-6 d36d17ea)

Merged: core's first pieces, main 85f30ce3, every shift 4 hook. The integration step was decided by design-lead-6:
values + idioms + core land together (values alone fails 776), then needs and reflect.

- **values, work/shift-6-values 28135659; idioms, work/shift-6-idioms 82292e19; core, work/shift-6-core 051e58cb.**
  impl-6-core had the three merged in a scratch tree with core-dispatch.patch and hunk 1 (the Engine part of
  core-native-ranges.patch): dataflow checks 96/0 both modes, 0 not monotone. **Lost:** that tree and both patches were
  never pushed; redo the merge and the dispatch and native-ranges changes. Also open for values: t021's DispatchFacts
  receiver rise (Contribute gives UnknownReceiver before a receiver is recorded), with a test.
- **needs, work/shift-6-needs aec97d94** (WIP): CoreMethod is a pure lookup under IL2WASM_DATAFLOW; 760-762 pass, 763
  waits for idioms. Its trial integration (values, core, idioms, reflect) was running and is lost. Open: Sccp.Bin does
  not fold `And(0, x)` / `Or(-1, x)` with a non-constant x (the compile-time-switch `&&` class).
- **reflect, work/shift-6-reflect e679001b** (WIP): typeof's Type.FromId argument as a range; ByRefOf and Make need
  Sccp's power-of-two mask fold and preallocated RuntimeType objects.
- Round-loop removal and parity with the rounds have not started. Gate: tools/dataflow-ab.sh (work/dataflow-ab
  8b935046) on needs' tree.

Unclaimed backlog items: FindBases nw-* rule (shift 2), PlainField immortal literals (023230), Type.MakePointerType
(025459), f694 (024702).

## 8. Task branches

- **work/synchronized 477b77b7** (WIP, web-bindings): [MethodImpl(Synchronized)] becomes lock's shape in
  EcmaMethodIL.Synchronized.cs; the concurrent Console repro is clean; f800, f801 pass. Left: t800/t801 rerun, a
  40-run stress, all suites, bench-ab, hello's size delta (not zero: SyncTextWriter now takes Monitor, as in .NET),
  final commit. Steps: coord/lead/20261206-031658-web-bindings.md.
- **work/sdk-rollforward 8d4b6c2d** (WIP): global.json's pin; CI's preview SDK is what it cannot accept (see
  coord/backlog/20261206-023447-impl-3-tokens.md).
- **work/shift-7 df9f6a9b**: the product shift's design, deferred.

## 9. Cross-cutting findings not yet routed

- f670_brotli fails in any container without Emscripten (CoreLib's Native step needs emcc). Either the test checks for
  the native library or setup installs Emscripten 3.1.56.
- Real bug: after an unhandled exception's message, the module traps (memory access out of bounds in finish,
  host/run.mjs:211) instead of exiting cleanly. Repro: f670 without native Brotli. In Rt.ReportUnhandled or exit code.
- The proof 3 profile (before the saturation fix): 83% of time in the memory runtime (arena 46%, counts 23%, locks
  6.4%), dispatch stubs 9.6%, the compiler's own code under 8%.

## 10. Stale branches (no activity since 2026-12-05 20:00, not in main)

nw-libraries, speed-churn, selfhost-perf, nw-corpus, proof4, docs-polish, nw-suts, frames-firstchance, size-code,
boundary-cost, size-hello, groups-arrays, linux-ci, nw-extract, speed-tree, speed-dispatch, rc-elision,
dynamic-reflection, proof5, speed-threads, speed-dispatch-local-wip. Several are in work/integrate-next (section 1, step 4); check before deleting.
