# Shift 2: one ownership, uniqueness and acyclicity inference

Design lead: `design-lead-2`. Thread `shift-2`, branch `work/shift-2`. Status: **APPROVED** (2026-12-05, with the lead's points
folded in: targets 1.2a, the seams 5.6 and 5.7, R5 as the next step). This file is the single source of truth for the shift; implementers ask in
`shift-2-<piece>` and the answer lands here.

Binding: docs/SPEC.md, docs/AGENTS.md section 2, docs/MEMORY-IR.md section 11 (no partial drop, the drop check
all-or-nothing, the 8-step owner-chain search stays, no run-time checks, counts decided at compile time).

---

## 1. The problem, measured

### 1.1 How it was measured

Main at defd846, Linux container (4 cores), .NET 11 rc.3 SDK, Node 24.23. Each benchmark kernel was compiled alone
(`tools/bench/Programs.cs` with a `Main` that runs one kernel; `tools/frames/Frames.cs` with one scene and 200 warm-up
plus 1,000 measured frames) and run by `node tools/il-rcstats.mjs run <kernel>.cs --by category`, which builds it twice
(as configured, and `IL2WASM_MEM_NAIVE=1`), runs both with `IL2WASM_COUNT_RC=1` and reports executed count operations.

- **Executed share** = 1 − executed count operations / the naive build's (MEMORY-IR 9.1).
- **Static share** = 1 − count call sites in the module (`rt.retain`/`rt.release` rows of the sites table) / the naive
  module's. This is the figure PLAN.md quotes as "53–57%": rc-elision's commit reported static 54.3% against executed
  91.3% for the same bench.
- **Avoidable share** = the executed share with the releases that free an object (count 1 before the release, the
  rcstats bucket) taken out of both sides: those are the floor, one per object .NET would also collect.

Scripts and raw outputs: `tools/rc-share.mjs` (piece 5) will make this one command; until then the commands above.

### 1.2 Numbers (main, defd846)

**Main's reference table is now piece 5's** (`node tools/rc-share.mjs`, work/shift-2-measure 99c1772, posted in
`shift-2-measure` 2026-12-05 21:35, identical on two runs): the same executed and avoidable shares as below (frames
strings 85.3%; frames avoidable 91.5 / 83.5 / 86.1 / 95.4 / 74.4), static shares 0.3–1.6 points different because
"without runtime+generated" also drops the struct helpers' own sites and each frames scene is built alone. Pieces report
against that table (`--baseline`). The table below is the design lead's first measurement, kept for the record.

| Kernel | Executed share | Avoidable share | Static share (all / without runtime+generated) | What is left (executed, by category) |
|---|---|---|---|---|
| bench dictionary | 86.7% | 86.7% | 52.0% / 63.5% | Generic 60% (a cast's result), Unwind 26%, FlipField 13% |
| bench word_count | 85.9% | 85.9% | 52.2% / 63.4% | StoreOld 25%, ArgAfterCall 25%, StoreRetain, Unwind, FlipVar, FlipElem 12.5% each |
| bench strings | 92.1% | 93.4% | 51.4% / 62.8% | StoreOld 34%, ArgAfterCall 28%, Unwind 12%, Generic 11%, StoreRetain 11% |
| bench tree | 94.4% | 97.1% | 52.0% / 63.9% | Destroy 100% (frees, and releases of null children in rt.destroy) |
| bench list_sort | 88.2% | 88.4% | 51.5% / 61.5% | Generic 36%, ArgAfterCall 28%, StoreOld 17%, Unwind 12% |
| bench linq | 90.1% | 90.8% | 50.9% / 58.6% | Generic 33%, Unwind 25%, StoreOld 16%, Result 8%, FlipElem 8%, StoreRetain 8% |
| bench nbody | 99.2% | 99.2% | 51.9% / 63.8% | (19k operations) |
| bench shapes | 99.9% | 99.9% | 52.1% / 63.9% | (8k operations: the 4,096 shapes' frees) |
| bench linked_list | 94.2% | 94.9% | 51.9% / 63.7% | Generic 38%, StoreOld 25%, Phi, StoreRetain, Destroy 12.5% each |
| frames churn | 91.5% | — | 52.6% / 62.5% | StoreOld 49% (the compaction store `s_particles[w++] = p`), Unwind 47% |
| frames collections | 83.0% | — | 52.6% / 62.5% | Generic 40%, untagged 22%, Unwind 20%, FlipField 6% |
| frames strings | 85.9% | — | 52.6% / 62.5% | Generic 31%, StoreOld 19%, ArgAfterCall 13%, Unwind 12%, FlipField 7% |
| frames tree | 95.0% | — | 52.6% / 62.5% | untagged 28% (arena), Destroy 20%, Unwind 15%, ArgAfterCall 15% |
| frames bigdrop | **70.0%** | — | 52.6% / 62.5% | StoreOld 40% + StoreRetain 20%: `new Item { Next = s_world }; s_world = it` (a move counted as a copy), Destroy 40% |

Static share by category (bench linq module, 7,516 count sites left): Unwind 28%, Generic 18%, untagged 16%, Destroy
11%, ArgAfterCall 7.5%, StoreOld 6%, StoreRetain 5%, Phi 3%, flips 4%.

### 1.2a Targets (lead APPROVED, point 1)

Every piece reports against these, measured by piece 5's `tools/rc-share.mjs` against main in the same container:

- **avoidable executed share ≥ 97% on every bench kernel and frames scene** (bigdrop and collections included; main:
  70.0% to 99.9%);
- **static share without runtime and generated code: 75–85%** (main: 58.6% to 63.9%), reported beside the executed one;
- **frames tree: 0 Fallback store sites**, a check (piece 4 measured it already met on main through the part list, 5.8);
- **frames mean and worst frame times no worse than main on any scene**, and `tools/bench-ab.mjs` no slower on any
  benchmark (AGENTS.md section 2);
- compile time within 5% of main on the bench and the self-build (3.4).

### 1.3 Which proof removes what

Each plan build with one switch off, the same naive baseline (executed / static):

| Switch off | dictionary | strings | list_sort | linq |
|---|---|---|---|---|
| none (main) | 86.7% / 52.0% | 92.1% / 51.4% | 88.2% / 51.5% | 90.1% / 50.9% |
| `IL2WASM_NO_SPEC_BORROWS` | **41.5% / 40.4%** | **81.0% / 40.3%** | **83.0% / 40.7%** | **55.8% / 32.5%** |
| `IL2WASM_NO_HANDOVER` | 86.7% / 52.7% | 93.0% / 52.6% | 87.8% / 52.0% | 90.1% / 52.2% |
| `IL2WASM_NO_BORROW_RETURN` | 86.7% / 51.9% | 92.1% / 51.3% | 88.2% / 51.3% | 90.1% / 50.9% |
| `IL2WASM_NO_IR_INLINE` | 88.0% / 54.6% | 92.1% / 54.3% | 88.2% / 54.8% | 90.2% / 58.5% |
| `IL2WASM_NO_INIT_STORES` | 86.7% / 50.5% | 92.1% / 49.8% | 88.2% / 50.0% | 90.1% / 48.8% |
| `IL2WASM_NO_FRAME_OBJECTS` | 86.7% / 52.0% | 92.1% / 51.4% | 88.2% / 51.5% | 90.1% / 50.9% |

Readings:

1. **The call convention (Lend parameters) gives about 40 points (static) and speculative borrows the rest (5 to 45 points executed, 11 to 18 static).** Every other proof
   is worth under two points on these kernels (init stores 1.5–2 static); hand-over and inlining even cost static share (their KeepAlive retains
   and the inliner's copies of count sites).
2. **What is left is not one thing a local proof misses; it is the same missing fact seen from five sides:**
   - *Flips* (FlipField/Elem/Var): proof 1 decides "may this write hit my path" by the key's **type** alone. A store to
     `Entry.value` of another dictionary, `node.Next` of another node, or any call whose Mods name the key, flips the
     borrow. The patchwork answers were local: strict groups, number stores, four-step paths, self-stores.
   - *Generic*: a value with no path at all (a cast's result, a call result that is not a getter, a value read through
     a `ref` local) is Owned by rule. rc-elision's cast forwarding is one case of "this value's provenance is known".
   - *Unwind*: an Owned value live across a throwing operation gets a cleanup release. Each Generic or flipped value
     that becomes a borrow removes its unwind release too; rc-elision removed the rest of them for values that never
     hold a count at a throw.
   - *StoreOld/StoreRetain/ArgAfterCall*: a store or a call is counted as a copy when it is a **move**: bigdrop's
     `it.Next = s_world; s_world = it` (the static's object moves into the new node), Stack.Pop/Queue.Dequeue/ArrayPool's
     `x = slot; slot = null`, the churn compaction, and fresh temporaries handed to `Append`/`Add` and released after.
   - *Arena* (frames tree: `Entity`, `List<Entity>`, `Entity[]` are one cycle-capable component with 2 Fallback store
     sites, `0 part pairs`, so every link in the scene is an arena link): the reparenting store
     `to.Children.Add(moved)` is not shown acyclic, because nothing knows that each entity is in exactly one list.
3. The missing fact is **uniqueness**: "an object held in a slot of key k is held by no other heap slot", and its
   consequence on values, "this value's object is in no heap slot right now" (fresh or taken: **detached**). With it,
   two access paths can be compared by their suffixes instead of their types, a store of a detached value is a move,
   and the owning edges form a forest whose cycles need a descendant, which paths rule out.

---

## 2. The design

One whole-program inference, `Owners` (`src/Il2Wasm/IL/Memory/Owners.cs`), solved in the solve phase after the type
sets and before signatures, groups and thread escape (today once per round; after shift 6's engine, once after its
fixed point and again on a resume, SHIFT-6.md 2.5). Every pass that today asks a type-based alias
question, a freshness question or an "is this a copy" question asks `OwnerFacts` instead. It is a monotone may-analysis
over finite lattices (sets that only grow), so it has a unique least fixed point and does not depend on worklist order
(MEMORY-IR 3.1, 3.5). No run-time check is added anywhere.

### 2.1 Facts

**Per key** (the existing `MemKey` ids: instance field keys, element keys per array element type, statics, ref slots):

- `Shared(k)`: a may-fact. Bottom: false (Unique). k becomes Shared when an object may be in a k slot and in another
  heap slot at the same time (2.3). **Unique(k) = ¬Shared(k)**.
- `Edge(k)`: `Owning` (counted, the default), `Back` (a part's U, today's parts; uncounted while attached) or `Frozen`
  (init-only or persistent: written before the container is published, never after). Back and Frozen are what Groups
  already proves; they are recorded here so every pass reads one table.

**Per value** (per body, after the global solve; computed on demand like `Facts(m)`):

- `Prov(v)`: the may-set of places the value's object may be held by a heap slot at v's definition. Atoms:
  `Key(k)` (loaded from a k slot and still there), `Arg(i)` (whatever the caller passed; resolved through
  `ParamProv`), `Unknown` (an intrinsic, a raw load, a late import, an export's argument). Empty = **detached**.
- `Path(v)`: an **access path** `(Root, Steps)` where Root is `Arg(i)`, `Val(n)`, `Static(k)`, `Var(slot)` or `Any`,
  and Steps is the last `L` = 6 steps (`Field(f)` / `Elem(T)`). A longer path keeps its last six steps and root `Any`.
  Casts, `Unsafe.As`, phis of one path and `ref` locals (`ldelema`/`ldflda` then a load through them) forward the path;
  a call result whose callee summary says it returns a path of a parameter (`ResultPath`, the generalization of
  today's `BorrowReturn`) gets that path with the parameter's path substituted.

**Per method summary** (closed over the call graph, callees first, as `Mods` is today):

- `ParamProv[i]`: the join of every call site's `Prov(argument)`; `Unknown` for methods reached from sites that are not
  planned direct calls (virtual sites join their targets' callers as today; delegates, `calli`, exports: Unknown).
- `ResultProv`, `ResultPath`: what the returned value may be (atoms with `Arg(i)` kept symbolic, so a caller substitutes
  its own arguments' facts).
- `Writes`: a set of `(Path container, int key)`: the slots the method or its callees may overwrite, with the container
  as an access path in the method's own roots (`Arg(i)`, `Static`, `Any`). A store through an unknown pointer is
  `(Any·[], Wild)`. Today's `Mods` is the projection onto keys.
- `Takes`: the `(Path container, key)` slots the method leaves cleared after reading them (`Stack.Pop`,
  `Queue.Dequeue`, `List.RemoveAt` at the last index, `ArrayPool.Rent`): 2.4.
- `ReleaseEffects` stays (finalizers' writes are `Writes` with root `Any`).

### 2.2 The alias test that replaces type-based keys

Two access paths `a = (ra, sa)` and `b = (rb, sb)` may denote the same object only if, walking both from their last
step backwards:

1. while both have steps: if the last keys may not alias by type → **no**; if the key is Unique, the objects are the
   same only if their containers are (in-degree 1), so drop the step from both and continue; if the key is Shared →
   **may** (stop);
2. one side runs out of steps first, at root `r`, while the other still has a step with key `k`: **may** only if
   `Prov(r) ∋ Key(k)` or `Unknown` (r may sit in a k slot);
3. both reach their roots: **may** iff the roots may alias (the same SSA value, or `Prov` overlap, or either is `Any`
   or `Unknown`; two `Arg` roots may alias unless their provenances are disjoint).

A write `(c, k)` conflicts with a borrow `b = (r, s1..sn)` at step `i` iff `k` may alias `si` by type **and**
`MayAlias(c, (r, s1..s(i-1)))`. A release of value `u` (its destroy) conflicts iff some container of the path may be
`u`'s object or below it: with every step Unique and the root guaranteed (Arg by convention, Val by its own count,
Static by the static), **a release never invalidates an all-Unique path**, except through `ReleaseEffects`
(finalizers), which are writes with root `Any`.

This is proof 1 of MEMORY-IR 4.6 with the aliasing changed; proof 2 (threads) is unchanged.

### 2.3 What makes a key Shared (the soundness boundary)

The same boundary Groups uses (MEMORY-IR 5.1): every store of a reference into the heap is seen. A key k becomes
Shared at:

1. a store `c.k = v` with `Prov(v) ∩ {Key(j) for any j, Unknown} ≠ ∅` (a copy of an object still held elsewhere),
   `Arg(i)` atoms resolved through `ParamProv`; and every `j` in `Prov(v)` becomes Shared with it;
2. a value stored into two slots on one path (the same SSA value, or values joined by a phi or a cast, at two store
   sites one of which may reach the other, or one store site in a loop that stores the same value twice);
3. a block copy of references that is not a move (`Array.Copy`, `Buffer.Memmove`, `Rt.MoveRefs` between two live
   arrays): source and destination element keys. The runtime's moves (`Rt.MoveRange`, `MoveRotated`, `GrowInto`, a
   list's grow, as speed-tree modeled them) are moves: no change;
4. `Interlocked.Exchange` is a store and a take; `CompareExchange` is a store whose result keeps `Key(k)`;
5. a store the analysis cannot place: a raw reference store through a pointer (every key Shared), reflection's
   `FieldInfo.SetValue` (every field key Shared), an address store whose targets the type sets do not record, and
   **every key written by a method that was a late import in an earlier round** (late imports are outside the
   solution; their seeds are known from the previous round, `ProgramFacts`). After shift 6's switch there are no late
   imports: a request outside the graph that a shipped compile serves pessimistically makes every key that method may
   write Shared (5.6).

Three refinements, found by the prototype (2.8), keep the boundary from being needlessly coarse:

- **Owning in-degree only.** Uniqueness counts in-edges from Owning keys. A key is `Back` when every store
  `x.U = y` into it stores the object whose Owning slot holds `x` (x is, or is then made, an element or field of y):
  the generalization of the part pair, without its "one D field, fresh stores" conditions (frames tree:
  `e.Parent = parent; parent.Children.Add(e)` and the reparent `moved.Parent = to; to.Children.Add(moved)`). A write
  to a Back slot can never free an object on an owned path (the old target is still held by its own owner), so Back
  stores do not make the target Shared. Whether a Back slot is counted or uses the part protocol stays Groups'
  decision.
- **Frozen values.** A value from a Persistent static, a preinitialized object, a literal or a static's immortal empty
  array (`List<T>.s_emptyArray`) is never freed and holds nothing the program can free: storing it is no violation.
- **Takes count as detached.** A take (2.4) is detached *for 2.3*: `next = n.Next; n.Next = prev` (the in-place
  reversal) and `it.Next = s_world; s_world = it` (bigdrop) do not copy. So takes are computed by the core
  (`BodyOwners.TakeOverwrite`), and piece 3 only plans them.

Locals never matter: an extra count held by a local is not a heap slot. Uniqueness is about heap in-degree, never
about counts, so a borrow or a flip changes nothing here.

### 2.4 Linearity: moves and takes

A value is **detached at a use** if `Prov(v) = ∅` and no store of it (or of a value it is joined with) precedes the use
on any path. Then:

- a store of it into a slot at its last use is a move (no StoreRetain; already so for Owned values) and, new, a store
  of it that is **not** its last use is still a single heap reference: the slot becomes its owner and later uses
  borrow from the slot's path (no retain at the store, no release at the last use);
- **take**: a load `x = c.k` followed on every path by an overwrite of the same slot (same container value, same index
  value, or the same static) with **no operation in between that can throw, is a call, or reads the slot's key**
  (amended 2026-12-05 from impl-2-moves' finding: a throw inside the window would unwind a moved count while the slot
  still points at the object), turns the load into a take. Piece 3 may make a window throw-free by re-loading the slot
  just before the overwrite and sinking a fresh container's store there (conditions in 5.8): `x` holds the slot's count, the overwrite releases nothing.
  Bigdrop's `it.Next = s_world; s_world = it`, Stack.Pop and Queue.Dequeue (`x = a[i]; a[i] = default`), ArrayPool's
  rent; a callee's `Takes` summary makes a call do the same (`list.RemoveAt(list.Count - 1)` after reading the last
  element, when the indices are the same SSA value);
- a fresh temporary passed to a `HandOver` parameter at its last use already moves; ArgAfterCall sites whose argument
  is detached and whose callee stores the parameter get an owned variant regardless of the size rule's estimate.

The churn compaction (`p = a[i]; if (alive) a[w++] = p;` then `RemoveRange`) is a move only with an index relation
(`w ≤ i`, the old slot overwritten later); it is **out of scope** for this shift (risk R5, accepted by the lead) and
stays counted. It is the **next step after this shift**: speed-churn measured the churn update loop at 100 us against
NativeAOT's 70, and NativeAOT with the same two count updates written by hand at 117 us, so the whole remaining churn
gap is the count on that store.

### 2.5 Acyclicity

The Unique, Owning keys form a forest by construction (in-degree at most one). A cycle through them needs a store of a
value `v` into a container `c` that is `v` itself or below it. Groups gets one new store reason, `Owned`, for a store
`c.k = v`, k Unique and Owning, proven by either rule:

- **detached root**: `v` is detached at the store, and `c`'s access path was evaluated after `v` was detached (each load
  of it dominated by the take or the allocation), from a root that cannot be below `v` (a Unique static, a fresh value,
  or a root whose `Prov` is disjoint from the keys reachable from `v`'s type set), with every step Unique. Nothing
  attached is below a detached object, so `c` is not below `v`. This subsumes Fresh, FreshParameter, Construction and
  Iso (a fresh container or value) and speed-tree's tree stores (a builder storing a node it just made);
- **depth**: `v` and `c` have access paths from the same root object with every step Unique, `c`'s strictly shorter
  than `v`'s, and the only writes between `v`'s evaluation and the store are takes or in-place moves within the
  containers of `v`'s own path (a depth is a property of the object when in-degree is one; such writes only detach
  `v` or keep its depth). The frames tree's reparenting (`moved` read at depth 4, `to` at depth 2, `RemoveAt` in
  between) is this case.

Down, FreshBelow, Reversal, Null, Persistent and the part pairs stay as they are. A component whose every closing hub's
stores are proven leaves the arena; nothing in the run-time fallback changes (the drop check, the owner-chain search,
no partial drop: MEMORY-IR 11). Back edges (parts) keep their protocol; Owners only reads the pair from Groups.

### 2.6 What this replaces

| Today (local proof) | Becomes |
|---|---|
| Borrows proof 1, type-based key aliasing; strict groups and strict number stores (speed-dispatch); four-step paths (speed-churn); self-stores' special case | `OwnerFacts.Conflicts` (2.2); paths of six steps; self-stores are a case of 2.2 |
| "Generic" values: casts (rc-elision's cast forwarding), call results without `BorrowReturn`, `ref` locals | `Path(v)` forwarding and `ResultPath` |
| `BorrowReturn` summaries, `NotFresh`/`FreshReturn` | `ResultPath`, `ResultProv` (empty = fresh) |
| InitStores' known-null old value for a fresh container | kept; a take's overwrite adds "old value moved out" |
| Groups' Fresh, FreshParameter, Construction, Iso, tree stores (speed-tree), FreshBelow's holds | `Owned` (2.5); FreshBelow and Down stay |
| rc-elision's unwind elision, held-type filter, raw primitive store width | ported unchanged (piece 3, piece 1) |
| Exact release ranges, CopyThis (speed-churn), preinitialized comparer devirtualization, null-split inlining (speed-dispatch) | not ownership: left to shifts 3 and 6 (PLAN 3.4) |

Each replaced rule keeps its switch until its port is measured equal or better, then the switch is removed with the
old code, in the same piece.

### 2.8 Prototype result (design lead, `work/shift-2`, `IL2WASM_OWNERS_TRACE=1`)

`UniqueProto` in `Memory/Owners.cs`: the per-key solve with interprocedural argument and result provenance, phis,
casts, frame variables; no takes, back edges, frozen values or struct values yet. On the frames build it marks 76 of
208 stored counted keys Unique (36.5%) in 55 ms; on linked_list 63 of 186. The reasons it gives for the keys that
matter are exactly the three refinements above: `Entity.Children` and `Item.Data` are Unique; `Elem(Entity)` is
Shared only by `Entity.Parent` (a back edge); `List<T>._items` only by `s_emptyArray` (a frozen value);
`ListNode.Next` and `Item.Next` only by the reversal and the push-front (takes). Piece 1 starts from this code.

---

## 3. Interfaces

### 3.1 The core API (`Memory/Owners.cs`, piece 1)

```csharp
namespace Il2Wasm.IL.Memory;

public enum ProvAtom : byte { Key, Arg, Unknown }

/// A may-set of places an object may be held (2.1). Empty = detached. Interned like IdSet.
public readonly record struct Prov(IdSet Keys, uint Args, bool Unknown)
{
    public static readonly Prov Detached;
    public bool IsDetached => Keys.IsEmpty && Args == 0 && !Unknown;
    public Prov Join(Prov o, SetPool pool);
}

/// An access path: a root and its last steps (2.1). Root Any = an unknown prefix.
public enum PathRoot : byte { Arg, Val, Static, Var, Any }
public sealed class AccessPath : IEquatable<AccessPath>
{
    public const int MaxSteps = 6;
    public readonly PathRoot Root; public readonly int Index;        // Arg i, Val node id, Static key, Var slot
    public readonly PathStep[] Steps;                                 // PathStep as in Facts.cs (key id, Elem flag)
    public AccessPath Append(PathStep s);                             // keeps the last MaxSteps, root Any past that
    public AccessPath Substitute(Func<int, AccessPath?> argPath);     // a callee's Arg(i) root -> the caller's path
}

public readonly record struct SlotRef(AccessPath Container, int Key);   // Key = -1: every key (Wild)

public enum KeyEdge : byte { Owning, Back, Frozen }

public sealed class MethodOwners
{
    public Prov[] ParamProv = [];
    public Prov ResultProv;
    public AccessPath? ResultPath;
    public bool ResultIsolated;                     // fresh and holding only fresh or frozen values (5.7)
    public IReadOnlyList<SlotRef> Writes = [];      // sorted, capped (2.7); Wild entry when capped
    public IReadOnlyList<SlotRef> Takes = [];
}

public sealed class OwnerFacts
{
    public static OwnerFacts Of(ProgramSolution sol);                 // solved on first use; Top when switched off
    public bool IsTop { get; }                                        // every answer the top: consumers keep their old rule
    public bool Unique(int key);
    public KeyEdge Edge(int key);
    public MethodOwners Method(MethodDesc m);                         // Top for a method outside the solution
    public BodyOwners Body(PlanContext ctx);                          // per-body values, memoized per plan
    public bool MayAlias(AccessPath a, AccessPath b, BodyOwners where);
    /// Does a write to (c, k) break a borrow of `path`? (2.2) The reason is for Borrows' statistics.
    public bool Conflicts(SlotRef write, AccessPath path, BodyOwners where, out ConflictReason why);
    public string Dump(MethodDesc? m = null);                         // IL2WASM_OWNERS_DUMP
}

public sealed class BodyOwners
{
    public Prov Prov(Node v);
    public AccessPath? Path(Node v);
    public bool DetachedAt(Node v, Node use);
    public Node? TakeOverwrite(Node load);         // the store that makes `load` a take (2.4), or null
    public IEnumerable<(Node call, SlotRef slot)> CallTakes(Node load);
}

public enum ConflictReason : byte { None, TypeAndPath, SharedStep, RootAlias, Wild, Finalizer, Thread }
```

`Facts.cs` gets two `RcCategory` values, `Take` and `Move` (for the counts a take or move still leaves, so their
executed counts show in 9.1), and `StoreReason` (Groups.cs) gets `Owned`.

The stub of this API (every answer Top, `IsTop` true) is on `work/shift-2` in `Memory/Owners.cs`, so pieces 2–4 build
against it from the start; piece 1 replaces the bodies, never the signatures.

### 3.2 IR shapes

No new IR operation. A take is planned as: the load's value is Owned with **no** retain (lowering reads
`MethodPlan.Loads[load] = LoadKind.Take`), the overwrite's old-value release is skipped
(`MethodPlan.Stores[store] = StoreKind.InitAfterTake`, lowered like `Init`). `LoadKind` and `StoreKind` gain those
values (Facts.cs, piece 1). The verifier (`Verify.cs`) checks a take: the load is Owned from its definition, the
overwrite is on every path before any read of the slot, and the slot is not read in between (check 10, piece 3).

### 3.3 Switches (SPEC 5)

- `IL2WASM_NO_OWNERS=1`: `OwnerFacts` answers Top (every key Shared, every Prov Unknown, no paths): every consumer
  falls back to today's behaviour. `IL2WASM_OWNERS_BREAK=1`: every key Unique (tests must fail).
- `IL2WASM_NO_TAKES=1` / `IL2WASM_TAKES_BREAK=1` (piece 3), `IL2WASM_NO_OWNED_STORES=1` / `IL2WASM_OWNED_STORES_BREAK=1`
  (piece 4), `IL2WASM_NO_PATH_ALIAS=1` (piece 2: proof 1 with type aliasing).
- `IL2WASM_OWNERS_DUMP=file`: every key's Unique/Shared with the first site that made it Shared, every method summary,
  sorted (two builds give the same file). `IL2WASM_OWNERS_TRACE=1`: sizes and time.

### 3.4 Budget

The solve is a single pass over the reached bodies (the summaries already built), plus the call-graph closure that
`Mods` does today. `Writes` per method is capped at 64 entries (past that: one Wild entry per key, i.e. today's Mods).
Target: under 5% of compile time and under 5% more peak memory on the bench and the self-build (MEMORY-IR Q14).

---

## 4. Migration plan

1. Piece 1 lands `OwnerFacts` behind `IL2WASM_NO_OWNERS` with no consumer: modules are byte-identical to main.
2. Pieces 2, 3, 4 switch their consumers over one rule at a time, each with its switch, measured with piece 5's tool
   against main and against the switch off. A replaced rule's old code is deleted once the port is equal or better
   on every kernel (and the suites pass).
3. The design lead merges pieces into `work/shift-2` as they land, runs the suites (default, cycles, threads; shipped
   and checked), `tools/bench-ab.mjs` and `tools/frames-ab.mjs` against main, and updates docs/MEMORY-IR.md (sections
   2, 4.6, 5.2, 9.1) at the end.

---

## 5. Pieces

No two pieces own the same file. "Tests" are IL test programs in the piece's range (prefix by kind: `f` framework,
`c` cycles, `t` threads, plain programs unprefixed), each with a negative twin run under the piece's `*_BREAK` switch.

| # | Piece (thread) | Owns | Depends on | Tests |
|---|---|---|---|---|
| 1 | **core** (`shift-2-core`) | `Memory/Owners.cs` (new), `Memory/OwnersDump.cs` (new), `Memory/Facts.cs`, `Memory/Summary.cs`, `Memory/Solver.cs` | — | 550–557 |
| 2 | **borrows** (`shift-2-borrows`) | `Memory/Borrows.cs`, `Memory/RedundantLoads.cs`, `Memory/Idioms.cs` | 1's API (the stub on `work/shift-2` from day one) | 558–565 |
| 3 | **moves** (`shift-2-moves`) | `Memory/Plan.cs`, `Memory/Signatures.cs`, `Memory/Canon.cs`, `Memory/InitStores.cs`, `Memory/Verify.cs`, `Lower/FunctionLowering.Plan.cs` | 1's API | 566–573 |
| 4 | **acyclic** (`shift-2-acyclic`) | `Memory/Groups.cs`, `Memory/StoreKinds.cs`, `Memory/OwnedStores.cs` (new), `Lower/Groups.cs`, `Lower/Parts.cs` | 1's API | 574–583 (cycles: `c574`–`c583`) |
| 5 | **measure** (`shift-2-measure`) | `tools/rc-share.mjs` (new), `tools/il-rcstats.mjs`, `Lower/RcStats.cs` | — | the tool's own check (below) |

Range 584–599 stays with the design lead for regressions found while merging.

### 5.1 Piece 1: core

Starts from the prototype (2.8). Implements 2.1–2.4's facts and 3.1's API, including takes and the three
refinements of 2.3 (back edges, frozen values, takes as detached), struct values with references (`Dictionary.Entry`),
address stores placed through the type sets, and block copies (rule 3): `Prov` and `Path` per value, `ParamProv`, `ResultProv`, `ResultPath`,
`Writes`, `Takes`, `Unique(k)` with 2.3's boundary, `MayAlias` and `Conflicts`. Ports rc-elision's
`Solver.HeldTypes` exact element sets and the raw primitive store width (7b81133, Summary/Solver parts) since they sit
in its files. Adds `RcCategory.Take/Move`, `LoadKind.Take`, `StoreKind.InitAfterTake` (Facts.cs) in its first commit,
so the consumers compile against them.

Tests: 550–557: programs whose output depends on a slot written through an alias the suffix test must see (two
dictionaries, two lists sharing an array through `CollectionsMarshal`, a node stored in two lists, `Array.Copy`
between live arrays, `Interlocked.Exchange` of a slot, reflection `SetValue`, a raw `Unsafe.As` store); each must pass
default and checked, and fail (checked trap or leak report) under `IL2WASM_OWNERS_BREAK=1`. `IL2WASM_OWNERS_DUMP`
twice gives the same file (determinism).

### 5.2 Piece 2: borrows

Replaces proof 1's type-based alias with `OwnerFacts.Conflicts` (2.2) for writes, calls (`Writes`, substituted at the
call) and releases; paths up to six steps; `Path` forwarding for casts, `ref` locals and `ResultPath` call results
(the Generic category); drops strict groups, strict number stores and the self-store special case once
`IL2WASM_NO_PATH_ALIAS=1` is measured worse. Target: FlipField/FlipElem/FlipVar and Generic close to zero on the bench
and frames kernels.

Tests 558–565: a borrow across a write to the same field of another object (holds), of the same object through an
alias (flips: checked trap under the break), a Shared step, a finalizer that writes the path, a filter (7.2), a
four-to-six step path, a threaded program (proof 2 unchanged).

### 5.3 Piece 3: moves

Takes (2.4) in the planner and lowering (`LoadKind.Take`, `StoreKind.InitAfterTake`), with the verifier's check 10;
detached values stored at a non-last use; detached arguments choosing an owned variant; port rc-elision's unwind
elision (FunctionLowering.Plan.cs `FindUnwindFree`) and cast forwarding (Plan side), with f224's test renumbered into
the range. Target: bigdrop's StoreOld/StoreRetain, the dictionary's and list_sort's ArgAfterCall and Unwind.

Tests 566–573: push-front on a static and a field, Stack/Queue pop, ArrayPool rent/return, a take whose overwrite is on
only one path (no take), a take with a read of the slot in between (no take), a take across a throw, exceptions and
finally on every path; each fails (double free trap or leak) under `IL2WASM_TAKES_BREAK=1`.

### 5.4 Piece 4: acyclic

`StoreReason.Owned` (2.5) with the detached-root and depth rules; Fresh, FreshParameter, Construction, Iso and the tree
stores re-expressed as the detached-root rule and their old code removed when coverage is equal or better
(`IL2WASM_GROUPS_TRACE` per-reason counts on the suites' programs); speed-tree's c230/c231 negatives and c232 shapes
ported. Target: frames tree's `Entity` component leaves the arena (0 Fallback sites), the self-build's arena sites
reported (shift 5 uses them).

Tests c574–c583: a reparenting tree (frames tree's shape), a reparent into a descendant (must stay in the arena and
free with its group), a child-array tree, a doubly linked list, a graph that really is cyclic, a detached subtree
reattached, a move under exceptions; each negative fails (leak report) under `IL2WASM_OWNED_STORES_BREAK=1`.

### 5.5 Piece 5: measure

`node tools/rc-share.mjs [--kernels bench,frames] [--switch IL2WASM_NO_X ...] [--json out]`: builds every bench kernel
and frames scene alone, plan and naive (the naive builds cached by the compiler's commit hash), and prints 1.2's table:
executed, avoidable and static share, and the top categories; with `--switch`, one column per switch (1.3's table).
`il-rcstats.mjs` gains the static and avoidable shares in `run` and `share`. `RcStats.cs` tags the new categories and
the generated destroy's null releases (bench tree's floor). Check: the tool's numbers for main equal section 1.2's
within run-to-run noise, twice in a row.

---

### 5.6 The seam with shift 6 (lead DECISION 2026-12-05, point 6)

Shift 6 replaces the rounds by one optimistic fixed point and runs the memory solver after it, on the marked set with
the final facts; the helpers the plan picks become roots and the engine resumes. Shift 2 keeps that contract:
`OwnerFacts` is solved by the memory solver from the marked set and final facts only, and adds no helper of its own
(takes lower to plain loads and stores; `StoreReason.Owned` only removes arena helpers). Once shift 6's engine lands,
2.3 rule 5 (late imports' keys Shared) becomes "every store of a marked node is seen", and a late request served with
Bottom facts in a shipped compile makes every key it may write Shared. `Memory/TypeSets.cs` is not shift 2's: shift 6's
`values` piece may move it into `Reach/Dataflow/TypeSets.cs`.

### 5.7 The seam with shift 3 (lead DECISION: one take analysis, owned by shift 2; agreed with design-lead-3)

1. The take shape (a load, then an overwrite of the same slot on every path, no read of the slot or call that may read
   or free it in between) is computed by the core for **every key, shared or not**, from the whole-program solve,
   without a plan: `OwnerFacts.TakeOverwrite(MethodDesc m, Node load)` and `OwnerFacts.CallTakes(MethodDesc m, Node load)`
   (in the stub). `BodyOwners.TakeOverwrite` / `CallTakes` read the same memo. Shift 3's `IOwnershipFacts.TakeAt(m, load)`
   forwards to `OwnerFacts.TakeOverwrite(m, load)`; its interim detector in `Memory/Handoff.cs` is deleted when piece 1
   lands.
2. Piece 3 plans a take (`LoadKind.Take`, `StoreKind.InitAfterTake`) when the key is not shared, **or** when shift 3's
   `IThreadFacts.HandoffAt(m, load) == HandoffOp.Take`. The planner does not decide sharing; it asks `IThreadFacts`
   (today's `KeyMayBeShared` is `ClassOf(key) == Shared`). This replaces R3's "takes on a shared slot are not takes".
3. Lowering: piece 3 lowers `LoadKind.Take`/`InitAfterTake` as a plain load and nothing for unshared keys; for a load
   where `HandoffAt == Take` it calls `FunctionLowering.EmitTakeLoad(addr)` (shift 3's piece counts, in
   `FunctionLowering.Threads.cs`), which emits the exchange, and the `InitAfterTake` store emits nothing. A move store
   into a handoff key calls `EmitPutStore(addr, value)` → old.
4. `Verify.cs` check 10 holds unchanged for both kinds.

The rest of `IOwnershipFacts`: `ConsumesParam` = `Signatures.Of(m).Params[index] == HandOver`; `UniqueLastUse` = the
argument is at its last use and `BodyOwners.DetachedAt(arg, call)`; `IsFreshResult` =
`MethodOwners.ResultProv.IsDetached && MethodOwners.ResultIsolated` (the result's reachable slots hold only fresh or
frozen values).

### 5.8 Answers to implementers

- **borrows, path length (2026-12-05):** `BorrowPath.MaxSteps` is 6 (capacity) and `BorrowPath.DefaultSteps` is 3
  (today's limit) on `work/shift-2`; `Then(step, limit)` extends up to a limit. Every existing caller keeps three steps
  (modules unchanged). Borrows asks for six through `Then(s, 6)` when `!OwnerFacts.IsTop` and `IL2WASM_NO_PATH_ALIAS`
  is off. The `BorrowPath.DefaultSteps` uses in Borrows.cs (line ~509) and Signatures.cs (~482) were edited by the
  design lead in the same commit: merge `work/shift-2` before touching those lines. Refining (old type test AND
  `Conflicts`) is the right reading of 5.2.
- **acyclic, target (2026-12-05):** the implementer measured `Entity` out of the arena on main through the part list
  (`Entity::Children <- Entity::Parent: taken`, 0 sites in capable components). Piece 4's targets are now: (1) `Owned`
  subsumes Fresh, FreshParameter, Construction and Iso with equal or better coverage on the suites' programs and the
  bench (per-reason counts), old reasons removed; detached-root and depth rules with steps once the core answers;
  (2) sites in capable components for the bench, the frames and the self-build modules reported before and after (the
  self-build's are shift 5's input); (3) c230–c232 ported with speed-tree's FreshBelow fix (a correctness fix) as is.
  The TypeSets.cs half of speed-tree is shift 5's file (lead DECISION) and not ported here. Piece 4 may add
  `Memory/OwnedStores.cs` (a partial of GroupBuilder); new files of a piece are its own without listing. Target 1.2a's
  "0 Fallback sites" stands as a check, not a goal. The "untagged 28%" of frames tree is to be attributed by piece 4
  (part-list protocol or arena) with il-rcstats.

- **shift 5's hooks (design-lead-5's QUESTION, 2026-12-05):** shift 5's stub files (`Memory/ReflectWrites.cs`,
  `WideSets.cs`, `GroupSplit.cs` and its 6-line `TypeSets.cs` change, commit 0030977's `src/` part, unchanged) are on
  `work/shift-2` so the hooks compile; they are shift 5's files. Hooks: **A** (acyclic, Groups.cs ~623: close only
  field hubs with `S.ReflectionSettable(f)`, flag from `S.ReflectionSetsFields`), **C** (acyclic, `TargetsNode` and the
  holder-hub branch ~470: `S.HoldsTyped(k)`, a wide set through `S.ExpandWide(w, declared)` where Top reads
  `ConeNode(declared)`), **D** (acyclic, after the components ~2363: `GroupSplit.Check(S, facts)`, in the same commit as `GroupFacts.ClosingHubs` for impl-5-split: `List<(int Group, string Hub, string? Why, int Proven, int Stores)>`, filled in the capable-hub loop after the numbering), **B** (core,
  Solver.cs ~707 and ~761: Persistent refuses only fields with `ReflectionSettable(f)`). Each is byte-identical until
  shift 5's piece lands; each goes in its own commit naming the hook. **Update (design-lead-5, 21:52):** hook C is
  dropped (impl-2-acyclic removes it); hook **E** (acyclic, the delegate model: one node per `S.DelegatePseudoTypes`
  entry with D's slots and its own target hub to t only; a slot holding a pseudo-type id points at it) is added once
  shift 5's stub for `DelegatePseudoTypes`/`DelegateOfPseudo` is on a commit, which the design lead copies into
  `work/shift-2` as with 0030977.

- **moves (2026-12-05 22:10):** the re-load-and-sink rewrite (Memory/Moves.cs) is allowed when the container F is
  fresh and not escaped, F.g is not read between the store's old and new place, F is not live into a handler covering
  the window, and the rewrite is idempotent under Canon. Moves.cs's local take detector lives only while
  `OwnerFacts.IsTop`; the core's TakeOverwrite takes over its window rule. Remaining list_sort (comparer through a
  delegate) and dictionary (`_entries` held for a returned ref) counts are shift 5's and shift 3's.
- **acyclic, hook E (22:01, confirmed by design-lead-5):** every capable component holding D's node or a (D, t) pseudo
  node is unioned before numbering; c717 (work/shift-5-wide) is its regression test.

- **reflection, hooks A/B (22:15):** impl-5-reflect's per-field text is taken (Groups.cs: owned-field and delegate-target
  rules, piece 4; Solver.cs: both Persistent checks, piece 1). Parts and part lists are refused per field: a candidate
  is refused when any of its fields is `ReflectionSettable`. Byte-identical against shift 5's stub.

- **parallel lowering, shift 1 (22:16):** the solution is frozen when the solve ends and lowering only reads it.
  Whole-program answers come from one `ProgramSolution.Freeze()` (piece 1), called last in the solve, which also
  builds OwnerFacts. Per-key memos are `ConcurrentDictionary.GetOrAdd` of a pure function of the key (BodyOwners per
  method, GroupFactsAdapter, SimpleGroups). Counters are Interlocked (piece 4). Serial bytes stay the same.
  ThreadEscape's caches are shift 3's.

- **Ir/Ownership.cs (lead DECISION 22:33):** shift 2's file, assigned to piece 3 (moves), whose Plan.cs reads its bases
  and naive liveness. The LINQ-in-a-loop miscompile (a readonly receiver taken for a write of a span local) was fixed
  ahead of the pieces by design-lead-2 (ed51edc9, f586/f587), sent to main on its own.
- **ConditionalWeakTable leak (lead DECISION 22:15):** c584/c585 in my range. Root cause: a failed drop check's
  outside number is not lowered for references that turn inside (a member adopted under the top after the check) or
  for the hold an ownerless member gives back (Runtime.cs AdoptedUnderNote, HoldNote). A checked-build trap on the way
  was a dependent released at count zero by OnDestroy after it died in the same ArenaDestroyPlain (ObjectMarks
  ReleaseDependent, as arena.clear's rt.release_live). Being verified; sent to main on its own after the LINQ fix.

- **piece 4b, arena run time (lead QUESTION 00:08, design-lead-2's own after acyclic was archived):** (1) stores through
  an address derived from a known object lowered as Link on that container instead of LinkAt (no SlotOwner page lookup,
  no arena_is_slot); (2) the remaining LinkAt's is_slot from an inline per-type slot bitmap; (3) arena_visit's callers
  on the self-compile profiled, the slot-bits path where a visit only collects linked slots. Each on a switch,
  measured on frames, bench and the self-compile profile (SHIFT-5.md 1.2a: arena_is_slot 15.5%, arena_visit 15.6%).
  (4) (lead DECISION 00:30, amended 00:34 per design-lead-3) the arena's group, stripe and region locks (about 7% of
  proof 3): compile time only. A cycle group whose member allocation tokens are all Local (shift 3's
  IThreadFacts.OfToken / TokensOf, Memory/Threads.cs) lowers its LockGroupOf, StripeLock and Region* calls to the plain
  arena paths; a group with any Sendable or Shared member keeps every lock. No run-time processor or thread-started
  check. The runtime side is shift 2's; the lowering hook in FunctionLowering.Threads.cs goes through design-lead-3.
  Implementer: impl-2-arena (thread shift-2-arena).
- **merged into work/shift-2 (00:37):** acyclic 2c23e691 (9c384854), moves 20d8d35 (7632f09f, with a6bb436, the
  FunctionLowering.cs hook that shift 1's own replaces when it lands).
- **__Canon cone (lead DECISION 00:20, scope 00:22), b316e01e, to main on its own:** Solver.ConeOf gives every
  canonical form (__Canon, __UniversalCanon, any instantiation holding one) the full cone, as object. On main the
  modules for frames, bench and single-threaded shared-code programs are byte-identical; t649's module changes by 22
  bytes and its flakiness is unchanged (the shift-3 handoff race). The fix is for the type and token solves' sets
  (shift 3's token solve, shift 5's TypeSets.Filter).
- **queued Groups.cs follow-ups (design-lead-5, 00:37; tests c720, c725 on work/shift-5):** (1) site hubs per holder:
  at a store site read HoldsIds(HolderKey(f, h)) for each h in the receiver's set instead of FieldHubs(f, static type);
  (2) AddDependentPairs per holder key instead of creation sites, so canonical code no longer gives up.

## 6. Risks

- **R1, soundness of Unique.** A store the analysis does not see makes a borrow unsound (a use after free). Mitigation:
  Groups' boundary reused verbatim; late imports' keys Shared; `IL2WASM_OWNERS_BREAK` negatives; every merged piece runs
  the full suites checked (the checked build traps a release too many and, with `IL2WASM_CHECK_LIVE=1`, a read of
  freed memory). Fix forward on a finding: the key that should have been Shared is a one-line boundary rule.
- **R2, compile time.** `Writes` with paths is larger than `Mods`. The cap (3.4) bounds it; piece 1 reports the solve's
  time and memory on the bench and the self-build, and the shift is not ready while it is over 5%.
- **R3, threads.** Uniqueness is about heap in-degree and does not make a slot thread-local; proof 2 and the thread
  escape stay. Takes on a shared slot are not takes (the slot may be read by another thread): piece 3 asks
  `KeyMayBeShared`.
- **R4, static share's floor.** Destroy functions and unwind releases of really-owned values (fresh objects live
  across a throw) are a floor in the static share; the realistic target there is 75–85%, against the executed and
  avoidable shares near 99%. The owner should judge the shift by the avoidable executed share and the frames times;
  both are reported.
- **R5, out of scope.** The churn compaction (an index relation) and Koka-style reuse (a run-time uniqueness test,
  rejected in MEMORY-IR 10) are not attempted. The compaction stays counted; speed-churn measured it at NativeAOT's
  speed with the same counts written by hand.
- **R6, interface churn.** Pieces 2–4 code against the stub before piece 1 is done. The stub on `work/shift-2` answers
  Top, so their code is correct (and changes nothing) from the start; the API above is frozen except by an answer
  here.
