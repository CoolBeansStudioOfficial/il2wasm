# Shift 3: threads, the shared-heap protocol

Design lead: `design-lead-3`. Branch `work/shift-3`; pieces on `work/shift-3-<piece>`; coordination thread `shift-3`
(pieces: `shift-3-<piece>`). This file is the single source of truth for the shift. docs/SPEC.md is binding and is
not edited. The memory-model rules hold throughout: compile-time reference counting, no GC, no deferred frees, no
run-time shared bit, no run-time cycle walk beyond what exists, behaviour identical to .NET, deterministic bytes.

## 1. The problem, measured

### 1.1 How it was measured

Container: 4 vCPUs, 15 GB, Linux, .NET SDK 11.0.100, Node 24.22. Main at defd846 plus the host's `writeAll` fix
(2bb149ba from work/integrate, cherry-picked onto work/shift-3: without it `frames-threads.mjs` dies with EAGAIN on the
8-thread scenes, whose frame lists overflow a pipe). No Emscripten, so no NativeAOT column; the owner's rule
"threads must be faster than no threads" is il2wasm against il2wasm and needs none.

```bash
node tools/frames-threads.mjs --no-aot --runs 1 --plain private parts shared
node tools/frames-threads-quick.mjs tests/out/frames-threads/threads.wasm --runs 1 spin1 spin4 spin8
node --cpu-prof --cpu-prof-dir=DIR host/run.mjs MODULE SCENE; node tools/profthreads.mjs DIR 16   # IL2WASM_NAMES=1 build
IL2WASM_DUMP=Worker.Churn <IL tests> framework artifacts/framework threads.cs out.wasm          # the lowered body
IL2WASM_IL_THREADS_TRACE=1 IL2WASM_SITE_TOKENS_TRACE=1 IL2WASM_GROUPS_TRACE=1 ...                 # the escape facts
```

### 1.2 Numbers (ms per frame; one run each, the machine is noisy)

| scene | median | p99 | worst | wall ms | note |
|---|---|---|---|---|---|
| pchurn0 (no threads) | 0.128 | 0.262 | 1.74 | 463 | |
| pchurn1 (one worker) | **0.406** | 0.780 | 0.99 | 1462 | **3.2x slower than no threads with a single worker** |
| pchurn1, CoreLib plain (unsound upper bound) | 0.418 | 0.806 | 3.58 | 1562 | finer CoreLib sharing would not help |
| pchurn4 | 0.430 | 0.739 | 4.66 | 1753 | scales 3.34x (spin: 3.82x) |
| pchurn8 | 0.413 | 5.05 | 12.8 | 3178 | |
| ptree0 / ptree1 / ptree4 / ptree8 | 0.013 / 0.010 / 0.012 / 0.010 | | 1.2 / 0.8 / 2.1 / 12.1 | 68 / 113 / 179 / 300 | private trees are fine (local groups work) |
| shared0 (no threads) | 0.099 | 0.170 | 0.26 | 380 | |
| shared1 / shared2 / shared4 | **0.337 / 0.317 / 0.431** | 0.68 / 0.62 / 1.31 | 1.07 / 2.22 / **5.63** | 1341 / 1208 / 1721 | **handing work to threads is 3.4–4.4x slower than doing it** |
| spin1 / spin4 / spin8 (arithmetic only) | 0.83 / 0.42 / 0.42 | 1.03 / 0.92 / **4.88** | 2.7 / 3.8 / **8.9** | 646 / 673 / 976 | the machine itself |
| parts, churn (us): make / pass / drop | no threads 239 / 232 / 177, worker 362 / 231 / 233 | | | | |
| parts, tree (us): build / walk / replace / drop | no threads 234 / 22 / 545 / 0, worker 169 / 14 / 431 / 0 | | | | |

### 1.3 Where the time goes

1. **The 8-thread spikes are the scheduler, not il2wasm.** spin8 (no memory, no object) has a p99 of 4.9 ms and a
   worst of 8.9 ms on 4 cores; pchurn8 and ptree8 are within 1.5x of it. Frames at N > cores are bounded below by the
   OS time slice. The benchmarks must report spinN beside every N and the shift's frame target is "no worse than spinN
   plus 1 ms" (piece `bench`).
2. **pchurn on one worker: false sharing of strings by an allocation helper, paid with CAS-loop counts.** The lowered
   `Worker.Churn` (IL2WASM_DUMP) is identical in both builds except that the per-particle `p.Tag` retain/release pair
   (and the constructor's `Tag` store) is a call to `rt.retain`/`rt.release`, the atomic compare-and-swap loop, where
   the build without threads has an inline plain increment. WParticle and Worker are correctly local; the *strings*
   are shared: `_words` comes from `string.Split`, whose strings come from `FastAllocateString`, one allocation-site
   token for every caller in the program (MEMORY-IR 6.3, "what it does not separate"). The Jobs' labels
   (`s_labels`, also `Split`) are handed to workers, so every `Split` string is shared (the trace: "unknown-string field
   Job.Label of shared Job"; 1155 of 1280 site tokens shared). 2 CAS loops x 20,000 particles = the 0.28 ms.
   Also: the threaded build calls `rt.retain_plain`/`rt.release_plain` where the build without threads inlines the
   increment (speed-threads found the same: "plain counts inline").
3. **shared: Monitor is a global lock plus a thundering herd.** `Monitor.Mono.cs` keeps every object's lock state in
   one hash table under the **runtime lock** (the one lock of the allocator's slow paths, marks and groups); `Exit`
   at depth 0 and every `Pulse` call `Threads.WakeAll`, which bumps one global generation word and
   `Atomics.notify`s **every** waiting thread of the program, each of which retakes the runtime lock to look. Every
   uncontended `lock` exit is a futex syscall (shared1: 0.70 s system time in 1.38 s wall). Worker profile of shared1:
   `Monitor.Signal` 299 ms, `Threads.Block` 332 ms, `rt.load_retain` 83 ms, `rt.lock_enter` 61 ms, `WakeAll` 49 ms,
   against `Jobs.Process` 57 ms of real work. MEMORY-IR 6.6's claim that `lock(o)` on an unshared object becomes plain
   state-word updates holds for `System.Threading.Lock`, not for `Monitor`: a `lock` on any object takes the runtime
   lock in a threaded build.
4. **Shared slots: one 64-word lock table for every place.** `rt.load_retain`/`rt.store_ref` take one of 64 spin
   locks chosen by `(addr >> 2) & 63`, with no backoff and no wait: unrelated places collide, every lock is a cache
   line all threads write, and a holder preempted for a time slice makes the others spin through theirs (a spike
   source at N >= cores). The Jobs, their arrays and results are shared only because they pass through a queue,
   although at every moment exactly one thread holds each.
5. **Not the cause:** the allocator's thread-local pages (the churn's pass is the same speed on a worker; make and
   drop are +50%/+30%, from the shared `Tag` counts in the constructor and the destroy); private cycle groups
   (LocalStripe works: ptree1 is faster than ptree0); the main thread waiting in `Join` (it blocks: user time equals
   wall time on pchurn1).

So the cost is the protocol applied to objects that are not really shared (3 strings by a helper token, the queue's
Jobs by a handoff) and a shared protocol that is far more expensive than it needs to be (Monitor, CAS loops, the
place-lock table).

## 2. The design

Four changes, each decided at compile time per site; no run-time test of whether an object is shared.

### 2.1 Thread classes: Local < Sendable < Shared

The thread escape (Memory/Threads.cs) answers today "may another thread reach this object". It becomes a three-point
may-lattice per allocation-site token (2.2), still a monotone fixed point (every fact only grows; it fits shift 6's
optimistic engine as a cell per token):

| class | meaning | counts | its own slots (fields, elements) |
|---|---|---|---|
| `Local` | only the thread that made it ever reaches it | plain, inline | plain |
| `Sendable` | at every moment reachable from exactly one thread; it moves between threads only through a **handoff slot** (2.3), by a synchronizing exchange | plain, inline | plain |
| `Shared` | two threads may hold it at once | atomic (2.4) | the shared-slot protocol (2.4) |

A Sendable object pays nothing for the shared protocol: its counts and its fields are plain, exactly as a Local
object's. Only the handoff slot it travels through is special, and that slot needs no lock (2.3).

Why plain counts are sound for a Sendable object: while it sits in a handoff slot no thread holds it (the slot holds
its one count); the put is an atomic exchange (wasm atomics are sequentially consistent) and so is the take, so the
taker's take synchronizes with the putter's put, and everything the putter wrote to the object, plainly, is visible to
the taker. Two takers racing on one slot: the exchange gives the object to one of them and null to the other, so even a
racy program never has two threads holding it (memory safety for racy code, SPEC 4.5). A put over a slot that still
holds an object hands the old object to the putter, who then holds it alone.

### 2.2 Precise tokens through allocating helpers (heap cloning at fresh-result calls)

The site-token solve (Memory/SiteTokens.cs) is context-insensitive: every object a helper allocates (`FastAllocateString`,
`List<T>.Grow`'s array, `string.Split`'s strings and array, `Substring`, `Concat`, `ToArray`, `StringBuilder.ToString`)
has one token for all callers. New rule: a **call site whose result is isolated** (Memory/Groups.cs's `Iso`: a
structure made only of objects the callee created, none stored anywhere else before it returns; the solve already
computes fresh returns for `FreshParameter`) gets a **token of its own**, which stands for every object of that
structure. The callee's sites keep their tokens for the calls that are not isolated. One level of cloning per fresh
call, transitive through fresh pass-through returns (a method that returns a fresh call's isolated result is itself
a fresh-result method), capped by `IL2WASM_SITE_TOKEN_MAX` as today.

Effect on the benchmark: `_words` (Worker's `Split`) and `s_labels` (Jobs' `Split`) become different tokens; the
first stays Local, so pchurn's counts are plain.

### 2.3 The handoff proof

A **handoff key** is a slot key K (an instance field key, or an array element key of an exact array type) of Shared
containers such that:

1. **Every load of K is a take.** In the IR, a load `v = K[a]` followed in the same block by a store of null to the same
   address (the same base node and the same index node), with no call, no other load of K and no use of `v` in between.
   `Queue<T>.Dequeue`, `ConcurrentQueue` segments' `TryDequeue` slot clear, `Stack<T>.Pop` and `List<T>.RemoveAt` at the
   end have this shape. A take is lowered as `rt.take_ref(addr) -> v` (`i32.atomic.rmw.xchg addr, 0`) and the clearing
   store is dropped. Any other reachable load of K (`Peek`, an enumerator, `CopyTo`, `Contains`) disqualifies K.
2. **Every store of a non-null value into K is a put of a unique value.** The stored value is moved into the slot (no
   retain at the store), and, up the call chain, every argument it came from is the last use of a value that is
   **unique**: no slot holds the object (its token is stored into handoff keys only, and into nothing else) and the
   putting frame makes no other use of it. Fresh objects (`new Job { ... }` passed straight to `Put`) and fresh
   results (`Out.Put(Process(j))`) are unique. A put is lowered as `rt.put_ref(addr, v) -> old` (`i32.atomic.rmw.xchg`);
   `old` is released by the putter with the plain count when old's tokens are Sendable.
3. **Block moves of K** (`Array.Copy` in `Queue.SetCapacity`, `List.Grow`, `Rt.MoveRefs`) whose source array is dropped
   right after are lowered as per-element take-then-put (`rt.move_take(dst, src, n)`); any other copy out of K
   disqualifies K.

Then the closure of the escape (Memory/Threads.cs, `SolveTokens`) treats K specially: the tokens stored into K are
**Sendable**, not Shared, and the closure continues from them as Sendable. What a Sendable object's fields hold:

- an object stored there only while the Sendable object was not yet put (a construction store, a `Fresh`/`Iso` store
  of Memory/Groups.cs before the put) and stored nowhere else is Sendable with it (Job.Data's `int[]`);
- anything else keeps its own class (Job.Label's string comes from `s_labels`, a worker static: Shared). A Shared object
  held by a Sendable one is fine: its counts are atomic wherever they are taken.

If any condition fails, K is an ordinary shared key and its tokens are Shared, exactly as today. The proof is
whole-program and per key: no annotation, no name list, no run-time check.

**Thread start** is the same shape: the start delegate's closure is put by `Thread.Start` and taken by the worker. Stage
2 (after the queue case lands) treats a closure the creating thread no longer uses after `Start` as Sendable; a closure
the creator reads after `Join` (the benchmark's `checks`/`times` arrays) stays Shared.

**The seam with shift 2.** Uniqueness and last use are ownership facts. This shift consumes them through one
interface (2.5, `IOwnershipFacts`); until shift 2's inference lands, piece `handoff` implements it from today's
signatures (Solver, `Moves, last uses` 4.7) and Groups' `Fresh`/`Iso`/`FreshParameter`. When shift 2 lands, its
inference implements the interface and the handoff proof gains its precision without change.

### 2.4 A cheaper protocol for objects that really are shared

1. **Monitor: a lock per object, waits per waiter, no runtime lock.** The lock table keeps its address key (il2wasm's
   header has no sync word) but becomes a lock-free open-addressed table of entries `{ key, state, waiters }`, found
   and inserted by compare-and-swap, never under the runtime lock. `state` is a thin lock word: owner thread id and
   depth; `Enter` uncontended is one CAS, `Exit` uncontended one store. A contended `Enter` and `Wait` enqueue a waiter
   record of the thread's own (thread-static, reused) and `Atomic.Wait32` on **its own word**; `Exit` and `Pulse`
   notify only the waiter they hand the lock or the pulse to (FIFO, as .NET's longest-waiting pulse rule today). No
   global generation, no `WakeAll`, no syscall on an uncontended exit. An entry no thread owns and no thread waits on
   is the same as no entry (today's rule), so an object freed and another made at its address finds no stale state,
   with no hook in the destroy path. **Lock elision:** a `Monitor.Enter`/`Exit` whose argument is Local (2.1) lowers to the same state machine with
   plain loads and stores (an intrinsic the escape folds per site, as `Interlocked` on an unshared location is today):
   .NET's semantics (reentrancy, `SynchronizationLockException`, `IsEntered`) unchanged.
2. **Atomic counts without loops (measured option).** At a count site whose object's types are never a part, never an
   arena member and never group-local (`CountWithoutLoop`), retain is `c = atomic.load; if (c > 0) rmw.add 1` and
   release `c = atomic.load; if (c > 0 && rmw.sub 1 == 1) destroy`. Sound with today's immortal word -1: the caller
   holds a reference, so a positive count cannot reach 0 between the load and the rmw, and these types' words are only
   positive, 0 (dying, on its own thread) or -1 (DECISION 22:21: the immortal word stays -1; moving it would edit
   five other shifts' files for a load and a branch). On by default only if threads-ab shows it neutral or better
   overall at merge (first numbers: shared4 0.339 vs 0.406 better, lock2 0.717 vs 0.641 worse, rest neutral);
   `IL2WASM_NO_LOOPFREE_COUNTS=1` turns it off.
3. **Plain counts inline.** `rt.retain_plain`/`rt.release_plain` are inlined at the site as the build without threads
   does (port of work/speed-threads 39d39ef, which measured it).
4. **Place locks sized to the machine, with a real wait.** The table of `rt.load_retain`/`rt.store_ref` grows from 64 to
   1024 lines indexed by a multiplicative hash of the address (not `addr >> 2 & 63`, which maps an object's
   neighbouring fields to neighbouring locks and every 256th byte to the same one), and a waiter that spins 128 times
   then `Atomic.Wait32`s on the lock word with the holder notifying when the word says it has waiters. A shared slot
   that is a handoff key (2.3) takes no lock at all. (Measured design alternative, kept for stage 2 if the table still
   shows: the lock in bit 0 of the slot itself, which needs every reader of a shared key to mask it.)

### 2.5 Interfaces

```csharp
// Memory/Threads.cs (piece handoff): the classes. Replaces MayShareNode/MayShareField/MayShareElements/KeyMayBeShared,
// which become `!= ThreadClass.Local` / `== ThreadClass.Shared` wrappers during the migration.
public enum ThreadClass : byte { Local = 0, Sendable = 1, Shared = 2 }

public interface IThreadFacts
{
    ThreadClass OfNode(MethodDesc m, Node v);              // the join over the node's tokens
    ThreadClass OfContainersOf(FieldDesc f);                // the class of the objects that have this field
    ThreadClass OfElementsContainer(TypeDesc arrayType, bool exact);
    HandoffOp HandoffAt(MethodDesc m, Node site);           // None, Take, Put, MoveTake (2.3)
    Node? TakeClear(MethodDesc m, Node take);               // the clearing store lowering drops
    bool CountWithoutLoop(MethodDesc m, Node v);            // 2.4.2: never a part, member or group-local type
    bool MonitorLocal(MethodDesc m, Node lockArg);          // 2.4.1: lock elision (rule below)
    IdSet? TokensOf(MethodDesc m, Node v);                  // the node's site tokens (null: Top); for monitor's rule
    ThreadClass OfToken(int token);
}
// Lock elision's rule (agreed with impl-3-monitor): a Monitor site is elided only if every token of its argument is
// Local AND every Monitor site (Enter, Exit, TryEnter, IsEntered, Wait, Pulse, inlined or not) whose argument holds
// any of those tokens holds only Local tokens; otherwise an elided Enter could meet a table-based Exit. Count
// decisions may skip immortal tokens (SiteTokens.IsImmortalToken: literals, count -1); slot-sharing decisions may not.
public enum HandoffOp : byte { None, Take, Put, MoveTake }

// Memory/Handoff.cs (piece handoff): the proof's input from the ownership side (shift 2 implements it later).
public interface IOwnershipFacts
{
    bool ConsumesParam(MethodDesc m, int index);            // the callee takes the argument's count (moved in)
    bool UniqueLastUse(MethodDesc m, Node call, int arg);   // the argument is the last use of an object no slot holds
    bool IsFreshResult(MethodDesc callee);                  // the result is isolated (2.2 too)
    Node? TakeAt(MethodDesc m, Node load);                  // the overwrite that makes `load` a take, or null (APPROVED 1:
                                                            // shift 2 owns the analysis, OwnerFacts.TakeOverwrite; the
                                                            // interim detector in Handoff.cs is deleted when it lands)
}

// Memory/SiteTokens.cs (piece tokens): the clone tokens.
//   int TokenOfCall(MethodDesc caller, Node call)  -> a token for the isolated structure a fresh-result call returns (-1: none)
//   IEnumerable<int> SitesOfToken(int token)       -> for traces: the callee sites the clone stands for

// Runtime (pieces counts and monitor), all in the threaded build only:
//   rt.take_ref(addr) -> v                 i32.atomic.rmw.xchg addr, 0
//   rt.put_ref(addr, v) -> old             i32.atomic.rmw.xchg addr, v
//   rt.move_take(dst, src, n)              per element: put(dst+4i, take(src+4i)); old values released
//   rt.retain_add(o) / rt.release_sub(o)   2.4.2's loop-free atomic counts
//   Monitor: Boundary/Waits.cs  Waits.Park(ref int word, int expected, long ns), Waits.Unpark(ref int word)
//            (per-waiter futex; replaces Threads.WaitGeneration/WakeAll in Monitor; timers and joins keep theirs)
```

**The take seam with shift 2 (agreed with design-lead-2, coord/lead 21:31; SHIFT-2.md 5.7, work/shift-2 b72123e6):**

1. Shift 2 computes the take shape for every key, shared or not, and exposes it from the whole-program solve without a
   PlanContext: `OwnerFacts.TakeOverwrite(MethodDesc m, Node load) -> Node?` and
   `OwnerFacts.CallTakes(MethodDesc m, Node load) -> IEnumerable<(Node call, SlotRef slot)>` (the same memo as
   `BodyOwners`'). `IOwnershipFacts.TakeAt` forwards to it; piece `handoff`'s interim detector in `Handoff.cs` has the
   same signature and is deleted when shift 2 piece 1 lands.
2. Shift 2's planner plans a take (`LoadKind.Take`, `StoreKind.InitAfterTake`) when the key is not Shared, or when
   `IThreadFacts.HandoffAt(m, load) == HandoffOp.Take`. The planner asks `IThreadFacts` for sharing
   (`KeyMayBeShared` becomes `ClassOf(key) == Shared`).
3. Lowering: shift 2 piece 3 lowers takes on unshared keys as plain load and store; where `HandoffAt == Take` it calls
   `FunctionLowering.EmitTakeLoad(addr)` (piece `counts`, FunctionLowering.Threads.cs: the exchange) and emits nothing
   for the `InitAfterTake` store. A move store into a handoff key calls `EmitPutStore(addr, value) -> old`.
4. Verify.cs check 10 holds unchanged for both kinds.

**Inlined copies (DECISION, coord/shift-3-counts 22:31):** Ir/Inline.cs runs after the solve and copies sites into
callers; every copy of a handoff key's site must lower as its origin does (an exchange beside a place-locked load on
one key is unsound for racy programs). `Inline.OriginOf(Body, Node) -> (MethodDesc, Node)?`, filled in Splice and
composed for nested inlining (one isolated commit by impl-3-counts); `HandoffAt`/`TakeClear` resolve through it
(impl-3-handoff); a checked build fails compilation if a lowered access of a handoff key did not take the exchange
path. The exchange lowering is off by default (`IL2WASM_HANDOFF_LOWERING=1`) until this lands and t60x pass checked.

**Freeze (DECISION, coord/shift-3-handoff 22:16, for shift 1's parallel lowering):** `ThreadEscape.Freeze()`
(piece `handoff`) computes the closures, classes, handoff keys, worker statics and empty-array statics; shift 2's
`ProgramSolution.Freeze()` calls it after OwnerFacts. Nothing in ThreadEscape is filled during lowering afterwards;
`NoteGroupLocal` (a report for the tests) is a ConcurrentDictionary. Serial bytes unchanged.

IR shapes: none new. A take is an existing `LdElem`/`LdFld` node plus the following `StElem`/`StFld` of null; lowering
asks `HandoffAt` and `TakeClear`. A put is the existing store node. Monitor elision is an `[Intrinsic] bool
Rt.LocalLock(object o)` in `Monitor.Mono.cs`'s fast paths, folded per inlined site by lowering from `MonitorLocal`.

## 3. The migration

| Today | Replaced by | Piece |
|---|---|---|
| `ThreadEscape.MayShare*` booleans | `IThreadFacts` classes; the booleans are `!= Local` until every caller asks the class | handoff |
| `ThreadEscape.SolveTokens`'s closure through every shared slot | the same closure, Sendable through handoff keys | handoff |
| one token per helper allocation site | plus clone tokens at fresh-result calls | tokens |
| `CountFn`: `rt.retain`/`rt.release` (CAS loop) or calls to the plain ones | inline plain; loop-free atomic where `CountWithoutLoop`; the CAS loop only for parts/members | counts |
| `rt.load_retain`/`rt.store_ref` at every shared key | `rt.take_ref`/`rt.put_ref` at handoff keys; the place locks, 1024 lines, hashed, with waits, elsewhere | counts |
| `Monitor.Mono.cs` table under the runtime lock, `Threads.WakeAll` on every exit | lock-free per-object entries, per-waiter waits (Boundary/Waits.cs), elision for Local arguments | monitor |
| frames-threads without a machine baseline per scene; no A/B against main | spinN beside every N, a handoff scene and a lock-heavy scene, `tools/threads-ab.mjs` | bench |
| MEMORY-IR 2.4, 6.3–6.7 | rewritten for the classes, handoff keys and the protocol (design lead, at merge) | lead |

Order: `bench` and `tokens` and `monitor` and `counts` start at once (counts' handoff lowering behind
`HandoffAt == None` until `handoff` lands; its other parts need nothing). `handoff` starts at once against today's
facts through `IOwnershipFacts`. Every change has an off switch for measurement (`IL2WASM_NO_HANDOFF`,
`IL2WASM_NO_CLONE_TOKENS`, `IL2WASM_NO_LOOPFREE_COUNTS`, `IL2WASM_OLD_MONITOR`, `IL2WASM_PLACE_LOCKS=64`), as the
existing ones are.

## 4. The pieces

No two pieces own one file. Shared files outside the shift (`Lower/IlCompiler.cs`, `Lower/Phases.cs`: shift 6;
`Memory/Solver.cs`, `Plan.cs`, `Signatures.cs`, `Groups.cs`: shift 2; `Boundary/Runtime.cs` and `GroupLocks.cs`: shared,
only the lines named below) are not edited: a hook
there is asked for in the owner's thread. Each piece verifies with the full suites (default, `cycles`, `threads`,
shipped and checked) and the A/B tools before `PIECE DONE`.

### Piece `tokens`: clone tokens at fresh-result calls (2.2)

- Owns: `src/Il2Wasm/IL/Memory/SiteTokens.cs`, new `src/Il2Wasm/IL/Memory/CloneTokens.cs`.
- Tests: t610–t614 (thread programs whose output is unchanged; the IL tests' token report, `TokenReport`, asserts that a
  worker-private `Split`'s strings are not shared while a handed-over one's are).
- Depends on: nothing (reads Groups' fresh-return facts as they are).
- Done when: pchurn1's churn counts are plain (`IL2WASM_TRACE_PLAIN_COUNTS`), pchurn1 median within 10% of pchurn0,
  whole-compile time within 3% on frames-threads and the bench (the self-build never makes the token solve: over
  IL2WASM_SITE_TOKEN_MAX), the token solve's own time reported.

### Piece `handoff`: Sendable and handoff keys (2.1, 2.3)

- Owns: `src/Il2Wasm/IL/Memory/Threads.cs`, new `src/Il2Wasm/IL/Memory/Handoff.cs` (the proof and
  `IOwnershipFacts`'s implementation over today's facts).
- Tests: t600–t609: a queue under a lock (the bench's Channel), `ConcurrentQueue`, `BlockingCollection`, a racy queue
  without a lock taken from by two threads (memory-safe, every object freed once: the heap check), a put of an object
  the putter keeps using (must stay Shared), a Peek that disqualifies.
- Depends on: nothing to start; `counts` for the lowering of takes and puts (its tests run with both merged).
- Done when: shared1's Jobs, `int[]`s and results are Sendable (`IL2WASM_IL_THREADS_TRACE`), no test changes output.

### Piece `counts`: lowering of counts and slots (2.4.2–2.4.4, the take/put lowering of 2.3)

- Owns: `src/Il2Wasm/IL/Lower/FunctionLowering.Threads.cs`, `src/Il2Wasm/IL/Lower/Threads.cs`,
  `src/Il2Wasm/Wasm/RcFastPaths.cs` (the inline plain counts, already ported on work/shift-3), new
  `src/Il2Wasm/IL/Lower/Handoffs.cs` (the immortal word stays -1, so no edit in Runtime.cs).
- Tests: t615–t629: immortal objects shared by many threads (counts never reach zero), loop-free counts on strings and
  arrays raced by 4 threads (the heap check), place-lock contention with a preempted holder (8 threads on the place of
  one static), takes and puts once `handoff` lands.
- Also (lead DECISION, coord/lead 21:39): a module that runs no thread declares unshared memory. Set
  `WasmModule.MemoryShared = false` from Lower/Threads.cs for `IL2WASM_NO_THREADS` and for the build without threads
  (a program that reaches no `Threads.SpawnCore`); WasmModule.cs is not edited (the property is public). Confirm no
  `memory.atomic.wait32`/`notify` or other atomic instruction is reachable in such a build (a wait traps on unshared
  memory: check `EventLoop.Wait32` and the verifier's no-atomics rule, MEMORY-IR 8.1). Test (in t615–t629): a
  `--no-threads` module and a program without threads declare unshared memory and run. Hosts (web-bindings) read the
  flag; until this lands they behave as today.
- Depends on: `IThreadFacts` (stubbed: `HandoffAt == None`, `CountWithoutLoop` from Groups' facts directly).
- Done when: no `rt.retain_plain` call is left in a threaded build's hot loop; shared4's worst frame within spin4's
  plus 1 ms with `monitor` merged.

### Piece `monitor`: Monitor without the runtime lock (2.4.1)

- Owns: `src/Il2Wasm/Upstream/System.Private.CoreLib/Runtime/System/Threading/Monitor.Mono.cs`, new
  `src/Il2Wasm/Upstream/System.Private.CoreLib/Boundary/Waits.cs`, new `src/Il2Wasm/IL/Lower/MonitorElision.cs`.
- Tests: t630–t639: .NET's Monitor semantics (reentrancy, `SynchronizationLockException`, `Wait` timeouts, `Pulse`
  fairness to the longest waiter, `IsEntered`, a lock on a dying object then a new object at its address), a producer
  and consumer at volume, lock elision on a Local object (no atomic instruction in the method: the verifier's count).
  The existing t-programs that use Monitor (PLINQ's ordered merge among them) must pass unchanged.
- Depends on: nothing (elision asks `IThreadFacts.MonitorLocal`, stubbed `false` until `handoff` lands).
- Done when: shared1's system time under 5% of its wall time; shared1 faster than shared0 is the shift's bar (with
  `handoff` and `counts`).

### Piece `bench`: the threads benchmarks (1.3.1, 6)

- Owns: `tools/frames-threads.mjs`, `tools/frames-threads/*.cs`, `tools/frames-threads-quick.mjs`, new
  `tools/threads-ab.mjs`.
- Adds: spinN printed beside every N, with the target line "worst <= spinN worst + 1 ms"; N capped at the machine's
  cores unless `--oversubscribe`; a handoff scene (items made on one thread, freed on another, no lock: a
  `ConcurrentQueue`) and a lock-heavy scene (a shared `Dictionary` under `lock`, 4 threads); `threads-ab.mjs`: the
  threads scenes of two builds (main and the branch), alternated, each scene's median and worst with the ratio, as
  `bench-ab.mjs` does for the single-threaded benchmarks.
- Tests: t640–t649 (stress versions of the new scenes with a check of their output, run by the threads suite).
- Depends on: nothing.

## 5. Targets (the shift is done when, measured in a 4-core container against main)

- pchurn1 and ptree1 medians within 10% of pchurn0 and ptree0 (threads cost nothing when nothing is shared).
- shared1 at or below shared0's wall time, and shared2/shared4 below it (threads faster than no threads).
- For N <= cores, every scene's worst frame <= spinN's worst + 1 ms; for N > cores, reported, not a target.
- No benchmark of `bench-ab.mjs`/`frames-ab.mjs` slower; compile time within 3% (the extra token solve).
- Every suite green, shipped and checked; a build without threads has the same bytes as main's.

## 6. Risks

- **Handoff soundness.** The proof rests on "every load is a take" and "every put is of a unique value". A load of K
  the analysis does not see (a late import, reflection's `FieldInfo.GetValue`, an address of a K slot that escapes)
  must disqualify K: K is a handoff key only if no address of a K slot is taken and no late method touches K
  (`LateMethod` functions treat every key as Shared, as today). The racy-queue tests (t60x) run in checked mode, which
  poisons freed memory, under `tools/stress.mjs`.
- **Behaviour of racy programs.** The atomic exchange of a take is one interleaving of .NET's own load-then-store-null
  in which nothing is scheduled between the two; a put's exchange is one interleaving of .NET's store with the read of
  the old value it replaces. So every behaviour a racy program shows under il2wasm is one .NET's memory model already
  allows (the standard the owner's identical-behaviour rule needs).
- **Shift 2's inference** replaces the facts `IOwnershipFacts` reads; the interface is the contract (2.5). **Shift 6's
  engine** replaces the rounds: the classes are a may-lattice per token with monotone transfer, so they become cells;
  piece `handoff` keeps its solve inside `Memory/Threads.cs`, callable from either.
- **Monitor rewrite** touches every program with a `lock`. The old implementation stays behind `IL2WASM_OLD_MONITOR=1`
  for one merge, and the threads suite runs both.
- **Immortal encoding:** unchanged (-1), so no other shift's file is touched (2.4.2).
- **The scheduler bound** means the 8-thread figures on a 4-core runner cannot reach the 4-thread ones; the owner should
  know the official `bench.yml` numbers at 8 threads measure the runner.

## 7. Approval and prototype status

APPROVED by the lead (coord/shift-3, 21:26): five pieces as written; takes come from shift 2's analysis (`TakeAt`,
2.5); the racy-program argument as in 6; Runtime.cs's immortal readers are piece `counts`'s; the bar that matters is
shared2 and shared4 below shared0 (shared1 at shared0 is a stretch, reported either way). The take seam with
shift 2 is agreed (2.5) (OwnerFacts.TakeOverwrite without a PlanContext; the planner plans a take on
a shared key when `HandoffAt == Take`; lowering calls `EmitTakeLoad`/`EmitPutStore` from piece `counts`).

Prototypes on `work/shift-3` (container, lowest of 3 runs):

| build | pchurn1 median | pchurn4 median | shared1 median |
|---|---|---|---|
| main (+ host fix) | 0.402 | 0.430 | 0.318 |
| + inline plain counts (RcFastPaths port of speed-threads 39d39ef, on by default; `IL2WASM_NO_RC_FAST_PLAIN=1` off) | 0.403 | | 0.261 |
| + `IL2WASM_EXPERIMENT_LOCAL_IN=Worker.Churn` (unsound measurement: that method's counts plain, i.e. what clone tokens give the churn) | **0.164** | **0.174** | |
| pchurn0, no threads | 0.124 | | shared0 0.099 |

So clone tokens (piece `tokens`) plus inline plain counts take pchurn1 from 3.2x to 1.3x of no threads; the rest is
the allocation call (`Rt.AllocObject` where the build without threads inlines `rt.alloc36`), a follow-up for piece
`counts` after the first merge.

## 8. Decisions and follow-ups during implementation

Decisions (coord threads shift-3*, lead):
- **t649, a capture shared by every thread.** An empty token set for a reference that code computes is no evidence. It
  falls back to the type-level answer, and a canonical declared type filters nothing (piece handoff, 4e2e3a8). The root
  cause is shift 2's (`Solver.ConeOf(__Canon)` is empty, so every cast to a canonical type yields nothing). It goes to
  main on its own. The fallback stays as the net.
- **Immortal literals.** A string literal's token (count word -1, which every plain path leaves alone) does not make a
  count atomic: MayShareNode, and MayShareField/MayShareElements with `counts: true` for a held value's count. Slot,
  lock, place and region decisions keep the plain answer. t644 pins it.
- **Lock elision: option (a).** `IThreadFacts.MonitorLocal` over the whole-program set of Rt.LocalLock sites is sound,
  but it elides nothing today. Every LocalLock locks a parameter of Monitor's own entries, whose token set is the
  union of every lock in the program. Its tests are t638 (the experiment switch) and t648 (a Local object beside a
  Shared one at the same sites: never elided).
- **Finalizer-thread identity** (main 7aa9157d) is carried into the new monitor: the owner is
  `FinalizerThread.MonitorOwner()`, and a contended wait with no timeout calls `CheckBlock` first.
- **Arena locks** (about 7% of proof 3) go to shift 2's piece 4b, compile time only, using shift 3's `OfToken`/`TokensOf`.
  There is no run-time "one processor" check.

Follow-ups (backlog items, coord/backlog 02:32, unless noted):
- **Elision (b)**: lock entries found by pattern through forwarders, a twin of each lowered with LocalLock folded true,
  and the fold made at each direct call on the caller's argument set. It needs a hook in IlCompiler (shift 6). Build it
  once a profile shows Local locks matter. In a finalizer the local table is the interrupted thread's, so (b) must use
  MonitorOwner identity there or not elide.
- **lock2/lock4 worst frames** (piece monitor): open. Not met on the container; cause measured as preempted holders
  and tick-late wakes. Shift 3 merges with no Monitor policy change (lead, coord shift-3-monitor 04:10, 04:10:52). Counters on a877657, lock4, 4 cores, quiet: waiters were starved (handed their turn 350-430
  times in a row, losing it each time to the thread that had just let go), but bounding that (a direct hand after 1, 4
  or 16 lost turns, or after 500 us of waiting) was never clean on every scene in threads-ab --rounds 5 (best, K=4:
  within noise; others cost lock2's median up to 1.34x or shared4's 1.37-1.44x). What stays at about 10 ms: the
  holder preempted for 2-3 ms inside a microsecond lock (12-17 times a run) and sleepers woken a scheduler tick late
  (3.4-4.4, 6, 8 ms) on a PREEMPT_NONE, NO_HZ_IDLE kernel; spin4 never sleeps and never meets either. A cap on
  spinners (tried twice) costs the median. So section 5's "worst <= spinN worst + 1 ms" is not met by lock2/lock4 on
  this kernel. Next: lock4/spin4 through bench.yml's threads job on GitHub's Windows runner after shift 3 lands (the
  integrator); if the worst frames hold there, it reopens as work: losing 350-430 turns in a row is a fairness bug on
  any kernel, and .NET's Lock bounds barging. t650-t653 pin Monitor's contended paths (reentry, TryEnter timeouts,
  Wait/Pulse beside bargers, Enter(o, ref taken) with exceptions).
- **Clone tokens:** predict span and address turn-offs so round 1 needs no second solve (impl-3-tokens).
- **The token solve on the self-compile:** not made today (99,376 sites past the 60,000 cap; one stderr line says so).
  With the cap at 250,000 it costs about 2x the ordinary type sets per round (20.7 s against 9.7 s in round 1, 3.5 GB
  allocated, about 1 GB held through lowering), roughly 20% of the self-compile, so the cap stays (impl-3-counts,
  coord shift-3-counts 04:28). Ways down, none built: clone prediction removes the second pass (about -45%); solve once,
  in the last solving round; a demand-driven closure. Its value there waits on the Instr.Ref saturation fix (local keys).
- **IlCompiler.PlainField:** the immortal-literal rule for struct field counts (shift 6).
- **Allocation classes in the threaded build:** closed, not worth it. The threaded allocation share equals the single build's
  (pchurn 2.18% against 2.13% of busy time), and a per-thread hot table's ceiling is under 1% (impl-3-handoff, backlog 02:38).
- **Borrows' thread proof:** use the container's tokens instead of the type-level KeyMayBeShared (shift 2). Measured:
  no pchurn1 gain; the value is precision elsewhere (frames-threads borrowed loads 693 -> 746 of 1921). Built as
  Analyzer.ContainersLocal (impl-3-borrows, approved by the lead as Borrows.cs's lender). Gated follow-up: admit a
  Sendable container when no handoff op falls inside the borrow's interval (refused in this cut).
- **pchurn1's remaining gap** (1.33x with every churn count plain): per born particle, the release of WParticle.Tag's
  old value and the destroy's Tag release are atomic only because of immortal literals. They are fixed by the
  `counts: true` callers in piece counts. The rest is the allocation call.
