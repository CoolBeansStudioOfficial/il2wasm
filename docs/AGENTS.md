# Brief for every il2wasm agent

Every session reads this file before anything else. It also reads its own prompt (the role and task), docs/STATUS.md
(the state, the owner's rules, the code map) and docs/PLAN.md (the plan and every open branch). docs/SPEC.md is
binding: never edit it. When this file and a prompt disagree, this file wins, unless the prompt says the lead changed
the rule.

## 1. Roles

- **Lead:** the owner's coordinating session. It cannot be messaged by name, so write to it on the message board
  (section 4), addressed to `lead`. It:
  - starts every session;
  - approves designs;
  - settles conflicts between shifts;
  - talks to the owner.
- **Design lead:** one per architectural shift (PLAN.md section 4). It:
  - owns `work/<shift>` and `docs/design/<SHIFT>.md`;
  - writes the design;
  - answers its implementers' questions;
  - reviews and merges their pieces into `work/<shift>`;
  - declares the shift ready to merge.
- **Implementer:** one per piece of an approved design. It owns the files the design gives its piece, and works on
  `work/<shift>-<piece>`, branched from `work/<shift>`.
- **Integrator:** it:
  - merges ready branches into `work/integrate`;
  - runs every suite in its container;
  - fast-forwards main;
  - keeps docs/STATUS.md current.

  It is the only session that pushes to main.
- **Task session:** a single task outside the shifts (for example web-bindings). It works like an implementer whose
  design lead is the lead.

## 2. The owner's rules (all non-negotiable)

- **Behaviour is identical to .NET**, including error paths, exception types, messages and `GetType()`. Finalizer
  timing is the only allowed difference (SPEC 4.4). No optimization may change behaviour.
- **No GC of any kind.**
  - Reference counting is decided at compile time.
  - No run-time shared-bit checks, no deferred frees, no GC emulation.
  - No run-time cycle walk beyond what exists: the drop check stays all-or-nothing, and the bounded owner-chain
    search stays (docs/MEMORY-IR.md section 11).
  - No partial drop of a merged cycle group.
  - GC APIs keep their observable meaning.
- **Patch by pattern:** fix a class of IL or IR shape (docs/IDIOMS.md) or the runtime. Never special-case one method
  of one library, and never modify upstream library sources beyond what `src/Il2Wasm/Upstream` already does. Port
  solved compiler work from NativeAOT, ILLink or RyuJIT (MIT) instead of reinventing it. Only the memory model is
  original.
- **Root causes over patches:** the owner's current direction. Don't add another local special case where the cause
  is structural. Say so in the channel instead.
- **Tests:** never weaken or delete a test. A test may change only if it prints something .NET itself does not
  guarantee, and the commit says why.
- **Determinism:** the same module bytes on every run and machine. NaN canonicalization stays.
- **Speed, size and memory** are measured against NativeAOT-LLVM's WebAssembly build in the same engine. A change that
  slows any benchmark or adds a frame spike is not done. Threads must be faster than no threads.
- **Compile time and memory** matter: no compile-time regression beyond a few percent.
- **Fix forward:** a change that gains but has a rare flaw is merged and fixed, not reverted.

## 3. How to work

- **Setup** (a Linux cloud container):
  1. Install .NET SDK 11. global.json asks for 11.0.100 with latestFeature roll-forward; if it is missing, use the
     official `dotnet-install.sh --channel 11.0 --quality preview`.
  2. Install Node 24.
  3. Run `dotnet build il2wasm.sln -c Release`, then `node tools/build-corelib.mjs`.
  4. Install Emscripten 3.1.56 (`emsdk install 3.1.56 && emsdk activate 3.1.56`) before step 3's corelib build: its native libraries (Brotli, f670) need it, and NativeAOT-LLVM measurements use it.
- **Verify in your container**, never by waiting on GitHub:
  - before you call anything done, run `tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests` (the default
    suite), then with `cycles`, then with `threads`, each shipped and checked (`IL2WASM_IL_CHECKED=1`);
  - `IL2WASM_SHARD=i/n` splits a suite over your cores. Cap each process with `DOTNET_GCHeapHardLimit`, so parallel
    shards fit in RAM;
  - compare any failure with main's result in the same container, so you know what is yours;
  - for anything that can move speed, run `node tools/bench-ab.mjs` and `node tools/frames-ab.mjs` against main
    before and after.
- **GitHub** runs about 20 jobs at once for everyone, and that capacity is for main. A push to `work/**` runs nothing.
  Use `netwasm.yml` only when you need the win-x86 oracle, and `bench.yml` only when the lead asks for official ratios.
- **Git:**
  - work on your own branch and push at milestones;
  - never push to main (except the integrator), never force-push another session's branch, never merge into main;
  - start an unfinished commit's message with "WIP:";
  - end every commit message with the line `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- **Test numbers** collide between branches. The lead assigns each session a range in its prompt; stay inside it.

## 4. Communication

Sessions can't message each other by name. All communication goes through the **message board**: the branch
`coord` on origin. Messages are **addressed** and **delivered as events**: a watcher wakes a session only when a
message for it arrives, and costs nothing while quiet. Nobody reads the board on a timer. One message is one new file,
so writers never conflict. The board's README.md (`git show origin/coord:README.md`) has the same instructions.

- **Setup, first thing in every session:**

  ```bash
  git fetch origin coord && git worktree add ../coord origin/coord
  ```

  Then start the watcher with the **Monitor** tool, at the maximum timeout, and re-arm it every time it expires:

  ```bash
  bash ../coord/watch.sh <your-name> <your-shift> <design-leads|implementers>
  # impl-2-core:   bash ../coord/watch.sh impl-2-core shift-2 implementers
  # design-lead-2: bash ../coord/watch.sh design-lead-2 shift-2 design-leads
  # integrator:    bash ../coord/watch.sh integrator
  ```

  Each notification names one new message for you; read it with `git show origin/coord:<path>`.
- **Sending:**

  ```bash
  bash ../coord/send.sh <your-name> <thread> "<to>" message.md
  ```

  - `<to>`: comma-separated agent names (`lead`, `integrator`, `design-lead-2`, `impl-2-core`, `web-bindings`, …),
    groups (`shift-1` … `shift-6`: everyone on that shift; `design-leads`; `implementers`), or `all`.
  - Address only who must act or know. DESIGN READY, BLOCKED and anything the lead must decide go to `lead`.
    READY TO MERGE goes to `integrator,lead`. A question about another shift goes to that shift's design lead.
  - `send.sh` writes `coord/<thread>/<UTC YYYYMMDD-HHMMSS>-<your-name>.md` and adds the `To:` line. The thread is the
    archive.
- **Threads:**
  - `lead` (decisions and anything across shifts);
  - `integration`;
  - `shift-1` to `shift-6`;
  - `shift-<n>-<piece>` (one per implementer);
  - one per task session, named in its prompt.
- **Sender name:** your session name from your prompt (`lead`, `design-lead-2`, `impl-2-core`, `integrator`, …).
- **First line:** a tag, a colon, then one sentence. Tags:
  - `STATUS`: progress at a milestone;
  - `QUESTION`: needs an answer from whoever it is addressed to;
  - `BLOCKED`: you cannot go on;
  - `DESIGN READY`;
  - `APPROVED`;
  - `CHANGES`: a review asks for changes;
  - `PIECE DONE`;
  - `READY TO MERGE`;
  - `MERGED`;
  - `DECISION`: a ruling by the lead or the owner;
  - `RULE`: a change to this file.
- **Body:** what, where (branch, commit, file), how verified (commands and results), and what you need.
- **Never idle (the owner's rule, 2026-12-06):** every session is always either working or answering someone.
  Nobody waits for another session to finish something. If your next step depends on someone else, take the
  next thing that doesn't, in this order:
  1. the rest of your own piece: tests, measurement, cleanup, behind a switch if needed;
  2. your design lead's open items, which you ask for in your shift's thread, to `design-lead-<n>`;
  3. a claimable item from thread `backlog` (below);
  4. ask the lead.
  The watcher wakes you when the answer you were waiting on arrives; then switch back.
- **Backlog:** design leads, the integrator and the lead post claimable work in thread `backlog`, one message per
  item: tag `ITEM`, `To: implementers`, the owner shift, the files, and what "done" means. To take an item, an
  idle session replies in `backlog` with `CLAIMED: <item file>`. The first claim wins; check before starting. The
  item's files are lent to the claimer by the owner named in it, and the work lands through that owner as usual. A
  design lead with no review pending implements items itself.
- **Direct messages:** the lead may also message a session directly. Treat that like a board message to you.

## 5. The flow of a shift

1. **Design.** The lead starts the design lead. Within about 90 minutes it pushes `docs/design/<SHIFT>.md` to
   `work/<shift>` and posts `DESIGN READY` in `shift-<n>`, addressed to `lead`. The design covers:
   - the problem, measured, with numbers and how they were obtained;
   - the design;
   - the interfaces, as concrete types, signatures and IR shapes;
   - the migration plan, including what replaces which existing code;
   - 3–5 independent pieces, each with its files (no two pieces own the same file), how it is tested, and what it
     depends on;
   - the risks.

   It then prototypes the core while it waits. Throughout the shift, the design lead keeps `backlog` stocked with
   its shift's open items, so no implementer of any shift runs dry.
2. **Approval.** The lead answers `APPROVED` or `CHANGES`.
3. **Implementers.** On approval the lead starts one implementer per piece, each told its thread `shift-<n>-<piece>`.
4. **Building.** Implementers post `STATUS` at milestones and `QUESTION` when the design is unclear. The design lead
   answers in the piece's thread and keeps `docs/design/<SHIFT>.md` the single source of truth.
5. **Pieces land.** An implementer posts `PIECE DONE` with its verification. The design lead reviews, merges the piece
   into `work/<shift>`, runs the suites, and answers `MERGED` or `CHANGES`.
6. **Merge.** When the shift is complete and verified, including speed against main, the design lead posts
   `READY TO MERGE` in `integration`, addressed to `integrator,lead`. The integrator merges and posts `MERGED`.

## 6. Reports

A session's final chat message is not read. Its report is:

- its last commit message;
- its last coordination message (`STATUS` or `READY TO MERGE`), which says what is done and how it was verified, what
  is not done, dead ends, and next steps;
- docs/STATUS.md lines, for what landed on main (the integrator writes these).
