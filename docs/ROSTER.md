# Roster: eight sessions, every shift, no owner input

From 2026-12-06 03:50 UTC, eight cloud sessions work through the whole plan without the owner starting or stopping
anything. Sessions are not replaced between shifts: when a session runs out of work in its shift, it takes the next
piece below. The lead watches the board and decides anything this file doesn't.

State at the start: docs/HANDOFF.md. Rules: docs/AGENTS.md (all of it still applies).

## 1. The order

| Phase | Shift | Done when |
|---|---|---|
| A | 3: threads | shift 3 on main, plus its follow-ups |
| B | 5: self-host split (proof 3) | the self-compile fits again; proof 3's table posted (SHIFT-5.md 1.2); 2.8 decided by its gate |
| C | 2: uniqueness and RC | core, hubs, address sites, arena 4b on main; runtime fixes landed |
| D | 4: generics | univ (B) and arrays (C) on main; f694; MakePointerType |
| E | 6: one fixed point | values+idioms+core, needs, reflect on main; parity; round-loop removal |
| F | 1: compile caching and parallelism | import cache PIECE DONE and landed; parallel 5b wired on shift 6's single lowering |
| G | 7: product | docs/PRODUCT.md section 4, from `work/shift-7` df9f6a9b |

Phases overlap: a session that runs dry in phase A takes a piece from phase B while A finishes. At most two phases
are active at once; a session never takes a piece from a phase two ahead.

## 2. Roles across phases

- **integrator** stays the integrator for every phase.
- **design lead:** the session named `design-lead-3` becomes the next phase's design lead when its shift is READY TO
  MERGE: it posts as `design-lead-5`, then `design-lead-2`, `design-lead-4`, `design-lead-6`, `design-lead-1`,
  `design-lead-7`. While the previous shift still has open follow-ups, it keeps reviewing those too.
- **implementers:** the other six. Each keeps its session but takes a new name per piece: `impl-<shift>-<piece>`
  (for example `impl-5-oom`).

When a session changes name or shift:
1. Push and post `STATUS: <old name> checkpoint` (as AGENTS.md's checkpoint rule).
2. Post `CLAIMED: <piece id> as <new name>` in thread `roster`, to `lead,design-lead-<n>`. The first claim wins: read
   `roster` before you claim.
3. Stop the old watcher (TaskStop) and start `bash ../coord/watch.sh <new name> shift-<n> <design-leads|implementers>`.
4. Read the piece's sources (named below) and start.

## 3. The pieces, in claim order

Branch names and cold steps are in docs/HANDOFF.md. Test ranges: take the range named here, or ask the design lead.

### Phase A, shift 3 (running)

Running now: final verification (design-lead-3), lock4 frames (impl-3-monitor), site-token cap and addendum
(impl-3-counts), Borrows' token proof then clone tokens (impl-3-borrows), Synchronized then Intern (impl-3-sync), local
keys (impl-3-localkeys), unhandled-exit trap, f670 and Type.GetType generic names (impl-fixes).

### Phase B, shift 5 (design lead: `design-lead-5`)

- **B1 `impl-5-oom`:** the self-compile runs out of memory since c0bcfd5. Bisect work/shift-5's merges (HANDOFF 6),
  find the cause, fix it. Needs a 16 GB container; if yours is smaller, measure with a lower cap and scale. Tests
  c810-c819.
- **B2 `impl-5-proof3`:** once B1 fits: proof 3's table (SHIFT-5.md 1.2, `tools/selfhost-naot.mjs`), and the
  self-compile's "N of M constructed types shared" line with local keys on (A's impl-3-localkeys).
- **B3 `impl-5-tags`:** the 2.8 gate (HANDOFF 6; `coord/shift-5-wide/20261206-031556-impl-5-wide.md` step 3). If the
  witness is a split delegate, implement SHIFT-5.md 2.8 (Groups.cs is shift 2's: lent by the lead; Runtime.cs and
  Delegate.Mono.cs: the lead lends). Tests c820-c829.
- **B4 `impl-5-suites`:** merge c707 (work/shift-5-c707), main, and run shift 5 against main, every suite both modes;
  bench-ab, frames-ab; then the design lead posts READY TO MERGE.

### Phase C, shift 2 (design lead: `design-lead-2`)

- **C1 `impl-2-core`:** core's verification and PIECE DONE (work/shift-2-core 9812b5f2; HANDOFF 3), then wire core's
  facts into the consumers as SHIFT-2.md says.
- **C2 `impl-2-address`:** address sites step 1 (design `coord/shift-2-hubs/20261206-025402-impl-2-core.md`, approved:
  the rule plus R1-R3 in Groups.cs, IL2WASM_NO_ADDRESS_SITES / _BREAK, tests c591-c594). The TypeSets hook: the lead
  approves while shift 5's lead is busy.
- **C3 `impl-2-hubs`:** hubs' default checked run and PIECE DONE (work/shift-2-hubs f684bd9a).
- **C4 `impl-2-arena`:** arena 4b step 4 (compile-time: groups whose tokens are all Local take no lock), against t904
  and a new test; measure on the self-compile once local keys are on.
- **C5 `impl-2-findbases`:** no FindBases rule is needed (f720, f742, f760, f761 and f16 pass on main 2e37cb3, integrator 05:02), but the four nw tests live only on work/nw-corpus, nw-suts and nw-libraries: bring them to main (tests only, numbers kept unless they clash), verified both modes; READY TO MERGE to the integrator. Small: take it between other pieces.

### Phase D, shift 4 (design lead: `design-lead-4`)

- **D1 `impl-4-univ`:** piece B (work/shift-4-univ 42f1182c); the three shift 6 sites
  (`coord/shift-4/20261206-025428-impl-4-univ.md`) as partial methods.
- **D2 `impl-4-arrays`:** piece C's GetType commit with rank-generic md-array templates (design-lead-4's ruling
  `coord/shift-4-arrays/20261206-025349-design-lead-4.md`), then step 2 (value arrays).
- **D3 `impl-4-dispatch`:** backlog `coord/backlog/20261206-024702-design-lead-4.md` (virtual call in shared code over
  a made type; f694).
- **D4 `impl-4-pointers`:** backlog `coord/backlog/20261206-025459-impl-4-arrays.md` (Type.MakePointerType).
- **D5 `impl-4-share`:** share's shift 6 meeting commit (work/shift-4-share-hooks 2b78c395) once phase E's core lands;
  phase 2 only on the lead's go.

### Phase E, shift 6 (design lead: `design-lead-6`)

- **E1 `impl-6-core`:** redo the merged state (values 28135659 + idioms 82292e19 + core 051e58cb, with the dispatch and
  native-ranges changes that were lost; HANDOFF 7), verify both modes, PIECE DONE; design lead merges values, idioms,
  core in one step.
- **E2 `impl-6-values`:** t021's DispatchFacts receiver rise, with a test; Sccp.Bin's And(0,x)/Or(-1,x) fold; the
  power-of-two mask fold.
- **E3 `impl-6-needs`:** needs (work/shift-6-needs aec97d94) after E1; 763.
- **E4 `impl-6-reflect`:** reflect (work/shift-6-reflect e679001b); preallocated RuntimeType objects.
- **E5 `impl-6-parity`:** parity with the rounds on every suite in dataflow mode (`tools/dataflow-ab.sh`), then removing
  the round loop.

### Phase F, shift 1 (design lead: `design-lead-1`)

- **F1 `impl-1-import`:** import cache (work/shift-1-import 18b74c0e): suite off/cold/verify/warm, stale breakdown,
  cold overhead, PIECE DONE.
- **F2 `impl-1-parallel`:** parallel 5b's wiring on shift 6's single lowering (steps in
  `coord/shift-1-parallel/20261206-031606-impl-1-parallel.md`).

### Phase G, shift 7: product (design lead: `design-lead-7`)

From `work/shift-7` df9f6a9b and docs/PRODUCT.md section 4: distribution (NuGet package, prebuilt framework,
templates), browser loader and publish, dev loop, `.d.ts`, platforms, docs. Publishing needs no credentials: the owner set up nuget.org Trusted Publishing (repository CoolBeansStudioOfficial/il2wasm, workflow `release.yml`, environment `production`; repository variable `NUGET_USER` exists), and SHIFT-7.md's `release.yml` matches it. Use the owner's logo, `IL2Wasm Logo.svg` at the repository root, for the package icon (a PNG made from it), README and docs. The one owner step: a release happens only when the owner pushes a `v*` tag; no session pushes one. The design lead splits it into pieces when phase F is under way.

## 4. Never stuck

If no piece is claimable for you: review a PIECE DONE nobody has taken, measure (bench-ab, frames-ab, threads-ab) a
branch about to merge, or ask the lead in thread `roster`. The lead answers questions addressed to `lead`, approves
designs, lends files of paused shifts, and settles conflicts.

## 5. Machine time is the bottleneck (lead's rule, 05:05)

A full verification (default, cycles, threads, shipped and checked) takes 1-2 hours in one 4-core container. With
eight sessions, that is what stalls the flow, so:

1. **Overlap your own work with your suites.** Once your suites are running, start your next piece (claim it in
   `roster` now, not after PIECE DONE): read, design, write code. Build or run its tests only on cores your suites
   leave free (shard your suites to leave one core, or cap the second job). You keep both names until the first piece
   lands.
2. **Split long verifications across containers.** Whoever needs a full run of a commit (the integrator, a design
   lead) may post `VERIFY: <branch> <commit> <suite> shard i/n` items in `backlog`, one per shard. Any session whose
   own suites are not running claims one, builds that commit and runs `IL2WASM_SHARD=i/n` both modes, and posts the
   counts and failures. Four containers turn a 1.5-hour run into about 25 minutes.
3. **Phase B starts now**, not when shift 3 lands: B1 (the self-compile's out-of-memory) is machine-heavy and long;
   the first session with free machine time claims it.
4. **Trust branch runs at merge.** The integrator runs the full set once on the merged batch, not again per branch,
   and a design lead re-runs only the suites a merge can change.
