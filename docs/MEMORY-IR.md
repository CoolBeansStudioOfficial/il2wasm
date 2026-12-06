# il2wasm's memory model on the IR

This is the memory model as the compiler implements it: ownership, cycles, threads and the optimizations that feed them,
on the IL front end's SSA IR (`src/Il2Wasm/IL`), as one whole-program analysis. The code is in `src/Il2Wasm/IL/Memory`
(the analysis), `src/Il2Wasm/IL/Lower` (what lowering does with it) and
`src/Il2Wasm/Upstream/System.Private.CoreLib/Boundary/Runtime.cs` (the run-time half). Current test results and figures
are in docs/STATUS.md. The binding spec is docs/SPEC.md sections 4, 5 and 7. Where this file and the code disagree, the
code is right and this file is wrong.

The planner is on by default. `IL2WASM_MEM_NAIVE=1` selects the naive baseline (every reference owned, every argument
retained on entry; `Ir/Ownership.cs`), which the removal of counts is measured against. `IL2WASM_MEM_PLAN=1` is accepted
and does nothing.

The owner's standing rules for this model (docs/STATUS.md lists them all):

- reference counting is decided at compile time only: no run-time shared bit, no run-time "is this shared" test for
  borrows;
- cycles have no run-time walk; the fallback keeps its drop check and a bounded owner-chain search (section 11);
- behaviour must not differ from .NET (finalizer timing excepted, SPEC 4.4), and NaN canonicalization on float stores
  stays (SPEC 7);
- threads must pay for themselves; compile time matters.

Literature is cited as **R** (docs/research/rc-literature-review.md, recommendations R1 to R11) and by the file names in
docs/research/rc-literature-notes/.

---

## 0. The short version

1. **One fact lattice per value and per site, on the existing IR.** It is defined in section 2. The IR (`Ir/Ir.cs`) keeps
   its shape. Facts live in side tables indexed by `Node.Id` or by dense ids.
2. **One monotone, saturating, whole-program fixed point** (`Memory/Solver.cs`, `TypeSets.cs`, `Signatures.cs`,
   `Groups.cs`, `Threads.cs`). Every fact is a **may-set that only grows**; the must-facts (a borrow holds, a proof
   holds, a site is thread-local) are read off the final solution as emptiness tests. The solution is unique and does
   not depend on worklist order.
3. **After the fixed point, each method is planned in OSSA form** (`Memory/Plan.cs`). Every counted value is Owned
   (consumed exactly once on every path), Guaranteed (a borrow whose root outlives it) or Trivial. The plan goes through
   the IR inliner with local re-canonicalization (`Memory/Canon.cs`) and the **ownership pairing verifier**
   (`Memory/Verify.cs`) before lowering.
4. **Cycles.** Proofs take stores and types out of the group machinery; part pairs (a child with a back reference to its
   owner) are counted by a protocol that needs no group; the run-time group structure in `Runtime.cs` is the fallback
   for what is left (section 5).
5. **Threads.** A static thread-escape fact decides plain or atomic counts, plain or locked reference slots, plain or
   atomic `Interlocked`/`Volatile` accesses and group locking. There is no run-time mode bit. A program that never
   reaches `Threads.SpawnCore` has no atomics at all (section 6).
6. **Rulings applied.** Calls lend by default and hand ownership over when the callee keeps running after its own last
   use of the argument (4.3). Finalizers run inline at the last release (5.5).

---

## 1. Where it lives

### 1.1 Files

| File | Holds |
|---|---|
| `IL/Memory/Pipeline.cs` | the planner's switches (naive or planned, inliner, verifier) and `PlanContext` |
| `IL/Memory/Facts.cs` | the lattice types (section 2), dense ids, interned bit sets, `MethodPlan` |
| `IL/Memory/Summary.cs` | the per-method local summary built from a `Body`, `ImportedMethod`, `IReachHost` |
| `IL/Memory/Solver.cs` | reach and dispatch, the whole-program solution (`ProgramSolution`): Mods, release effects, escape |
| `IL/Memory/TypeSets.cs` | per-key type sets (2.6) |
| `IL/Memory/Signatures.cs` | ownership signatures, the call rule, variants (section 4) |
| `IL/Memory/IntrinsicSignatures.cs` | what each intrinsic may write |
| `IL/Memory/Borrows.cs` | speculative borrows, path keys, the two proofs, flips (4.6) |
| `IL/Memory/Plan.cs` | the per-method OSSA plan |
| `IL/Memory/Canon.cs`, `IL/Ir/Inline.cs` | the IR inliner and the re-plan after each step (3.7) |
| `IL/Memory/Verify.cs` | the pairing verifier (8.1) |
| `IL/Memory/Groups.cs`, `StoreKinds.cs` | type graph, cycle capability, proofs, part pairs, store kinds (section 5) |
| `IL/Memory/Threads.cs`, `SiteTokens.cs` | thread escape (section 6) |
| `IL/Memory/InitStores.cs`, `FrameObjects.cs`, `Immortals.cs`, `RedundantLoads.cs`, `Idioms.cs` | smaller rules read by the plan |
| `IL/Lower/FunctionLowering*.cs`, `Groups.cs`, `Parts.cs`, `Threads.cs`, `Finalizers.cs`, `Filters.cs`, `RcStats.cs` | what lowering does with the plan |

### 1.2 The phases

`IlCompiler` runs rounds (`Lower/IlCompiler.cs`, `Lower/Phases.cs`). Each round is three phases:

```
ReachPhase   Solver.Root(entry, exports, the earlier rounds' seeds); Solver.Reach()
             each reached method is imported (importer, SCCP, import with the decisions) and summarized;
             nothing is lowered. Edges: direct calls, constructors, ldftn/ldvirtftn, static constructors a use may
             start, constructed types with their finalizers, slots x constructed types (rapid type analysis)
SolvePhase   ProgramSolution = Solver.Solve(); facts are solved when first asked for;
             Signatures.Compute(solution)
LowerPhase   per method, in the order it is reached from main:
               plan: Plan.Build; then Inline.Step / Canon.Run while a site is inlined, RedundantLoads; Verify.Check
               lower: FunctionLowering reads the MethodPlan
             then GenerateLate: destroy functions per type (finalizer, group and part steps), dispatch stubs,
             arena support
```

Lowering reaches things the IR does not show: the runtime helpers generated code calls, a type's activation, attribute
factories. Such a method is a **late import**. It is outside the solution (`ProgramSolution.Covers` is false; `Facts`
gives the top), so a plan treats it as an unknown callee. The methods lowering imported late and the types it constructed
that the IR did not show seed the next round's reach phase.

The rounds are the outer loop: `ImportFacts` (`Ir/ImportFacts.cs`) re-imports bodies with the decided branches removed,
and a smaller body gives smaller summaries. `Reach/ProgramFacts.cs` collects a round's facts and `Reach/RoundFacts.cs`
carries them to the next (unwritten statics, constant arguments, return values, field value sets, slot implementations).
Only the encoded round runs the inliner and what follows it (`PlanContext.FinalRound`); earlier rounds plan without it. `IL2WASM_IL_ROUNDS` bounds the rounds;
`IL2WASM_IL_SOLVE_ROUNDS=1` or `2` replaces whole rounds by solve-only rounds up to the facts' fixed point, then one
whole round. All bodies of a round are held from the reach phase to their lowering; `IL2WASM_MEM_REIMPORT=1` keeps only
the summary and imports the body again at lowering (less memory, more time).

A program that reaches `Threads.SpawnCore` is compiled again as the threaded build (`Ir.Constants.Threads`, `Lower/
Threads.cs`); a program that starts no thread is compiled once and has no atomic instruction.

---

## 2. The lattice

All facts are indexed by dense ids: `MethodId` (stable order by metadata identity), `NodeId` (`Node.Id` within a body),
field, element, static and ref-slot keys (`MemKey`, of `KeyKind` `Field`, `Elem`, `Static`, `Slot`, `Var`, `Private`), type ids, and
site ids. Sets are sorted `int[]` that are interned, so equal sets share storage and compare by reference. Every join
is monotone, commutative, associative and idempotent.

### 2.1 Per value: ownership (OSSA)

Only values that carry counts take part (`Kinds.Counted`: `VK.Ref`, or a `VK.Struct` with references).

| Fact | Meaning |
|---|---|
| `Trivial` | holds no count: null, a constant, `LdStr` (strings are immortal literals), an object proven Persistent (2.5) |
| `Owned` | holds +1. Consumed exactly once on every path that does not end in a dead end: by a move into a consuming use, or by a `Release` |
| `Guaranteed(path)` | holds no count; valid while its root is live and the path from the root is not written (2.2). Its uses lie inside the root's live range |

This is Swift's OSSA (R2).

- Forwarding operations keep the operand's kind without a count: `CastClass`, `IsInst`, `Unsafe.As`, and a phi whose
  inputs are all of one kind.
- Interior-pointer operations (`LdFldA`, `LdElemA`, `Unbox`, spans made from a reference) need a Guaranteed or Owned
  base. The base set is `Ownership.FindBases`, with one fix: a `Ptr` phi's bases are the join of its inputs' (7.3).

A dead-end block needs no releases. Dead ends are `Unreachable` and a call to a method whose summary says it never
returns. An exception that reaches an export is caught and reported (SPEC 6.2), so a `Throw` is **not** a dead end.

### 2.2 Per value: borrow source path

`BorrowPath = (Root, Steps)`. `Root` is `Arg(i)` (guaranteed by the caller's convention), `Val(n)` (an Owned SSA value
of this body), `Static(k)`, or `Var(slot)` (an IL local held in the frame). `Steps` has at most `MaxSteps` = **3**
entries, each `Field(f)` or `Elem(T)` (Lobster's prefix rule, R3).

- A value from a longer path, or from anything that is not a path, is a **generic** value and is always `Owned`.
  Lobster's generic borrow is unsound.
- A path is invalidated by a write to any of its keys: `Field(f)` by a store with key f, `Elem(T)` by a store into any
  `T[]` element, `Static(k)` by a store to k, `Var(slot)` by a `VarSt` to the slot or a write through an escaped `LocA`.

### 2.3 Per site: allocation

`AllocKind` is `Virtual`, `FrameOwned` or `Heap`.

| Fact | Meaning | Lowering |
|---|---|---|
| `FrameOwned` | a `newobj` of a class whose constructor keeps `this` in, with no finalizer, at most 256 bytes, used only as the base of field loads and stores, comparisons, branches and its own counts, never stored, passed, returned, thrown, cast or carried by a phi (`Memory/FrameObjects.cs`) | `Rt.InitFrameObject(a, size, typeId)` on the shadow stack with an immortal header; the plan's release of it at its last use releases its children. `IL2WASM_NO_FRAME_OBJECTS=1` turns it off |
| `Heap` | anything else | `Rt.AllocObject` / `AllocArray`, or the arena variant for a cycle-capable type |
| `Virtual` | scalar replacement | not implemented; nothing sets it |

### 2.4 Per object: thread escape

`ThreadClass` is `Local < Sendable < Shared`, per allocation-site token (`Memory/Threads.cs`, `Memory/Handoff.cs`,
docs/design/SHIFT-3.md 2.1). **Local** objects are reached by one thread only. A **Sendable** object is reached by more
than one thread, but at every moment by one: it moves between threads only through handoff keys (6.4), where every load
is a take and every store is a put of a unique value. **Shared** objects may be reached by two threads at once. The
answer is by token in a threaded build (6.3), per field key and static, and by constructed type where no token set
exists. `IThreadFacts` (`OfNode`, `OfContainersOf`, `OfElementsContainer`, `TokensOf`, `OfToken`, `HandoffAt`,
`MonitorLocal`) gives the classes. The older booleans (`MayShareNode`, `MayShareField`, `MayShareElements`,
`KeyMayBeShared`) are `!= Local`: until the lowering of Sendable lands (piece counts), a Sendable object is lowered as a
Shared one. `IL2WASM_NO_HANDOFF=1`: no Sendable, the classes as before shift 3.

### 2.5 Groups and owner chains

- **Persistent**: a `static readonly` field whose only store is one store in its type's static constructor outside any
  loop, with no address taken and no reflection `SetValue` reached (`ProgramSolution.Persistent`). A release of a value
  read from it frees nothing, and a store of such a value is `StoreReason.Persistent` (it cannot close a cycle that .NET
  would free). Objects a static constructor made at compile time are immortal data (docs/PREINIT.md).
  `Memory/Immortals.cs` does the same for an object the entry method makes once and holds to its end (a count of -1,
  left out of the groups graph; `IL2WASM_IMMORTAL_ROOTS=0` turns it off). `IL2WASM_NO_PERSISTENT=1` turns the first off.
- Per type: cycle capability (the type lies on a cycle of the type graph after the proofs removed edges, 5.1).
- Per slot, an edge kind (`EdgeKind`): `Down` (owning), `Up` (a part's back reference), `Part`, `Inside` (may close a
  cycle), `Outside` (cannot).
- Per value, a chain position `Below(v, d)`: read out of v by d owning field reads.

### 2.6 Per value: receiver types and constants

- `TypeSet`: the exact constructed types a value, parameter, result, field, static, element or ref slot can hold. It is
  capped at `TypeSet.Cap` = **64**; past the cap it saturates to `Cone(declared type)`, every constructed subtype. The
  solve is flow- and context-insensitive (`Memory/TypeSets.cs`).
- `Val`: SCCP's lattice (`Reach/Sccp.cs`): Top, Const, NonNull, Typed, Bottom, and Range (integer ranges, off unless
  `IL2WASM_RANGES=1`).

### 2.7 Per site

The plan (`MethodPlan` in `Facts.cs`) has one table per kind of site: `Counts` (`CountKind` `Elided`, `Plain`, `Atomic`),
`Stores` (`StoreKind`, 5.3), `Loads` (`LoadKind`: plain or `rt.load_retain` for a shared slot, 6.5), `Accesses`
(`AccessKind` for `Interlocked`/`Volatile`/`volatile.`, 6.6), `Allocs`, `Args` (`ArgConv` `Lend`, `HandOver`,
`KeepAlive`, 4.3), `Callees` (the `Variant` a call uses, 4.4) and `Categories` (`RcCategory`, 9.1). A table left unset
lowers as the naive plan does.

### 2.8 Per method: `MethodFacts`

- `Mods`: the keys the method may write, transitively, with a `Wild` bit for raw pointers or a `ref` of unknown target.
- `ReleaseEffects`: the `Mods` of every destroy and finalizer the method's releases can run (3.6).
- `ParamEscapes`: how each parameter escapes. Only the plugin context reads it today; frame objects use their own
  simple rule (2.3).
- `Signature`: the ownership signature (section 4).
- `NotFresh` (`FreshReturn` is its absence): the ways the returned value may be held elsewhere.
- `BorrowReturn`: the path the result is borrowed from (getters, `return this`).
- `MayReturn` (`NeverReturns` is its negation), `MayThrow`, `RunsFilters`.
- `ObservesLifetime`: the method reads a weak handle, a `DependentHandle` or `GCHandle` target, or calls `GC.KeepAlive`
  (Swift's lexical-lifetime barriers, inverted).

---

## 3. The fixed point

### 3.1 Orientation: everything starts at its bottom and only grows

| Component | Bottom | Grows by |
|---|---|---|
| reachable methods | the roots (`Main`, exports, plugin and state exports, the seeds of earlier rounds) | call edges from executable blocks |
| constructed types | none | `NewObj`, `Box`, `NewArr`, activation, `TypeOf` |
| `TypeSet` / `Val` | empty (Top) | joins from definitions |
| `Mods`, `ReleaseEffects` | empty | stores, calls, releases |
| path writes per borrow | empty | `Mods` of everything in the borrow's interval |
| thread escape | not shared | roots (6.2) and stores into shared objects |
| type-graph edges, proof violations | empty | stores |
| ownership demand per parameter | `Lend` | uses that store the parameter, the call rule, reached overrides |

Every must-fact is the emptiness of a may-set read at the end: a borrow holds if its path-write set is empty and its
base is not shared; a proof holds if its violation set is empty; a type is acyclic if its component is trivial. Because
every component only grows and each transfer function is monotone, the iteration reaches the **least** fixed point,
which is unique.

Two places look non-monotone:

- **Dispatch-group signatures and reachable overrides.** An override that becomes reachable can only add demand;
  nothing becomes unreachable inside one solve. A relaxation happens only between rounds.
- **Saturation.** A `TypeSet` over the cap becomes `Cone(declared)`, a function of the declared type alone, so
  saturating on arrival gives the same result as saturating on final size.

### 3.2 What the solve computes

`Facts(m)` solves on first use: local `Mods` from the summary's stores, `Wild` for raw stores, `calli`, delegate
`Invoke`, an uncovered callee or an intrinsic whose effects are not declared (`IntrinsicSignatures.cs`); closed over the
call graph (Tarjan, callees first, each component to its fixed point; virtual calls through the solution's `Targets`),
with `MayThrow` and `ObservesLifetime`. `DestroyEffects` (3.6) is per type. The type sets, signatures, groups and thread
escape are separate whole-program passes over the same reached bodies. An element or ref-slot store follows
RefStores' rule: a `ref T` is any slot of type T, raw pointers are `Wild`, and `Unsafe.As` makes every reference type
alias.

### 3.3 Termination

Every component is a finite lattice: reachable methods, `TypeSet` (capped, then one step to Cone), `Val` (height 4; a range widens to Bottom after a few steps),
`Mods` (bounded by the keys), signature demand (height 3), type-graph edges (bounded by type pairs). Generic
instantiation is bounded as elsewhere: instantiations are reached only from executable code, under the type system's
recursion guards.

### 3.4 Rounds

The reach and solve phases subsume what a round's facts record (`RoundFacts`: `WrittenStatics`, `Args`, `Returns`, `Fields`,
`Implementations`, `ConstructedClasses`, `Aliased`). Because the solve is optimistic and SCCP marks executable only what
it proves reachable, a re-import adds nothing semantically; it only shrinks bodies. The rounds remain for that reason and
for what lowering alone reaches (1.2). `IL2WASM_IL_SOLVE_ROUNDS` is the compile-time shortcut (1.2).

### 3.5 Determinism

- Iteration is over sorted ids. No `Dictionary`/`HashSet` enumeration order reaches output.
- `MethodId`, type ids and keys are assigned in a stable order by metadata identity (`IdTable.StableOrder`,
  `StableKey.Of`), never by arrival.
- The solution is the unique least fixed point, so it does not depend on worklist order. `PureCalls` keeps
  order-dependent answers out of its shared memo (`Reach/PureCalls.cs`).
- Variant functions are named by stable keys (`|own<mask>`, `|lend`, `|retborrow`).
- `tools/determinism.sh` checks the module hashes (SPEC 7).

### 3.6 Release effects

A release can run code: destroy a whole owned subgraph, run finalizers (inline, 5.5), clear weak handles. So a borrow
is only safe across a release if the release's possible effects do not write the borrowed path. This applies to every
release in the interval, including the release of an unrelated value.

`DestroyEffects(T)` is the join of `Mods` and `ReleaseEffects` over the finalizers reachable below T (a bit set per
constructed type, a least fixed point) and over the weak-handle table's `OnDestroy`/`OnFinalize` when `ObjectMarks` is
in use. A type with no finalizer anywhere below it and no marks has no effects beyond freeing its own fields: freeing
never writes a live object's field, so a borrow from a live path cannot be invalidated by it. A type whose subgraph can
reach a finalizer whose `Mods` is `Wild` makes every release of it a barrier for speculative borrows (4.6).

Generated runtime functions have fixed summaries: `rt.destroy` is `DestroyEffects` of the type, dispatch stubs the join
over their implementations, `rt.retain_contents` writes nothing, and the arena functions write only runtime-private
words, which are not program keys, plus the `DestroyEffects` of what they can free.

### 3.7 Inlining and devirtualization

- **Inlining is after the fixed point**, in `Ir/Inline.cs`, on planned bodies. A callee of at most `Inline.Budget` = 24
  nodes (twice that for `[AggressiveInlining]`) is inlined, with a per-caller growth cap. Callees with exception
  regions of their own, frame variables, `localloc`, a struct parameter they write, `NoInlining`, synchronized methods,
  methods that observe lifetimes, expanded intrinsics and recursion are not inlined. Struct arguments and results are
  inlined only for structs with no references. The header of `Inline.cs` lists the rest and the switches
  (`IL2WASM_NO_IR_INLINE`, `IL2WASM_INLINE_BUDGET`, `IL2WASM_NO_INLINE_STRUCTS`, ...).
- **Devirtualization** in the inliner: a virtual or interface call whose receiver is an object made in the same body has
  exactly one target. Guarded devirtualization is `Ir/GuardedDevirt.cs`.
- **Re-canonicalization after each step** (`Memory/Canon.cs`): `Inline.Step` strips the caller's counts, splices the
  callee in, and Canon plans the body again with the global solution unchanged (the same `Plan.Build`). The planner then
  sees one value, the caller's, live across the inlined code, so the callee's entry retain and last-use release cancel,
  and no release moves later than the planner puts it.
- Canon never moves a release later. A release may move earlier across operations that cannot observe the free. An
  observer is a call whose summary has `ObservesLifetime`, a weak or handle read, a pointer use of the object, or a call
  that may run a finalizer that does any of these. This is why Joisha's later decrements are not adopted (section 10).
- The WASM back end's `Wasm/Inliner.cs` keeps running after lowering, when the counts are final.

### 3.8 Switches

SPEC 5: every optimization has a switch and a test, and a rule's `*_BREAK` twin deliberately breaks it so its test shows
it fails. Only the common ones are listed; the header comment of each file names its own (grep `IL2WASM_` in
`src/Il2Wasm/IL`).

| Switch | Turns off |
|---|---|
| `IL2WASM_MEM_NAIVE=1` | the whole planner: `Ownership.Run`, the baseline |
| `IL2WASM_NO_SPEC_BORROWS` (and `_FIELD_`, `_ELEM_`, `_STATIC_`, `_VAR_`, `_LOCAL_BORROWS`) | speculative borrows |
| `IL2WASM_NO_HANDOVER`, `IL2WASM_NO_OWNED_ENTRY` | the call rule's hand-over; owned-entry variants |
| `IL2WASM_NO_BORROW_RETURN` | borrowed-return variants |
| `IL2WASM_NO_FRAME_OBJECTS` | `FrameOwned` allocation |
| `IL2WASM_NO_INIT_STORES`, `IL2WASM_NO_INIT_ONLY` | known-null old values at stores; init-only keys |
| `IL2WASM_NO_GROUPS` | the whole cycle analysis (no type is cycle-capable) |
| `IL2WASM_NO_CHAIN_PROOFS`, `_DOWN_STORES`, `_FRESH_STORES`, `_ISO_STORES`, `_CONSTRUCTION_EDGES`, `_OWNED_ARRAYS`, `_TYPESET_HUBS` | each proof of 5.2 |
| `IL2WASM_NO_PARTS`, `IL2WASM_NO_PART_LISTS` | part pairs and part lists |
| `IL2WASM_NO_PERSISTENT` | persistent statics |
| `IL2WASM_NO_THREAD_ESCAPE`, `IL2WASM_NO_SITE_TOKENS`, `IL2WASM_NO_LOCAL_GROUPS`, `IL2WASM_NO_LATE_SHARED` | thread escape; its site tokens; local groups; late functions' sharing (6.3, 6.7) |
| `IL2WASM_NO_IR_INLINE` | the IR inliner |
| `IL2WASM_NO_SCCP` | SCCP |
| `IL2WASM_VERIFY=1` | on, not off: the pairing verifier in a shipped build |

Break twins include `IL2WASM_SPEC_BORROWS_BREAK`, `IL2WASM_INIT_ONLY_BREAK`, `IL2WASM_SELF_STORES_BREAK`,
`IL2WASM_HANDOVER_BREAK`, `IL2WASM_BORROW_RETURN_BREAK`, `IL2WASM_DOWN_BREAK`, `IL2WASM_FRESH_BREAK`,
`IL2WASM_ISO_BREAK`, `IL2WASM_PARTS_BREAK`, `IL2WASM_PART_LISTS_BREAK`, `IL2WASM_REVERSAL_BREAK`.

---

## 4. Ownership signatures and the call rule

### 4.1 What a signature says

For a method m, `OwnershipSignature` holds `Params[i]` (`Lend` or `HandOver`, with `HandOverReason`s `Stores`,
`KeepsRunning`, `Group`, `Indirect`, `Large`) and `ReturnBorrow` (the borrowed-return path, or null for an owned
result). `this` is parameter 0.

| `Param[i]` | Meaning |
|---|---|
| `Lend` | m only borrows i. The caller keeps its count and releases after the call if the call was its last use |
| `HandOver` | m wants i owned. Either m takes its count at a last use (a store, a return, a throw, a box, or a pass to a callee's `HandOver` parameter: reason `Stores`), or m keeps running after its own last use of i (`KeepsRunning`, 4.3) |

A signature (the **demand**, `Signatures.Demand`) is computed from the IL of **every** method reached, with no hand lists:
program code, stock libraries and CoreLib alike. It is a least fixed point over the call graph. The only hand-written
signatures are the intrinsics' (`Memory/IntrinsicSignatures.cs`, what each may write; the list is
docs/CORELIB-INTRINSICS.md). Imports and P/Invokes lend all their arguments, because marshalling copies them;
`[UnmanagedCallersOnly]` exports take no references. The runtime's own methods get no owned variants: their C# was
written for callers that keep every argument alive, and they read objects through raw addresses the plan does not
follow.

### 4.2 Defaults

- **Every method's own function (`Variant.Entry`) has the all-`Lend` convention**: inside it each parameter is
  `Guaranteed(Arg(i))`, with no retain on entry and no release at exit, and the result is owned (SPEC 4.1). That is what
  every caller that is not a planned IR call site assumes: generated code (`rt.destroy`'s finalizer calls, dispatch
  stubs, a delegate's `Invoke`, activation), late imports, virtual and interface sites. A `HandOver` convention exists
  only in an owned variant.
- A method outside the solution keeps the naive retain on entry, as its callers may be generated code.

### 4.3 The call rule (SPEC 4.1 "Calls (owner)")

At a direct call site, for each counted argument value v passed to a parameter i of the target:

1. **v is not at its last use**: `Lend`. The caller keeps v. If the chosen entry takes i owned, the caller emits one
   `Retain` before the call (`KeepAlive`).
2. **v is at its last use and the parameter is `Lend`**: the caller releases v right after the call returns.
3. **v is at its last use and the parameter is `HandOver`, v is the caller's own count** (not a borrow, not a load from a
   field or element) and the call goes to an owned variant: the count moves into the call (`Node.Moves` bit). The callee
   releases v at its last use, or stores it.

**`KeepsRunningAfter(m, i)`** makes a parameter that m does not store `HandOver`. It is true when, in m's CFG, some path
from a last use of parameter i to an exit passes a loop header, or a call that is not inlined there (or is inlined but
runs long itself) and is not a cheap intrinsic. Exceptional exits count. An inlined call and a cheap intrinsic are not
further calls. The rule covers `this` and structs with references. It is monotone: more reached code can only add calls.
It covers the motivating case: `Run(world)` stops using `x` early and then loops for the whole game.

A `HandOver` parameter is owned by the callee, so no write during the call can free it: this rule needs no borrow proof.

### 4.4 Variants and the size caps

`HandOver` costs a retain at non-last-use sites, so a method with a `HandOver` parameter gets **variants** (`Variant`,
named by `Suffix`): the Entry (all `Lend`), an owned variant `|own<mask>` (bit i set: parameter i owned, `this` = 0),
and a borrowed-return variant `|retborrow`. Variants are created after the solve and change no may-fact: the code is the
same and only count placement differs. A variant is called only from a planned direct site (a `Call`, or a `NewObj` of a
class that is not a string or a delegate); virtual and interface sites use the Entry.

The caps (`Signatures.SmallMethod` = 25 IR nodes, `MaxEnumerated` = 4):

- a method of at most 25 nodes gets an owned variant for every non-empty subset of its `HandOver` parameters (up to four
  such parameters; past that, the full mask and the single-parameter masks);
- a larger method gets one owned variant, the all-`HandOver` mask.

`ChooseVariant` picks per call site. With nothing handed over it picks the borrowed-return variant if the method has one,
else the Entry. Otherwise it picks the small method's variant for exactly the handed-over mask, or a larger method's
all-`HandOver` variant, only where `Pays` says the operations saved (2 per handed-over parameter the callee stores) are
at least those added (2 per `KeepAlive`). Size decides, never executed counts (Q9). `IL2WASM_OWNED_VARIANT_ALWAYS=1` is the
old unconditional choice, for the cost rule's test.

**Borrowed-return variant.** For methods whose summary is `BorrowReturn` (getters, `return this`, indexers that return an
element of a field array), `|retborrow` returns without a retain. A call site treats the result as
`Guaranteed(path of the argument + steps)` subject to 4.6's proofs and flips to owned where a proof fails. The method's
own Entry retains (Q4, SPEC 4.1).

Constant-argument specialization is separate: SCCP's interprocedural `Val` covers it.

### 4.5 Dispatch groups

A virtual or interface call site's group is its target set (`ProgramSolution.Targets`: the implementations over the
receiver's `TypeSet`, not every override of the slot). `GroupDemand` is the join of the targets' demand (`HandOver` >
`Lend`); a target that lends where the join hands over adds reason `Group`. Such sites call the Entry today, so a group's
join is reported and does not change lowering. Delegates and `calli` call the Entry.

### 4.6 Speculative borrows with flip-on-write (R3)

Every counted load (`LdFld`, `LdElem`, `LdSFld`, `VarLd` of a frame variable whose address is never taken, `LdInd` through
a path-known address) and every `BorrowReturn` call result starts as `Guaranteed(path)`. Values that come through one
another (a phi, its external input and the self-derived chain that feeds it back, as in
`for (n = head; n != null; n = n.Next)`) form one **group**, decided as a whole over the union of their live ranges and
keys. A value read out of a group is a child group, decided after its parent; if the parent flipped, the child is
re-rooted at the parent's (now Owned) value. Intervals are by `Ownership.Liveness`, which includes exceptional
successors, def excluded and last use included.

A group stays Guaranteed when **both proofs** hold. Otherwise every member **flips** to `Owned`, with one `Retain` at the
definition (Lobster's `FlipSpeculative`). SPEC 4.1 "Retroactive owners": behaviour never changes, only cost.

**Proof 1: no write to the path during the interval.**

- No `StFld`/`StElem`/`StSFld`/`VarSt`/`StInd` in the body with a key that may alias a path key. Aliasing is type-based:
  fields by typical definition, element keys by castable element types, a `ref T` slot by castable T, raw pointers wild.
- Exception: a **self-store**, a store of the group's own value (`Borrows.StoresOwnSlot`). The store retains the new value
  before it releases the old one, so the uncounted load stays safe. It holds only while the load is the group's only
  reader of the key and the group has no phi: another read, or a phi that may carry one (a list reversal
  `next = n.Next; n.Next = prev; prev = n; n = next`: `prev` is a phi of `n`), may be the very value the store displaces
  and releases, whose count was that slot's. That is a write to the path and the borrow flips (test
  `tests/Il2Wasm.IL.Tests/CyclePrograms/c217_reverse_borrowed_next.cs`).
- No call in the interval whose `Mods ∪ ReleaseEffects` hits a key or is `Wild`, counting the static constructors the
  call may start.
- No release in the interval whose `DestroyEffects` hits a key (3.6), explicit or implied at a last use or a store's old
  value.
- `FilterMods` when the group is live into a handler (7.2).
- The root stays alive: `Arg(i)` by the caller's convention; `Val(n)` live over the whole interval (the plan extends n's
  live range to the borrow's last use, `Plan.Keep`, unless a release would move across an observer, 3.7: then flip);
  `Static(k)` not written; `Var` not written, not address-taken, not written by a filter.
- Init-only keys (`InitOnlyFields`' rule: the IL `initonly` flag and only the constructors of its own type write it)
  need no write check.

**Proof 2: no other thread can write the path.** The program reaches no `Threads.SpawnCore`, or every step key is
init-only, or the thread-escape fact says the path's keys are not shared. There is never a run-time shared test.

A Guaranteed value's interval includes every call it is an argument of, so a Guaranteed argument never needs a
`KeepAlive`. A flip's retain at the definition is lowering's (a flipped load is an Owned load).

### 4.7 Moves, last uses and structs

- An Owned value's last use in a consuming position moves its count (`Ownership.Consumes`). Phi copies move when the value
  is dead on the successor (`PhiMoves`).
- Structs with references are aggregates: a struct value is Owned or Guaranteed as a whole. A struct argument is passed as
  the address of the caller's copy; the copy is skipped when the callee never writes the parameter's address and the
  caller's source is not written during the call.
- A value live into a handler is not at its last use, so there is no separate "no move under `try`" rule.

---

## 5. Cycle groups

### 5.1 The type graph and cycle capability

The nodes are constructed types. Each counted slot (instance field key, array element type, boxed struct's contents,
dependent handle's value) is a hub node. Edges go from the container type through the hub to the **`TypeSet` of the values
stored there** (the solved per-key set, not the declared type; `IL2WASM_NO_TYPESET_HUBS=1` uses the declared cone). SCCs
come from Tarjan. A component is **cycle-capable** when it has a hub that can close a cycle: one with a store that no rule
below shows cannot. References inside structs (a struct field, a box, an array of structs) are no edges in the group
visitor: they stay plain counted references.

Edges removed or stores proven before the SCC:

| Rule | What it says |
|---|---|
| Construction-only edge | the field is written only on `this` in its class's constructors, before `this` escapes |
| Owned arrays | an array field whose arrays are filled while only their maker knows them, then never written (`NoOwnedArrays`) |
| Persistent | the value is a persistent static's object (2.5) |
| Part pairs | 5.2 |
| Stores proven by (c) and (d) below | the store cannot close a cycle now |

Why a proven store cannot close a cycle: order the objects so that every reference goes from a higher object to a lower
one. A store into an object nothing refers to yet (a fresh container, or `this` in a constructor that has not let it
out) moves that object to the top; a store of an object that refers to nothing (an isolated value) puts the value at
the bottom; a store of a value read out of the container by field or element reads goes down already. While every store of
a component is one of these, no reference goes up, so no cycle forms among its objects. One unproven store makes the
whole component capable, and then every store of it is a group store.

**Soundness boundary.** Every store of a reference into the heap is seen: IR field, element and address stores, the
reference-slot APIs, counted block moves, and the stores through addresses the type sets record. A raw store of a
reference through a pointer makes every slot unproven; reflection's `FieldInfo.SetValue` makes every field unproven. A
store in a method outside the solution (a late import) is not seen; its kind is the conservative `Link` or `LinkAt`.

### 5.2 The proofs (`Memory/Groups.cs`)

Each store site gets a `StoreReason`: `Acyclic`, `Fresh`, `Construction`, `FreshParameter`, `Iso`, `Down`, `FreshBelow`,
`Reversal`, `Null`, `Persistent`, `Fallback`. Coverage per site is this table (`IL2WASM_GROUPS_TRACE=1` reports it;
`IL2WASM_GROUPS_DUMP=file` lists every site, sorted).

- **(c) Store down a structure.** `x.F = v` with v read out of x by field or element reads (`Below(x, d)`, d >= 1) cannot
  close a cycle. `FreshBelow` is a fresh value holding only what was read out of the container. `Reversal` is a list
  reversed in place over the nodes of one chain.
- **(d) Fresh and isolated stores.** A store into a container that has not escaped at that point (dominance plus the
  escape fact), including a parameter every caller passes a fresh object for (`FreshParameter`), or of an isolated value
  (a structure made only of objects the code created). The site still exists for later stores.
- **A store of null** closes no cycle.
- **Part pairs.** A field U of class P whose targets all have exactly one field D that can hold P, where every object D
  holds is a P, no address of either is taken, every store of D is of null or a fresh object, no P has a finalizer, and
  the pair's types are thread-local (`PartsThreadLocal`). The U edge is taken out of the graph only when P is then on no
  cycle-capable component. `DetectParts`. Part lists are the same for a `List<P>` of children held by the owner:
  `Add`, `Insert`, `set_Item`, `RemoveAt`, `Remove` and `Clear` on the list are wrapped where the owner is known.
  Nothing is proven about the order of the two stores: the run time checks at each attach that U is the owner, and a
  mismatch costs a counted U (a cycle that leaks), never a dangling one.

**The part protocol** (run-time half, `Runtime.cs`, "parts"; lowering in `Lower/Parts.cs`). The state is in the part's
count word, so `rt.retain` and `rt.release` need no check on their hot paths:

| Part | Count word | U |
|---|---|---|
| detached | n > 0, every reference counted (the slot's too) | counted |
| attached (in the slot of the object U names) | -(k + 2), k the references from outside; the slot's is not counted | uncounted while k = 0; counted (the hold on the owner) while k > 0 |

- A store into the slot D is the plain counted store, then `Rt.PartAttach(owner, part, uOff)` for the new value and
  `Rt.PartDetach` for the old one in place of its release. A store into U is `Rt.UpStore`. Both are by field, known at
  compile time.
- `rt.retain`/`rt.release` do the arithmetic for k > 1 and call `PartRetainSlow` (k 0 to 1: take the hold) and
  `PartReleaseSlow` (k 1 to 0: let it go, which may destroy the owner), told from an arena member by `Rt.PartUOff(type)`.
- The owner's destruction detaches the part instead of releasing it, children first: an attached part with k = 0 goes
  with U cleared (never read after its owner's free), one with outside holders keeps its owner through the counted U. A
  part with a finalizer is no part, so no code reads U while its owner is freed.
- A part held by a list (`PartListInfo`) keeps a hold on the owner while k > 0 and the list has an element, in a table
  keyed by the list.
- These are counts of owners, lists and parts that a threaded build takes only where the escape analysis proves them
  thread-local, so the part calls have no atomic variants.

### 5.3 Store lowering

`StoreKind` is `Plain`, `Init`, `Down`, `Fresh`, `Iso`, `PartAttach`, `PartDetach`, `UpStore`, `Link`, `LinkAt`, `Move`,
`LastContainer`. Lowering reads only `IGroupFacts` (`Memory/StoreKinds.cs`). The contract: a slot is `Inside` for every
cycle-capable type that has it or for none; every store into an `Inside` slot through the object is `Link` (or `Fresh`/
`Iso` where proven), every store through an address that can land in one is `LinkAt` (`Move` for a block of references);
every other store is `Plain` or `Init`, so no `Inside` slot is ever written by a plain store while its container is a
member.

| `StoreKind` | When | Lowering |
|---|---|---|
| `Init` | the old value is known null: a constructor's own store to a field it has not written on this path, or a store into an object this body made and has not let out (`Memory/InitStores.cs`) | store; no load and no release of the old value |
| `Plain` | the site's edge is `Outside` or removed | store; release the old value |
| `Down` | (c) | as `Plain` |
| `Fresh` | (d), container not escaped | `Rt.ArenaLinkFresh`, with an inline fast path |
| `Iso` | (d), isolated value | the link for an isolated value; the general link at a cyclic site |
| `PartAttach` / `PartDetach` / `UpStore` | part pairs | 5.2's calls |
| `Link` | fallback: an `Inside` edge in a cycle-capable component | `Rt.ArenaLink(val, container, slot)`, the store, then `Rt.ArenaUnlink(old, container, slot)` |
| `LinkAt` | a store through an address into a possibly cyclic slot | `Rt.ArenaLinkAt` / `ArenaUnlinkAt`, the container from `SlotOwner` |
| `Move` | a block move of references (`Buffer.Memmove`, `Array.Copy`, `Rt.MoveRefs`) | `Rt.ArenaMove`, `ArenaArrayCopy`, `ArenaArrayClear`, `ArenaGrowArray` at cyclic element types; plain otherwise |
| `LastContainer` | the container's last use is this store | `Rt.ArenaLastBegin`/`ArenaLastEnd` |

`GenerateLate` emits the per-type arena functions (`arena.finalize`, `arena.clear`, `arena.free`, `arena.visit`,
`arena.is_slot`), the `SccOf`, `ArenaFinType` and `ArenaSlots` tables, and the count-word fast paths for members, only
when some type is cycle-capable, so a program with no groups pays nothing (`Lower/Groups.cs`).

### 5.4 The run-time fallback

The fallback is the group machinery in `Runtime.cs`: the arena prefix (32 bytes, 40 in a threaded build); arena records with union-find merge
(`ArenaMerge`); members' inside and outside counts (a member's count word is -(outside count + 2)); `ArenaDestroyFrom`,
`ArenaFree` and `FinPhase`. It is used only for `Link`/`LinkAt`/`Move` sites. A group is freed when its last outside
reference goes.

Owner rulings (section 11, Q1 to Q3): no regions; the **drop check** (`Dropped`) and the **run-time owner-chain search**
(`OnChainOwned`, at most 8 steps) stay in the fallback, and a subtree cut from a living structure is destroyed at the
store that cuts it. Merged cycle groups get a static fix and the drop check is all-or-nothing (no partial drop). These are
on by default; `IL2WASM_NO_DROP_CHECK`, `IL2WASM_NO_OWNED_CHAIN`, `IL2WASM_NO_CHAIN_WALK` and `IL2WASM_NO_NODE_PATH` turn
each off for measurement (`Ir/Constants.cs`).

### 5.5 Finalizers and weak references (SPEC 4.4)

**Order within a dying group** (`FinPhase`; PEP 442 with counting in place of traversal, R6):

1. Mark every member `Dying` and give its count `FinBias`.
2. Clear the whole group's short weak handles (`WeakDyingAll`, then `ObjectMarks.WeakDying`) before any finalizer runs.
3. Run every member's finalizer (`ArenaFinalizeObject`), each inline. The order is the ring order, which is program
   order of joining.
4. If any member's count changed from `FinBias`, a finalizer made an outside reference: **abort the free** and keep the
   group (`FinRevive`). Every finalizer has run once; `FinalizedBit` stops a second run until
   `GC.ReRegisterForFinalize`.
5. Otherwise clear the members' references and free them (`ArenaClearObject`, then `ArenaFreeObject`).

No memory is freed until step 5, so a finalizer reading an uncounted U is safe.

**Single objects** follow `IlCompiler.EmitFinalizeStep` (`Lower/Finalizers.cs`): `OnFinalize` clears short handles and
reports suppression; set `FinalizedBit`; count = 1 and call the finalizer; if the count is no longer 1 the object was
resurrected: release and return; otherwise count = 0 and `OnDestroy` (long handles, dependents).

**`ConditionalWeakTable` and `DependentHandle`** are key-to-value edges. The type graph has a `Dependent` hub on the key's
type with an edge to the value's types. At run time `ObjectMarks` holds the dependent for the key through
`LinkDependent`/`UnlinkDependent` (a plain counted reference, released by `OnDestroy` when the key dies), and at a cyclic
hub `ArenaLinkDependent`/`ArenaUnlinkDependent` link it with the key as the container, so "a value never keeps its own
key alive" holds by the group's outside count. The table itself holds weak handles, not keys. Setting a dependent's target
to null is `UnlinkDependent`.

**Weak handle kinds.** Short (`Weak`) handles are cleared at step 2. Long (`WeakTrackResurrection`) handles are cleared at
the free (`OnDestroy`), so they survive resurrection. Idiom rules (docs/IDIOMS.md, `Memory/Idioms.cs`) keep an extra count
on a fresh object whose last strong use is a weak-handle constructor, so code written for a tracing collector's timing
(`TryGetTarget` in a loop) still finds its target.

---

## 6. Threads

### 6.1 What the IL front end supports

The threading code is upstream's IL (`Thread`, `ThreadPool`, `Task`, `Parallel`, `Monitor` and `Lock`, the concurrent
collections, `ThreadLocal<T>`). Only the boundary is the compiler's own (`Lower/Threads.cs`, `Boundary/GroupLocks.cs`):

| Piece | How |
|---|---|
| thread start | `Threads.SpawnCore(Thread)` imports `Engine.ThreadSpawn`; a worker starts at `__thread_entry(stack top, thread-local block, id, thread)` (SPEC 6.1, `host/worker.mjs`) |
| `SingleThreaded` / `ThreadMode` | constants of the build: a program that reaches `SpawnCore` is compiled again as the threaded build; otherwise it is compiled once |
| `Interlocked`, `Volatile`, `volatile.` | `Interlocked`/`Volatile` methods lowered per site; the plain operation when the location cannot be reached by another thread (6.6) |
| `Atomic.Wait32`/`Notify`, `MemoryBarrier` | the wasm instructions in the threaded build |
| `[ThreadStatic]` | a block per thread at `__tls_base`; `rt.release_thread_statics` lets go of a thread's references when it ends |
| group and place locks | `Boundary/GroupLocks.cs`: stripes by group; `rt.ref_lock`, `rt.load_retain`, `rt.store_ref` by place (generated in `Lower/Threads.cs`) |
| heap | a threaded heap with a heap lock and thread-local pages |

`IL2WASM_NO_THREADS=1` builds for an engine without threads (`Thread.Start` throws `PlatformNotSupportedException`).

### 6.2 Thread roots and escape (`Memory/Threads.cs`)

The roots are found from the IL, with no name lists:

1. The `Thread` every executable `Threads.SpawnCore` call starts (the cone of `Thread`): its start delegate, the
   delegate's target and what that captured, by the closure below.
2. A static is **worker-read** when some method reachable from `Threads.Run` reads, takes the address of or stores it, by
   the reach phase's call graph (direct calls, a slot call's implementations over the receiver's types, every delegate's
   method at a delegate invoke or `calli`, every static constructor a use may start, every finalizer: they run inline on
   whichever thread lets go). The thread pool's queues are such statics, so `Task.Run`, `ThreadPool.QueueUserWorkItem`
   and timers publish what they enqueue by the same rule.
3. The closure: a shared type's instance fields' type sets (an array's elements', a struct field's own fields', a
   delegate's targets); a set the type sets do not know is the cone of the field's declared type.

`[ThreadStatic]` statics and the runtime's `[Intrinsic]` statics are each thread's own and never roots. Without solved
type sets (the first round) every object may be shared. If no `SpawnCore` call is executable, everything is local and
no thread code is emitted. `IL2WASM_NO_THREAD_ESCAPE=1`: every object may be shared.

### 6.3 Precision: allocation-site tokens

The type-level answer is refined in a threaded build by a second solve of the type sets over **tokens**
(`Memory/SiteTokens.cs`). A constructed type's own index stands for the objects of that type the IR makes no site of.
Every allocation site of the IR (`NewObj`, `NewArr`, `Box`, a literal string by value) has a token of its own. The
closure of the thread escape runs over tokens, so an object a worker reaches shares its own site's token, not every
object of its type. Lowering asks per node (`MayShareNode`), per field and per element key. More than
`IL2WASM_SITE_TOKEN_MAX` sites (default 60000) and the solve is not made. Switches: `IL2WASM_NO_SITE_TOKENS=1`,
`IL2WASM_SITE_TOKEN_CAP` (the token sets' cap, default 1024), `IL2WASM_SITE_TOKENS_TRACE=1`.

**Clone tokens at fresh-result calls** (`Memory/CloneTokens.cs`, SHIFT-3.md 2.2):
- A direct call of a method whose result is a fresh array of references gets tokens of its own, renamed per call: roots
  for the array, and members for the fresh objects its callee chain stores into it. So `List.Grow`'s array, or a helper
  that builds strings, no longer has one token for every caller.
- A read through receivers that are all roots, or length-0 arrays, reads only their contents plus the key's wild stores.
- The cones that stand for unknown sets leave out the tracked tokens. An audit after the solve turns off a clone whose
  token reaches an unknown set, an unknown parameter of a direct or virtual target, an address, the array model, or a
  call the solve does not see into, and the solve runs again. Turned-off clones carry over to later rounds.
- Empty arrays hold nothing for the thread closure.
- Switches: `IL2WASM_NO_CLONE_TOKENS=1`, `IL2WASM_CLONE_TOKENS_TRACE=1|2`, `IL2WASM_CLONE_READ_TRACE=<method>`.

**No evidence is not Local.** An empty token set for a reference that code computes means the solve saw no value reach
it, as with a method that only reflection or a dispatch the solve cannot follow calls (t649). It falls back to the
type-level answer, and an empty exact-type set falls back to the declared type's cone (`LdNull` stays Local). A
declared type of shared canonical code (`__Canon`, `List<__Canon>`) filters no token.

What it still does not separate: a field is one key for every object of its type. A helper whose result is not a fresh
array is one token for every caller, because the solve is context-insensitive. A Top source (an external parameter, an
intrinsic) is the cone. Constructors have one `this` and one argument per parameter for all callers.

### 6.4 Sendable and handoff keys (`Memory/Handoff.cs`)

The handoff proof (SHIFT-3.md 2.3, its trust boundary in docs/TRUST-BOUNDARY.md) finds the **handoff keys**: fields
and element keys where every load of the key is a take (the slot is cleared right after, `IOwnershipFacts.TakeAt`),
every store is a put of a unique value (its last use, or a fresh result), and no address of a slot is taken and no late
method touches it. An object reached by other threads only through handoff keys is Sendable.
- `ProgramSolution.Freeze` builds the escape before lowering starts, when shift 2's Freeze runs first. Built lazily, the
  proof treats bodies already lowered as opaque, which is sound: no key, nothing Sendable.
- Inlined copies resolve to their origin (`InlineOriginHook`).
- A weak or strong handle that another thread reads back (`Rt.Share`), or a kept address number, makes an object not
  Sendable (t605).
- Tests: t600–t609. Pending: the lowering of a take and a put as one `i32.atomic.rmw.xchg`, and plain counts for
  Sendable objects (piece counts, behind `IL2WASM_HANDOFF_LOWERING=1` until it merges). A Sendable member of a cycle
  group never gets plain counts.

### 6.5 Counts: plain or atomic, decided statically

| Count site's operand | Emitted |
|---|---|
| the object cannot be reached by another thread, or the build has no threads | the plain count, inline (`Wasm/RcFastPaths.cs`; `IL2WASM_NO_RC_FAST_PLAIN=1`: calls of `rt.retain_plain` / `rt.release_plain`) |
| its only shared tokens are immortal literals (count word -1, which every plain path leaves alone) | the plain count (`MayShareNode`; `MayShareField`/`MayShareElements` with `counts: true` for a held value; `IL2WASM_NO_IMMORTAL_LITERALS=1`) |
| it may be shared, not cycle-capable | the atomic count (a compare-and-swap loop) |
| it may be shared, cycle-capable | the atomic count with `ArenaRetainSlow`/`ArenaReleaseSlow` (`GroupLocks.cs`) |

The immortal-literal rule changes count decisions only: the slot holding the literal is still a shared slot for its
loads and stores (t644).
- There is no run-time mode bit and no shared bit.
- **A build without threads emits no atomic instruction at all.** The verifier checks it (8.1).
- **Shared slots.** A load that takes a count uses `rt.load_retain` and a store that releases the old value uses
  `rt.store_ref`, under the place's lock, so a load sees the old value counted or the new one. A frame's own variables,
  thread statics and initializing stores stay plain. A field key whose containers cannot be shared has plain loads in every
  method, worker code included (`IL2WASM_NO_LOCKED_REFS=1`: plain in the threaded build too, a measurement).
- **Array copies and clears** (`rt.array_copy`, `rt.array_clear`, `Rt.ClearRange`) of an array whose elements may be
  shared (`ThreadEscape.MayShareElements`) go reference by reference through the places' locks: each source reference
  read and counted with `rt.load_retain`, exchanged into the destination with `rt.store_ref` and the old one released; a
  clear exchanges null. A copy that counted the source's references after a plain read raced with a store into the source
  that released the old one (t480: `List.AddRange` of a shared array). Arrays of unshared elements keep the plain copy.
- **Late functions.** A function lowering imports after the analysis is outside its call graph, so in a threaded build
  everything it does is treated as shared: static accesses, `Interlocked` targets, counts (`FunctionLowering.LateMethod`;
  `IL2WASM_NO_LATE_SHARED=1`). The runtime's own statics are always shared.

### 6.6 Monitor, lock elision and atomic accesses

An `Interlocked.*`, `Volatile.*` or `volatile.` access whose location cannot be reached by another thread (or which is a
`[ThreadStatic]` slot) is lowered to the plain operation. Upstream's `Lock` is `Interlocked` operations on fields of the
lock object, so `lock` on an unshared `Lock` becomes plain reads and writes of the same state words.

**Monitor** (`Monitor.Mono.cs`, threaded build; SHIFT-3.md 2.4.1):
- A lock-free table of 32-byte entries. Key and state change together by one 64-bit compare-and-swap. An uncontended
  Enter or Exit is one compare-and-swap each, and a lookup of an existing key takes no lock. Inserts and takeovers of idle
  entries go through one small lock. A full probe window chains a larger table, so no live entry moves.
- A contended Enter spins, then queues a waiter record. Exit hands its turn to the first waiter only, and wakes it only
  if it sleeps (`Boundary/Waits.cs`: per-waiter words). Pulse moves the longest waiter of Wait to the enter queue.
- The owner is `FinalizerThread.MonitorOwner()` (6.9). A contended wait with no timeout calls `FinalizerThread.CheckBlock`.
- Builds without threads, and `IL2WASM_OLD_MONITOR=1`, compile the old monitor under the runtime lock. Tests: t630–t639.

**Lock elision** (`Lower/MonitorElision.cs`): Monitor asks `Rt.LocalLock(obj)` at each public entry, and lowering folds
it per site through `IThreadFacts.MonitorLocal`. A site is elided only when every token of its argument is Local and
every Monitor site whose argument holds one of those tokens holds only Local tokens, so the two tables never both hold
one object. Today this elides nothing: every `Rt.LocalLock` locks a parameter of Monitor's own entries, whose token set
is every locked object of the program. Elision per call site, through twins of the entries, is the follow-up
(SHIFT-3.md 8). Tests: t648 (never elided beside a Shared object), t638 under `IL2WASM_EXPERIMENT_MONITOR_LOCAL=1`.
Switches: `IL2WASM_NO_MONITOR_LOCAL=1`, `IL2WASM_MONITOR_LOCAL_WHY=1`.

### 6.7 Sharing of groups

A cycle-capable group whose types may be shared takes the stripe protocol (`StoreLockIf`). A cycle component none of whose
types may be shared (`Rt.GroupLocalType`, made in `Lower/Groups.cs`) has the sentinel stripe `LocalStripe`: its arenas take
no lock and its members' first and last outside reference take the fast paths a program without threads has
(`IL2WASM_NO_LOCAL_GROUPS=1`: every component locked). With threads, a member stored into a plain object stays a counted
reference.

### 6.8 SPEC 4.5's bars

Single-threaded code no slower than the build without threads; N threads faster than one; racy code memory-safe with each
finalizer exactly once; deterministic output (SPEC 7). They are measured by `tools/frames-threads.mjs`,
`tools/frames-threads-quick.mjs`, `tools/stress.mjs` and `tools/determinism.sh`; the current figures are in
docs/STATUS.md. A racy release of a shared object frees it on whichever thread drops the last count, so free order across
threads depends on scheduling (Q7); single-threaded and correctly synchronized programs stay deterministic.

### 6.9 Inline finalizers' thread identity

SPEC 4.4 says that inside an inline finalizer `Thread.CurrentThread` reports a finalizer thread (`ManagedThreadId` 2,
`Name` null, `IsBackground` true, its own `[ThreadStatic]` and `AsyncLocal` state) and that a finalizer that would block
on a lock the interrupted code holds is reported to the host and ends the instance. `Boundary/FinalizerThread.cs` does it:

- Every finalizer call (a single object's destroy, `Lower/Finalizers.cs` `EmitFinalizerCall`, and a group member's,
  `Lower/Groups.cs` `EmitArenaFinalize`) is `FinalizerThread.Enter`, the call inside a `try_table`, `FinalizerThread.Leave`.
  Only destroys that run a finalizer pay; the memory model sees Enter and Leave among a finalizer's destroy targets
  (`ProgramSolution.DestroyTargets`), and the solver roots them once a constructed type has a finalizer.
- Enter (at depth 0) exchanges the thread statics with the finalizer thread's block (`Rt.FinSwap`, the generated
  `rt.fin_swap`: each block of thread statics of a type outside `Il2Wasm.Runtime`, the current thread's at `__tls_base` in
  the threaded build, a static block without threads, with its place in the static block `rt.fin.statics`); Leave
  exchanges them back. So `Thread.CurrentThread` is the finalizer thread's (`Thread.InitializeCurrentThread` makes it
  with id 2, `IsBackground`, no name), and with it its `ExecutionContext` (AsyncLocal), `SynchronizationContext`,
  `ManagedThreadId.Current` and every `[ThreadStatic]`. The block stays from one finalizer to the next (a thread's
  statics do) and is reachable from the statics. The runtime's own thread statics stay the real thread's. Not exchanged:
  thread statics of shared canonical code (DynTypes' thread blocks).
- One finalizer thread, as in .NET: with threads, a thread whose release runs a finalizer while another thread runs one
  waits for it (`s_host`); a finalizer's release that runs another nests (`s_depth`). Threads the program starts get ids
  from 3 (`Threads.NewId`). Known limit: if the running finalizer waits for a lock the waiting thread holds, both wait.
- Monitor records the finalizer thread's id (`FinalizerThread.MonitorOwner`); Lock goes by `ManagedThreadId.Current`,
  which is the finalizer thread's there. A wait with no timeout for a lock the interrupted thread holds (or, without
  threads, for any lock not the waiter's) reports an InvalidOperationException to the host and ends the instance
  (`CheckBlock`: Monitor's `Take`, and Lock.cs's wait by a manifest edit). A wait with a timeout times out.
- An exception that escapes a finalizer is reported to the host and ends the instance (`FinalizerThread.Escaped`: the
  report, then a trap; host/run.mjs ends quietly on a trap after a report).

Ids as under .NET 11 (measured 2026-12-05; SPEC 4.4): the
finalizer thread is 1, the main thread 2 (its engine thread id stays 1: `FinalizerThread.ManagedId`), a thread the
program starts 3 or more. CoreCLR's tiered-compilation thread takes 3 when it has started, so the first program thread
there is 3 or 4 depending on timing; il2wasm has no JIT thread. Tests f660-f664 and t660.

---

## 7. Exceptions and unwinding under ownership

### 7.1 Paths

Liveness has handlers as successors of their try's blocks (`Ownership.ExceptionSuccs`) and finally ends followed by their
leave targets (`FinallyEnds`). An `Owned` value live at a throwing instruction is consumed on the exceptional path by the
handler entry's release, or by the function's outer cleanup `try_table`. Those locals are zero when they hold no count, so
cleanup is path-independent; the plan keeps that invariant. A `Guaranteed` value used in a handler has its interval
extended into the handler, which proof 1 covers. A dead end (2.1) needs no releases.

### 7.2 Filters' two passes (SPEC 3)

A filter runs during the first pass, before the finally and fault blocks of the frames it would unwind (`Lower/Filters.cs`,
`rt.first_pass`). So while it runs, every frame between the throw and the filter's frame is still live with its borrows,
and a filter's writes happen inside other frames' borrow intervals. The rule: `FilterMods` is the union of the
`Mods ∪ ReleaseEffects` of every reachable filter function. For a `Guaranteed` interval containing a throwing instruction
whose exceptional path reaches a finally, fault or catch that uses the borrow, proof 1 includes `FilterMods`. A program
with no filters has `FilterMods` empty. A filter's own reads of the method's frame variables are borrows from `InFrame`
vars (`Ir/FilterSlots.cs`); `Body.FiltersOnePass` (a filter that reads a struct argument) keeps one pass.

### 7.3 Pinned and derived addresses

- `Derives`/`RootOf`/`FindBases` (`Ownership.cs`) give each `Ptr` or by-ref-like value its base set. A base stays Owned or
  Guaranteed to the derived value's last use.
- Pinned locals (`Ir/Pinning.cs`) store their root into a hidden `Var` at each store to the pinned local; the object stays
  counted to the next store or to the method's exit or unwind.
- Integer addresses (`Rt.AddressOf`, `ArrayData`, `StringData`) keep their object as a base.
- **Phis are followed**: an address carried round a loop keeps its object. The base set of a `Ptr` phi is the join of its
  inputs' sets (monotone; at worst an object is kept to the address's last use, never longer).

### 7.4 Returned byrefs and spans

A method that returns a byref or a span whose base only it holds hands that base to its caller as a hidden owned
keeper; so does one whose base it read from a replaceable place (below: `ref h.Arr[1]`, a span over a list's array),
since a write of that place in the caller (`h.Arr = ...`) would otherwise free the object while the address is in use.
The keeper is:
`Rt.ReturnKeepers.Hold` before the return, `Rt.ReturnKeepers.Take` after the call, an Owned base of the returned value,
released at its last use, which is exact: .NET keeps the storage alive while the span is used (SPEC 6.5). Calls whose
summaries say they return only what they were given (spans, `MemoryMarshal`, `Unsafe`) need no keeper: the returned
address's bases are parameter bases. Where the protocol does not reach (a callee outside the solution), the naive keep
stays, a leak, which the verifier knows (`Plan.KnownKeeps`). `IL2WASM_NO_RETURN_KEEP=1` turns the protocol off.

- **Replaceable reads.** A returned address into an object the function read from a place its holder may write again
  (`Plan.Replaceable`: a field that is not init-only, or an init-only one of an object read so itself; an element; a
  byref's target; a static that is not Persistent) is held too. The caller keeps only the holder, and the holder may
  replace the object while the address lives: `CollectionsMarshal.AsSpan(list)` points into `list._items`, which the
  list's growth replaces and releases; `GetValueRefOrNullRef` into the dictionary's `_entries`. Under .NET the span keeps
  the old array. `MethodSummary.ReturnsRead` records it from the body, for `MayKeep` once the body is gone. No library
  method has a case of its own.
- **Byref-like structs with several addresses** (a ref struct of two spans) hold one keeper per address field, nested
  byref-like structs included, in field order (`Plan.TakeFields`, at most `MaxKeeperAddresses` = 4, the ring's size);
  the caller takes them in the reverse order.
- **Out parameters.** An address written into what an out parameter points to (a byref to a byref-like struct: `out
  Span<T>`, `ref View`, a ref struct constructor's or method's `this`) outlives the call as a returned one does. When the
  write is of a replaceable read, of an address from a call whose target may keep, or the parameter passed on to such a
  parameter (`Plan.OutKeeps`, a least fixed point over `MethodSummary.OutWrites`), the function holds a keeper of each
  address in each such parameter's pointee at every return, before the result's (which it then holds on every return).
  The caller takes the result's, then the out parameters' in descending order; a take after a call given a local's
  address is a base of that local from there on. Calli and a delegate's `Invoke` take for every out parameter of the
  signature (a take matches nothing when nothing was held).
- **Reloaded by the caller.** A hold costs a count per call, which a lookup (`FindValue`, `GetBucket`, `AsSpan`) can
  not afford. Where every replaceable base of a function's returned addresses is one field chain from one parameter
  (`this._entries`, at most three steps; `MethodSummary.ReturnReadPath`, through calls that return only what they were
  given), nothing the function does may write a field of that chain (its `Facts.Mods` and `ReleaseEffects`), no other
  thread may (`ThreadEscape.KeyMayBeShared`), and it is called only directly (not virtual, its address never taken),
  the function holds nothing (`Plan.ReloadPath`). Each direct caller reads the chain again from the same argument right
  after the call, and that read is a base of the returned address (`Ownership.ExtraBases`): borrowed where the caller's
  own proofs allow, counted where its code may replace the object while the address lives. Since the chain was not
  written during the call, the read is the object the address points into. The callee's own count of a read along the
  chain is released at its return (the field still holds it). `IL2WASM_NO_RELOAD=1` turns it off (every such function
  holds); `IL2WASM_RELOAD_TRACE=1` prints each decision.
- The ring (`Rt.ReturnKeepers`) is each thread's own (`[ThreadStatic]`).
- `IL2WASM_NO_REPLACEABLE_KEEP=1` turns off the replaceable and out-parameter keepers (the use after free comes back).

---

## 8. The verifier and the checked build

### 8.1 `Memory/Verify.cs`: the ownership pairing verifier

It runs after `Plan.Build` and after each inline plus Canon step. It is always on in Debug builds and behind
`IL2WASM_VERIFY=1` in shipped builds. It runs the planned body forward with each Owned value's state at each point (held
on every path, on some, or on none; a release or a move clears the value's local). Exceptional edges carry every state
inside a try to its handlers. The checks:

1. an Owned value holds no count at a return (none left on any path: a leak), except the naive keeps the plan records;
2. every use of an Owned value is on a path where it holds its count (no use after its consuming use); a value is not
   made again while it may still hold a count;
3. every use of a Guaranteed(Val) value is where its root holds its count; a Guaranteed value is never released or moved;
5. every use of an address is where its bases hold their counts;
6. `Moves` bits only on consuming positions, or a call argument handed over;
7. a Guaranteed phi's inputs are Guaranteed or Trivial;
8. a call's argument conventions match the variant it calls, and only direct sites call variants;
9. in a build without threads, no `Atomic` count, load or access kinds.

Every call to a target that may keep (7.4) is followed by its `Rt.ReturnKeepers.Take`. Check 4 (a flip's retain at the
definition) is lowering's. A failure is an internal compiler error naming the method, the value and the path.

### 8.2 The checked build

`il2wasm --checked` (`IlCompiler.Checked`, `Lower/Checks.cs`; `Rt.Checked` is 1):

- freed memory is poisoned (count word `0x0EAD0000`, type word `0x7EAD0000`, the rest `0xDD`) and never reused;
- `rt.release` traps on a release too many (a count of zero, an object being destroyed or freed), and `rt.retain` traps on
  the count of a freed object;
- `IL2WASM_CHECK_LIVE=1` also traps a field or element read through a freed object;
- the group fallback's own checked reports stay ("stored ... with no outside count").

The suites run checked and as shipped (SPEC 13).

---

## 9. Instrumentation

### 9.1 Executed counts per site

`IL2WASM_COUNT_RC=1` (`Lower/RcStats.cs`) gives every `rt.retain` and `rt.release` call site in the module a counter (the
program's, the library's, the runtime's and the generated functions'), and sorts the count before each operation into
buckets (null, immortal, 1, 2, 3 to 7, 8 to 63, 64 and more). `IL2WASM_COUNT_RC_SITES=file` writes the site table (id,
kind, owner, role, category, function, cause); `IL2WASM_RCSTATS_OUT=file` (with `host/run.mjs`) writes the counts at exit;
`tools/il-rcstats.mjs` sums them by site and category. A site's category is the planner's `RcCategory`:

| Category | Sites |
|---|---|
| `ArgKeepAlive`, `ArgAfterCall`, `HandOverRelease`, `OwnedConvention` | the call rule's retains and releases |
| `FlipField`, `FlipElem`, `FlipStatic`, `FlipVar` | speculative borrows that flipped, by root |
| `Generic` | values with no path |
| `StoreOld`, `StoreRetain` | old-value releases and a non-last-use stored value |
| `Phi`, `Unwind`, `Result` | phi copies, handler and cleanup releases, owned call results not otherwise consumed |
| `Destroy`, `Group`, `Part`, `Runtime` | destroy functions, `Arena*` calls, part-protocol calls, count operations inside runtime code |
| `Naive` | the naive plan |

The **removal share** is 1 − (executed count operations) / (executed count operations of the same run built with
`IL2WASM_MEM_NAIVE=1`). The goal is as near 100% as possible (95% is only Lobster's figure). Store coverage is measured by
`StoreReason` (5.2).

### 9.2 Live objects at exit against .NET

`IL2WASM_IL_COUNT_OBJECTS=1` reports the blocks live at exit, per type (with `IL2WASM_COUNT_RC`, objects allocated and
freed per type). The IL tests compare the heap at exit with .NET's: only objects that statics can reach should remain on
both sides, and a difference is a leak or, in checked mode, a premature free the trap shows first.

---

## 10. Literature recommendations not adopted

They conflict with the constraints, so each is rejected for a lasting reason.

| Recommendation or technique | Source | Conflict | Instead |
|---|---|---|---|
| Lobster's `EmitKeep` slots (values kept to function end or loop round) | R, Lobster section | frees later than unreachability | release at the call or the last use (4.3) |
| Joisha's later decrements for DCE; Swift's lexical lifetimes to scope end | R | late frees | Canon only moves releases earlier (3.7) |
| Nim scope-end destruction | R4 | late frees | SSA last use |
| Biased RC's merge queue | R7 | deferred free; free timing depends on which thread drops last | static plain/atomic split (6.5) |
| CPython deferred counts, QSBR; concurrent deferred RC; coalescing; born-dead | R, threads | deferral | none |
| Koka's negative-count shared bit | R7 | a run-time "is shared" test decides counts | static escape fact |
| Koka/Lean `is-unique` reuse; FL-reuse tokens across calls | R10 | run-time uniqueness check; memory held across calls | not built |
| Parkinson per-SCC counts for mutable groups | R5 | a cut sub-cycle freed later than its cutting statement | frozen data only (Persistent, 2.5) |
| PEP 442's re-traversal after finalizers | R6 | a walk | outside-count check (5.5 step 4) |
| a single finalizer thread, finalizers queued in drain order | R6 | moves work later | inline finalizers (5.5) |
| Deterministic multithreading (Kendo, DThreads) | R, threads | costs the N-times bar | add no nondeterminism of our own |
| Gel's "non-zero count at owner death is fatal" | R, Gel | rejects programs | the hold makes it "not dead yet" (5.2) |
| Lobster's generic borrow for non-path expressions | R3 | unsound | generic values are Owned (2.2) |
| Region page return for groups (MLKit-style regions) | R5 | a member dropped early stays until its region goes | not used (Q1) |

---

## 11. Owner rulings

Rulings of 2026-11-23, with the later ones named. SPEC 4.1 (borrowed-return specializations) and 4.4 (finalizers) were
amended to match.

| # | Ruling |
|---|---|
| Q1 | No regions: the 2026-11-18 region page-return acceptance lapsed; SPEC 4.3 governs. |
| Q2 | The drop check stays in the fallback only. |
| Q3 | The run-time owner-chain search (at most 8 steps, a constant bound) stays in the fallback. |
| Q4 | Borrow-returning specializations are allowed where every caller borrows; the method's own entry returns owned (SPEC 4.1). |
| Q5 | A finalizer that would block on a lock the interrupted code holds is reported to the host and ends the instance (SPEC 4.4; 6.9). |
| Q6 | The finalizer thread: `ManagedThreadId` 2, `Name` null, `IsBackground` true (SPEC 4.4; 6.9). |
| Q7 | Scheduling-dependent free order for racy releases of shared objects is allowed; single-threaded and correctly synchronized programs stay deterministic. |
| Q8 | The call rule's "further calls": an inlined call and a cheap intrinsic are not further calls; exceptional paths are; the rule covers `this` and structs with references (4.3). |
| Q9 | Size decides specialization (deterministic); executed counts only tune the caps (4.4). |
| Q10 | Plain counts for objects a static hand-off proof makes Sendable (formerly `Published`) are accepted in principle, verified by the checked build: the proof is implemented (6.4), its lowering is piece counts's (shift 3). |
| Q11 | Persistent static graphs are never freed and their finalizers never run, as under .NET. |
| Q12 | An exception that escapes an inline finalizer ends the instance (reported to the host), as it ends the process under .NET (6.9). |
| Q13 | The finalizer context has its own `[ThreadStatic]` and `AsyncLocal` state (SPEC 4.4; 6.9). |
| Q14 | The analysis budget (at most 20% of build time, at most 25% more peak memory) is accepted as a target; the whole build still has to shrink toward NativeAOT-LLVM's. |

Later rulings that bear on this file: merged cycle groups get a static fix and the drop check is all-or-nothing, with no
partial drop (2026-11-29); the call hand-off rule of 4.3; finalizers run inline at the last release with emulated
identity (SPEC 4.4); compile-time-only RC analysis and static thread escape analysis (SPEC 4.5), with no run-time
shared-bit checks for borrows.
