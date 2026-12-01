# Speed against NativeAOT-LLVM's WebAssembly build (claude/speed, from 2026-11-28)

SPEC 1: anything il2wasm compiles is faster than the same program under NativeAOT, measured against NativeAOT-LLVM's
WebAssembly build in the same engine, with no frame spikes. This file keeps every kernel's and scene's figures,
before and after each change of the speed work.

## How it is measured

- `tools/bench.mjs` and `tools/frames.mjs` now build il2wasm's side with the **IL front end** (tools/il-build.mjs:
  the sources plus a Main as one .cs, Roslyn to IL, then the IL tests' `framework` mode against a framework built by
  tools/build-corelib.mjs). Until 87a75e2 they built with the old C#-source front end, so their figures said nothing
  about the IL front end. frames builds one module and passes the scene as the program's argument.
- Run on the homelab through its heavy lock (`bash tools/homelab.sh claude/speed bash /c/Users/Levi/hl/speed-run.sh
  <label>`), against the NativeAOT-LLVM builds made on the desk (the homelab has no Emscripten SDK) in
  C:/Users/Levi/hl/speed-s1 (`--aot-dir`); `DOTNET_GCHeapHardLimit=0x200000000` and an 8 GB private-bytes watchdog.
- bench: best of five repetitions in a process, best of 3 runs. frames: 1,000 warm-up frames, 6,000 timed, the
  lowest of 3 runs per statistic, `--js-young 32`. The homelab is shared: another session's job can hold the other
  heavy slot, so NativeAOT's own figures move between runs too (compare ratios from one run).

## Baseline: main 9631e4b (run "base", 2026-11-28)

bench (ms; ratio = il2wasm / NativeAOT-LLVM wasm):

| kernel | NativeAOT | il2wasm | ratio |
|---|---|---|---|
| dictionary | 6.4 | 9.7 | 1.53x |
| word_count | 3.0 | 2.9 | 0.96x |
| strings | 2.8 | 4.2 | 1.48x |
| tree | 10.0 | 29.4 | 2.95x |
| list_sort | 47.2 | 35.9 | 0.76x |
| linq | 25.1 | 20.3 | 0.81x |
| nbody | 1.9 | 2.8 | 1.48x |
| shapes | 1.4 | 1.9 | 1.38x |
| linked_list | 3.5 | 12.6 | 3.62x |
| **geometric mean** | | | **1.46x** |

Peak memory 16.0 MB against 71.3; code 447.2 KB against 1,328.4 KB (+170 KB of JavaScript); build 14.8 s.

frames (ms):

| scene | side | median | p99 | p99.9 | worst | mean | peak MB |
|---|---|---|---|---|---|---|---|
| churn | NativeAOT | 0.063 | 0.128 | 1.580 | 1.758 | 0.078 | 59.3 |
| | il2wasm | 0.164 (2.61x) | 0.265 | 0.755 | **3.914** | 0.180 | 16.0 |
| collections | NativeAOT | 0.008 | 0.041 | 1.442 | 2.227 | 0.012 | 59.3 |
| | il2wasm | 0.012 (1.46x) | 0.160 | 1.006 | 1.177 | 0.018 | 16.0 |
| strings | NativeAOT | 0.015 | 0.051 | 0.260 | 4.548 | 0.018 | 59.3 |
| | il2wasm | 0.026 (1.75x) | 0.049 | **0.332** | 2.530 | 0.027 | 16.0 |
| tree | NativeAOT | 0.045 | 0.098 | 4.432 | 6.868 | 0.065 | 59.3 |
| | il2wasm | **0.695 (15.6x)** | 2.686 | **10.022** | **12.711** | 0.787 | 32.0 |
| bigdrop | NativeAOT | 0.005 | 0.023 | 8.890 | 15.456 | 0.043 | 71.1 |
| | il2wasm | 0.004 (0.81x) | 0.010 | 1.848 | 2.838 | 0.009 | 16.0 |

Mean frame, geometric mean over the five scenes: 1.70x NativeAOT's; medians 2.43x. bigdrop runs (the destroy depth
queue, claude/il-destroy-depth, is on main): S1-BARS' bug 4 is closed.

Since S1-BARS (2026-11-24, 2.69x) claude/il-codegen-speed's struct and box work brought nbody from 14.7x to 1.5x and
list_sort and linq below NativeAOT. tree (1.71x on that branch, now 2.95x) and the frames' tree scene (4.65x then,
15.6x now) went back with the cycle groups' run-time fallback (S2, main 9631e4b): Entity's Parent and Children make
it a cycle group, and the tree kernel pays too.

## The biggest measured cause: the cycle groups' run-time fallback (not this branch's to change)

The same main build with `IL2WASM_NO_GROUPS=1` (cycles leak: measurement only), run "nogroups":

| | main | IL2WASM_NO_GROUPS=1 |
|---|---|---|
| bench geometric mean | 1.46x | 1.21x |
| tree | 2.95x | 1.35x |
| linked_list | 3.62x | 1.60x |
| frames tree, median / p99.9 / worst | 15.6x / 2.26x / 1.85x | 5.28x / 0.42x / 0.88x |
| frames churn, worst frame | 3.914 ms (2.2x) | 0.469 ms (0.11x) |

TreeNode (Left, Right), ListNode (Next) and Entity (Parent and a List<Entity>) are cycle-capable, so they are made
with the arena prefix and their stores go through Rt.ArenaLink/ArenaUnlink. Profiles (V8 --cpu-prof, self time):
the tree kernel spends 12.6% in Rt.JoinOwned, 11.7% in AllocObjectArena, 5.8% ArenaVisit, 5.7% ArenaLinkJoined, 5.3%
ArenaFree; linked_list 12.9% ArenaDestroyPlain, 7.1% LinkMembers, 5.8% ArenaLink, 5.5% ArenaLinkCore, 4.6%
ArenaUnlinkOld (the reversal loop links and unlinks every node); the frames tree scene 8.4% ArenaRelease and 5.0%
ArenaRetain besides the counting. Reported to the coordinator for the groups work (Lower/Groups.cs, Memory/Groups.cs,
StoreKinds): this branch keeps out of those files.

## Round 2 (2026-11-29): bounds facts, foreach borrows, constant divisors

Runs "cur" (base: claude/speed cc8b5fa, which already had the borrowed returns through throw helpers, the static hoist
and the inline frames) and "fe2" (c50859e), both on the homelab through speed-run.sh, same NativeAOT-LLVM builds.

| kernel | NativeAOT | il2wasm cur | ratio | il2wasm fe2 | ratio |
|---|---|---|---|---|---|
| dictionary | 6.3 | 8.2 | 1.32x | 7.6 | 1.22x |
| word_count | 3.0 | 4.7 | 1.57x | 2.7 | 0.92x |
| strings | 3.0 / 2.8 | 3.7 | 1.25x | 3.8 | 1.36x |
| tree | 11.0 / 9.9 | 42.3 | 3.83x | 28.4 | 2.88x |
| list_sort | 44.6 / 46.1 | 33.0 | 0.74x | 32.6 | 0.71x |
| linq | 21.2 / 21.4 | 20.5 | 0.96x | 19.3 | 0.90x |
| nbody | 1.9 | 2.8 | 1.49x | 2.8 | 1.48x |
| shapes | 1.3 | 1.9 | 1.42x | 1.6 | 1.19x |
| linked_list | 3.4 / 3.8 | 12.2 | 3.63x | 12.0 | 3.21x |
| **geometric mean** | | | **1.56x** | | **1.36x** |

(The homelab is shared and its times move between runs: compare ratios. Code 480.7 KB to 446.1 KB.) On the desk
machine, a quieter one: nbody 1.70x to 1.60x and shapes 1.50x to 1.30x from the bounds facts alone.

frames, fe2 (median / p99.9 / worst, ratio to NativeAOT): churn 2.35x / 0.19x / 0.18x, collections 1.29x / 0.53x /
0.43x, strings 1.74x / 0.50x / 0.18x, tree 11.4x (15.6x before) / 2.46x / 2.05x, bigdrop 0.95x / 0.25x / 0.18x.
Only tree's p99.9 and worst stay above NativeAOT's: the cycle groups' (another stream).

What was built (each has its IL2WASM_NO_ switch and a test):

- **Bounds facts** (Ir/BoundsFacts.cs, IL2WASM_NO_BOUNDS_FACTS, f71_bounds_facts). An array access whose index a dominating
  branch proves below the array's own length (`for (i < a.Length)`, `(uint)i < (uint)a.Length`, `i >= 0 && i < a.Length`),
  with the index not negative (a constant, or a counter that starts at a constant and steps by one under such a
  branch), loses its null and bounds checks; so does an access into a `newarr` of constant length by a constant or a
  compare with a constant, and the length of such an array is its constant. nbody had 8 `rt.elem_addr` calls in its
  loops, none now. The machine code before (V8 --print-wasm-code) showed the checks and a second length load per
  element; after, the inner loop is 42 instructions against NativeAOT's 35.
- **foreach over a List** (Ir/Importer.cs EmptyFinally, IL2WASM_NO_EMPTY_FINALLY; Memory/Borrows.cs, IL2WASM_NO_STRUCT_FIELD_BORROWS;
  f72_foreach_borrow). The `finally { Dispose(); }` of a struct enumerator whose Dispose is empty is not imported as a
  region, so `sum`, the element and the rest of the loop are SSA values instead of frame variables; the element read
  from `_current` of the enumerator variable is a borrow when only the enumerator's own methods get its address, and
  a call that is given the variable's address ends it. Walk(Entity)'s loop had a retain and a release per element; it has none.
- **Division by a constant** (IL2WASM_NO_CONST_DIV, f73_const_div): one instruction, not the helper's call, for a divisor
  that is neither 0 nor -1.
- **Inline frames off by default** (IL2WASM_INLINE_SCOPES=1: on): the earlier commit c25d503 made f34_null_location_access,
  r05_traces and r60_ir_inline differ from .NET (default mode, 5 failures on the homelab); without it they pass.

Still counted in foreach: `GetEnumerator`'s struct goes through rt.copy_assign_linked and release_struct because
List<Entity> is cycle-capable (the cycle stream's Entity proof removes it).

Hello world's compile time is not changed by this round (the new passes run per body, once, and only look at bodies
with array accesses or a foreach).

## Round 3 (2026-11-29): sqrt, borrowed fields of owned values, boxes

Run "r4" on the homelab (same NativeAOT-LLVM builds as the rounds above), against "fe2" of round 2.

| kernel | NativeAOT | fe2 | ratio | r4 | ratio |
|---|---|---|---|---|---|
| dictionary | 6.5 | 7.6 | 1.22x | 7.8 | 1.20x |
| word_count | 3.0 | 2.7 | 0.92x | 2.8 | 0.92x |
| strings | 2.8 | 3.8 | 1.36x | 3.7 | 1.31x |
| tree | 9.8 | 28.4 | 2.88x | 20.3 | 2.06x |
| list_sort | 46.1 | 32.6 | 0.71x | 33.0 | 0.72x |
| linq | 21.8 | 19.3 | 0.90x | 19.0 | 0.88x |
| nbody | 1.9 | 2.8 | 1.48x | 2.0 | 1.06x |
| shapes | 1.4 | 1.6 | 1.19x | 1.6 | 1.20x |
| linked_list | 3.5 | 12.0 | 3.21x | 6.3 | 1.81x |
| **geometric mean** | | | **1.36x** | | **1.18x** |

frames (median ratio, p99.9 and worst against NativeAOT's): churn 2.35x to 1.99x (0.15x, 0.15x), collections 1.29x to 1.44x
(0.17x, 0.14x), strings 1.74x to 1.36x (0.38x, 0.15x), tree 11.4x to 9.3x (2.3x, 1.9x: the groups'), bigdrop 0.97x.

- **sqrt** (IL2WASM_NO_SQRT_BREAK, f90_sqrt_values). nbody was not slow in its loads, checks or struct copies: V8's `vsqrtsd`
  merges into its destination register, and in the loop that register's last writer was the previous iteration's sqrt, so
  every iteration waited for the one before (the machine code, V8 --print-wasm-code, showed `vsqrtsd xmm8,xmm8,xmm6` with xmm8
  written by nothing else; NativeAOT's loop had a vmovq into it just before). Math.Sqrt and MathF.Sqrt are now taken of
  max(x, -inf), the same value, which gets the sqrt a register of its own: nbody 2.77 to 1.72 ms (NativeAOT 1.59) on the
  desk machine. Hoisting the repeated `bodies[j]` by hand changed nothing: V8 already merges those loads and null checks,
  so the load CSE planned for it was not built. NaN: the computed NaN's bits differ between the instruction and the plain
  one (the plain keeps the input's payload, this gives the default NaN); a stored one is .NET's NaN either way (the
  array stores in f90 canonicalise: in the plain build a stored sqrt result kept its payload, which the max closes).
- **A borrow of a field of an owned value holds** (IL2WASM_NO_ROOT_EXTEND, f91_root_extend): `p.Tag.Length` where `p`'s last use
  is the load of `Tag`. The borrow was counted ("the root dies"); the plan can keep `p` alive to the borrow's last use
  (Plan.Keep), so it is not. churn: a retain and a release a particle less (170 to 140 us a frame on the desk machine). Phis
  and anything in a try keep the old rule. linked_list's `n.Name.Length` is the same pattern.
- **Boxes** (IL2WASM_NO_BOX_CAST_FOLD, IL2WASM_NO_BOX_CALL, f92_box_cast_fold): `value is IFormattable` of a generic T that is
  a value type is answered at compile time, and `((ISpanFormattable)value).TryFormat(...)` calls T's own method on a copy
  in the frame: DefaultInterpolatedStringHandler.AppendFormatted<int> makes no box (its body 680 to 336 bytes). strings
  scene median 1.74x to 1.36x.
- **An inline-array struct's references** are all counted (IL2WASM_NO_INLINE_ARRAY_COUNTS, f74), from round 2's audit.
- Not built: the Dictionary probe loop's lazy comparer read (FindValue is cache-miss bound), a load CSE (V8 does it).

## Round 4

- Inline frames are on by default (IL2WASM_NO_INLINE_SCOPES=1 turns them off): a callee that may throw is inlined with a frame of its own, so traces keep the callee's name. A callee that cannot throw by itself gets no frame. Not inlined: callees that touch runtime raw addresses (Rt.AddressOf), and callees of Il2Wasm.Runtime.* or System.Array that may throw.
- ForeachList (Ir/ForeachList.cs, IL2WASM_NO_FOREACH_LIST=1, f93): a foreach over a List<T> whose enumerator is used only for MoveNext/Current becomes an index loop with the version check; tree frames 449 us median without it, 67 us with it.
- Root extend (IL2WASM_NO_ROOT_EXTEND=1, f91): a field read of an owned value is borrowed while the plan keeps the root alive; only for a root type on no cycle of references, one block, no phi members.
- No inlining into type initializers (IL2WASM_INLINE_CCTOR=1 restores): TimerQueue..cctor with CreateTimerQueues inlined left c127/t187's objects live; the group-runtime cause is open (cycle agent).
- Gate on 09f39d4a (merged with main 4bef5239): IL default 291/0, naive 260/0, verify 291/0, checked 290/1 (f25, as on main), cycles 32/2 (c208 only), threads 20/0.
- Open: tree frames 67 us median and 6 ms worst against NativeAOT's 29 us and 3.2 ms after the merge with main (44 us before); not caused by inline frames, root extend or ForeachList.

## Codegen rule: no returning call in a hot loop body (2026-11-30, shapes, claude/guarded-devirt)

In V8's optimizing tier a call that returns into a loop, anywhere in the loop body, even in a branch the loop never takes, makes the
loop about three times slower: the loop's values (the f64 accumulator, the index) no longer stay in registers across it. A call that
does not return (`call` then `unreachable`: a throw helper, a trap) costs nothing, as V8 treats it as a cold exit with nothing live.

Measured on the bench's shapes loop (`area += shapes[i].Area()`, 4096 objects of three sealed classes, 300 rounds):
- the dispatch stub as it is (a compare chain on the type id whose last case is `unreachable`): 0.90 ms, because V8 inlines the
  stub into the loop from its call counts (`--no-wasm-inlining`: 7.5 ms);
- the same chain written at the call site (guarded devirtualization, Ir/GuardedDevirt.cs) with the original dispatch as the last
  case, a returning call: 3.1 ms. Even one class and one test cost 1.4 ms against 0.8;
- the last case made the null check and a trap where every other constructed class is among the tested ones (known once the types are
  final, IlCompiler.GuardFallback): 0.92 ms, the stubs' speed.

The rule for the code the compiler writes: a path in a loop that must stay (the fallback for a type constructed late, a slow
path) is a call that does not return, or the call is moved out of the loop's body; a fallback that returns is for code outside
loops. The null test, the exact type test as a call and the inliner were not the cause (each was ruled out). It did not make the
guarded form faster than the stubs for two calls on one receiver (1.33 against 1.05 ms; NativeAOT 0.86): its second chain tests
the class again, where NativeAOT's loop has one chain for both calls. The pass is parked, not merged.

## Allocation in a fragmented heap (2026-11-30, claude/linkedlist-speed; scratch tests/out/ll/Fr.cs, Fr2.cs, Fr3.cs)

The same code on both sides (five classes of 24 to 136 bytes mixed), ns per operation, node/V8, il2wasm against NativeAOT-LLVM's wasm.
- Churn of a live array (replace a random slot: one allocation and the free of the old object), 60k live objects: il2wasm 16.5 to 18.7 on a fresh heap and
  18.5 to 20.7 after a fragmenting phase (400k mixed objects, 70 percent freed at random), +10 percent; NativeAOT 74 to 81 and 81 to 96 (its collections included).
  An allocation dropped at once (a temporary): il2wasm 15.8 to 19.5 and 14.6 to 15.3, no difference; NativeAOT 21.6 to 22.4 and 26 to 27.
- Steady state over 60 rounds (300k live objects, each round replaces 70 percent of them at random and makes 100k temporaries): il2wasm 47 (round 1,
  fresh), then 75, 78, 85, 85, 87, 86 (rounds 5, 10, 20, 40, 60): settled by round 10, no drift. NativeAOT 86 to 90 in the rounds without a collection and
  260 to 395 in those with one. With 20k live objects (cache resident): il2wasm 37 from round 10 on, NativeAOT 21 to 22 without a collection and 100 to 107 with.
- What the fresh-to-fragmented difference is: cache misses (the old object's count, its page header, the cold block allocated), not the allocator: the
  alloc-and-drop case does not change, and the same code with 20k live objects is 37 ns where 300k is 85. Counting memory pays them where NativeAOT's bump allocation
  pays a collection later.
- The page choice (Runtime.cs PageAlloc): a current page per size class, its freed-block list then its bump pointer; an exhausted page leaves; a block freed into a
  page that is not current links the page into the size's ring of pages with freed blocks on its first freed block, and the page is not current again at once: the next
  page is picked from the ring's back (freed last, in cache), then up to 8 from the front for one nearly empty (1/8 used) or no longer being emptied (a quarter free
  and no block lost over 4 takes), else an empty page unless memory would have to grow. The loop runs once a page (60 to 170 blocks), not once an object. No change made.
- Not measured: the page-choice loop's share in a fragmented run, worst frames after hours (tools/frames.mjs), a mix of many more size classes.

## Tree: the counts per node, the free path, the exception scaffold (2026-11-30, claude/linkedlist-speed; scratch tests/out/ll/Ll3.cs, Fp.cs)

- The final plan of the bench's tree has no count work to remove (IL2WASM_NO_INLINE_SCOPES=1): Build per node is one AllocObject, the counter, three field stores (the
  owned result of each recursive call moved into the field, `moves=2`, the fresh field's old value known null) and two calls; Walk's loads are borrowed (no retain,
  no release). The plan dumps that show `Release` after a Walk call are the first round's naive plans (the first solve has recursive readers Wild through
  ObjectMarks.OnDestroy; later rounds do not: IL2WASM_MEM_WHY shows both). The only count work is the free: rt.destroy per node.
- The free path, ns per node freed (3000-node-class scratch, 131k nodes): a right-only chain 1.6 (the sealed tail loop: SealedTail picks the last field of the own
  type, Right, and loops on it; Left is the recursion), a balanced tree 3.3, a left-only chain 4.6 (recursion past the depth counter's 48 into the deferred list). The
  loop is already the generalised list tail loop. A destroy function of its own for the node type, called straight from the Left release (no dispatch on the type id; the
  rt.destroy case a leaf-like call), and a small rt.destroy_done (the drain in a function of its own): tree 3.3 to 3.27, within the noise; not kept. The rest of the
  3.3 is the memory traffic (the child's count word, its block's link, the hot slot and the page's list), not the dispatch or the counter.
- c219_deep_tree_chains: a million-node chain growing only Left, only Right, a zigzag, a balanced tree of 2^18 and a comb of 300k, each let go in one release, normal
  and checked: no stack overflow (the depth counter and the deferred list), live 0.
- For whoever tunes V8's inlining of recursion (the speed agent): every function that holds a counted value, even only borrowed ones, gets a `try_table (catch_all_ref)`
  scaffold and an exnref local; Walk's handler is empty. Without it (FunctionLowering.Run: `hasRefs` only where a value holds a count of its own) the tree scratch's build
  went 2.8 to 2.35 ms and its walk 1.50 to 1.66, because V8 then inlines the recursive Walk differently; the bench's tree did not move (11.6 against 11.9 ms). The
  change is small (a one-line condition) and was not kept; the empty try_table is a switch on what V8 inlines, in both directions.

## Strict borrows through a struct `ref this` (dictionary enumeration)

`Dictionary<K,V>.Enumerator.MoveNext` read `this._dictionary` (a reference field of a struct reached through a `ref` argument) five to seven times per call, each a retain/release pair: the borrow rules covered struct fields of frame variables only. A reference loaded out of a field of a struct that a ref argument names is now borrowed as a "strict" group: it holds only where nothing between the load and its last use can write at all (no call, store, release, block operation), because the slot may be written through aliases the keys do not see (the whole struct assigned). Not in threaded builds. `IL2WASM_NO_STRICT_BORROWS=1` turns it off. Dn.cs: enum_kv 0.62 to 0.48 ms, enum_values 0.60 to 0.48 (NativeAOT 0.46, 0.35); lookup unchanged.
## Round 5

- **V8's wasm inlining budget** (found by the bench `tree` cost of inline frames, 17.1 ms against 14.0 with them off): V8 gives each function an inlining budget of about three times its own size (`--wasm-inlining-factor`, trace it with `node --trace-wasm-inlining`) and spends it in score order. In `Build` (recursive) with frames on, the budget was min(338, 2527): V8 first inlined `Build` into itself (118 to 236 nodes) and then refused `Rt.AllocObject` (229 nodes: "not enough inlining budget"), so every allocation stayed a call. With frames off the budget was 406 and the allocation went in first. `--wasm-inlining-factor=10` made both 12.7 ms; padding the module, the tier-up flags and the module size changed nothing, and no single inline site of ours was the cause (bisected with IL2WASM_INLINE_SKIP). Like the loop-call rule, it is an engine heuristic we cannot set (a browser gives no flags), so the output has to be small where the engine's budget is short.
- **Allocation by size class** (Lower/AllocClasses.cs, IL2WASM_NO_ALLOC_CLASSES=1, r54_alloc_classes): a call of Rt.AllocObject with a constant size up to 128 bytes goes to `rt.alloc<size>`, the single-threaded usual case (the freed block of the size, or the next block of its run) with the size's arithmetic and the clearing unrolled, and Rt.AllocObject for the rest. About a third of AllocObject's graph, so it fits the budget. Behaviour as before (s_allocated added once on each path, the block cleared, the header). Not in threaded, generation-tracking, GC-stress, counted or checked builds, which keep the call (the unit tests count objects, so r54 runs in the shipped build). bench tree with frames on 17.1 to 13.7 ms (frames off 14.0 without the classes, 15.3 with them: V8's choice flips the other way there, so the frames-on default, which ships, is the one that gains); churn and tree frames unchanged (churn 0.092 ms median both, tree 0.041 and 0.040); 17 class functions on the bench, code +3.3 KB (0.7%). Moving the run path from AllocObject to AllocObjectSlow alone was tried and dropped: frames on 17.1 to 15.8, frames off 13.8 to 15.5.

## Round 5, churn and the bench's tree in context (2026-12-01, claude/churn-phases; parked: the owner accepts about 5% slower on average with no spikes)

- **Churn** (frames scene, il2wasm 1.4x NativeAOT's median on the homelab, 0.088 against 0.060 ms; its p99.9 is 0.14 ms against 1.2). Taken apart by scenes of its own (tools/frames/Frames.cs: churn-gen, churn-new, churn-add, churn-upd, churn-ro, churn-nostore, churn-tag): the generator, and the allocation, initialisation and free of 400 particles, are at parity (1.03-1.04x); all of the gap is the update loop over 20,000 live particles, about 1.3 ns a particle (4 cycles). Reads and field writes 0.005 ms behind; the rest is the store back into the list (the retain and release of the moved particle, two bounds checks, the version bump). V8's profile: 93% in Frames.Churn itself, rt.destroy 1.3%.
- Tried and not kept: skipping the retain and release when the element stored is the one already there (a compare and branch: -11% on a filter loop where most elements live, -25% on a store into its own slot, +3% on churn itself, where deaths put the write index below the read index for nearly the whole pass); inlining rt.elem_addr in loops (IL2WASM_INLINE_THROWING, _LOOP: no change, the engine already inlines it). A move that clears the source slot is out: the slot is observable until RemoveRange.
- **The bench's tree** is 9.0 ms alone, NativeAOT's 9.6; it is 13.8 in the bench's order. Run after other kernels (best of five, node): after dictionary 10.4, after word_count 10.4, after strings 13.9, tree first 9.3; linked_list 3.8 alone, 4.5 in the order (NativeAOT 3.3). Strings run in an instance of its own, then tree in another in the same process: tree 8.8-9.3. So it is not V8's compiled code or inlining (the CPU profile that showed FreeObject and MapGet out of line was a side effect), it is the heap that strings leaves in the same instance: at the end of strings-then-tree the heap top is 5.2 MB against 3.2, with five free runs (largest 960 KB) and 688 KB of freed blocks held in small pages against 254 KB. Not yet shown which of that costs tree its 4 ms: IL2WASM_FRESH_PAGES=1 (GC.Collect lets every size's current page, ring and kept-aside block go) and the log of tree's first 10,000 node addresses (tools: bv/v_ph_*.cs on the homelab, scratch) were built and not run.
- Free by size class (Lower/AllocClasses.cs, IL2WASM_NO_FREE_CLASSES=1): a destroy function's call of Rt.FreeObject with a constant size goes to rt.free<size> (the kept-aside swap and the page push written out). linked_list 4.6 to 4.3 ms; tree no clear change. Only one class was made on the bench (the tree node's); the other frees are not of that shape.
