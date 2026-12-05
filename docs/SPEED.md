# Speed against NativeAOT-LLVM's WebAssembly build

SPEC 1: anything il2wasm compiles is faster than the same program under NativeAOT, measured against NativeAOT-LLVM's
WebAssembly build in the same engine, with no frame spikes. The owner's current bar (2026-11-30): about 5% slower
than NativeAOT on average is acceptable; frame spikes are not. The current figures are in docs/STATUS.md (bench time
geometric mean 1.01x, peak memory 16.0 MB against 71.3 MB, size 500.8 KB against 1328.4 KB; worst frames 5 to 10
times better than NativeAOT's). This file keeps how speed is measured and the findings that explain the design.

## How it is measured

Always against NativeAOT-LLVM's WebAssembly build, in the same engine (Node, V8), never against the native exe.

- `tools/bench.mjs`: kernels in `tools/bench` (dictionary, word_count, strings, tree, list_sort, linq, nbody, shapes,
  linked_list). Builds both sides, runs both, prints time, peak memory and size. Time is the best of five repetitions
  in a process, taken as the best over the runs (default 3).
- `tools/frames.mjs`: game-like frame loops in `tools/frames` (churn, collections, strings, tree, bigdrop). 1,000
  warm-up frames, 6,000 timed, the lowest of 3 runs per statistic (median, p99, p99.9, worst, mean, peak memory),
  `--js-young 32` so the harness's own scavenge is out of the timed part. It exits 1 when a scene's worst frame or
  p99.9 is above NativeAOT's. `tools/frames-threads.mjs` does the same for threads.
- il2wasm's side is built by the IL front end (`tools/il-build.mjs`, against a framework from
  `tools/build-corelib.mjs`). NativeAOT's side needs the Emscripten SDK (`EMSDK`); `--aot-dir` reuses a build made
  elsewhere.
- Cap the heap (`DOTNET_GCHeapHardLimit=0x200000000`) and run one heavy job at a time. A shared machine moves absolute
  times between runs, so compare ratios from one run.
- Time each phase of a benchmark on both sides before changing code: guesses from reading the IR were mostly wrong.
- `tools/bench-ab.mjs` and `tools/frames-ab.mjs` compare two builds of il2wasm against each other.

## The cycle groups' run-time fallback is the biggest cost on cycle-capable types

With `IL2WASM_NO_GROUPS=1` (cycles leak: a measurement switch only), on the build of 2026-11-28, the bench geometric
mean fell from 1.46x to 1.21x, tree from 2.95x to 1.35x, linked_list from 3.62x to 1.60x, and the frames churn worst
frame from 3.9 ms to 0.47 ms. TreeNode (Left, Right), ListNode (Next) and Entity (Parent and a list of children) are
cycle-capable, so they are made with the arena prefix and their stores go through Rt.ArenaLink/ArenaUnlink. The
profiles (V8 --cpu-prof) put the time in JoinOwned, AllocObjectArena, ArenaVisit, ArenaLinkJoined and ArenaFree
(tree), ArenaDestroyPlain, LinkMembers and ArenaLink (linked_list). The lasting point: the cost of cycle-capable
types is in the fallback's links, so the lever is proving types acyclic (Memory/Groups.cs), not tuning the arena.

## Codegen rules the engine imposes

These are properties of V8's optimizing tier that the code the compiler writes has to respect. We cannot set the
engine's flags (a browser gives none), so the output has to fit them.

- **No returning call in a hot loop body.** A call that returns into a loop, anywhere in the body, even in a branch
  the loop never takes, makes the loop about three times slower: the loop's values (the f64 accumulator, the index)
  no longer stay in registers across it. A call that does not return (`call` then `unreachable`: a throw helper, a
  trap) costs nothing, as V8 treats it as a cold exit. Measured on the shapes loop (`area += shapes[i].Area()`): the
  dispatch stub (a compare chain whose last case is `unreachable`) 0.90 ms; the same chain at the call site with the
  original dispatch as a returning last case 3.1 ms; with the last case a null check and a trap, where every
  constructed class is among the tested ones (IlCompiler.GuardFallback), 0.92 ms. A path that must stay in a loop is
  therefore a call that does not return, or is moved out of the loop. Guarded devirtualization (Ir/GuardedDevirt.cs,
  `IL2WASM_NO_GUARDED_DEVIRT`) follows this rule: its last case is the dispatch only where a late class can reach it.
- **V8's inlining budget.** V8 gives each function an inlining budget of about three times its own size
  (`--wasm-inlining-factor`, traced with `node --trace-wasm-inlining`) and spends it in score order. In a recursive
  `Build` with inline frames on, V8 inlined `Build` into itself and then refused `Rt.AllocObject` (229 nodes), so every
  allocation stayed a call. Hence allocation by size class (Lower/AllocClasses.cs, `IL2WASM_NO_ALLOC_CLASSES=1`,
  r54_alloc_classes): a call of Rt.AllocObject with a constant size up to 128 bytes goes to `rt.alloc<size>`, about a
  third of AllocObject's graph, so it fits the budget. Single-threaded builds only; threaded, generation-tracking,
  GC-stress, counted and checked builds keep the call. Bench tree 17.1 to 13.7 ms.
- **An empty `try_table` scaffold changes what V8 inlines**, in both directions. Every function that holds a counted
  value gets a `try_table (catch_all_ref)` and an exnref local; removing it for functions that only borrow moved the
  tree scratch's build and walk in opposite directions and the bench's tree not at all, so it stays.
- **`vsqrtsd` merges into its destination register**, so a loop whose sqrt result register was last written by the
  previous iteration's sqrt waits for it. Math.Sqrt and MathF.Sqrt are taken of max(x, -inf), the same value, which
  gives the sqrt a register of its own (`IL2WASM_NO_SQRT_BREAK`, f90_sqrt_values): nbody 2.77 to 1.72 ms (NativeAOT
  1.59). A stored NaN is .NET's NaN either way.
- V8 already merges repeated loads and null checks (`bodies[j]` hoisted by hand changed nothing), so no load CSE is
  built.

## Optimizations that landed, each with a switch and a test

- **Bounds facts** (Ir/BoundsFacts.cs, `IL2WASM_NO_BOUNDS_FACTS`, f71_bounds_facts). An array access whose index a
  dominating branch proves below the array's own length (`for (i < a.Length)`, `(uint)i < (uint)a.Length`,
  `i >= 0 && i < a.Length`), with the index not negative, loses its null and bounds checks; so does an access into a
  `newarr` of constant length by a constant. The machine code (V8 --print-wasm-code) showed the checks and a second
  length load per element before; nbody's loops have no `rt.elem_addr` call now.
- **foreach over a List** (Ir/ForeachList.cs, `IL2WASM_NO_FOREACH_LIST`, f93): a foreach whose enumerator is used
  only for MoveNext/Current becomes an index loop with the version check. The empty `finally { Dispose(); }` of a
  struct enumerator is not imported as a region (`IL2WASM_NO_EMPTY_FINALLY`, f72_foreach_borrow), and a reference
  read from a field of a struct that a `ref` argument names is a strict borrow, held only where nothing between the
  load and its last use can write (`IL2WASM_NO_STRICT_BORROWS`; not in threaded builds): Dictionary enumeration 0.62
  to 0.48 ms.
- **Division by a constant** (`IL2WASM_NO_CONST_DIV`, f73_const_div): one instruction for a divisor that is neither
  0 nor -1.
- **A borrow of a field of an owned value holds** (`IL2WASM_NO_ROOT_EXTEND`, f91_root_extend): `p.Tag.Length` where
  `p`'s last use is the load of `Tag`. The plan keeps `p` alive to the borrow's last use (Plan.Keep), so no retain and
  release pair. Only for a root type on no cycle of references, one block, no phi members.
- **Boxes** (`IL2WASM_NO_BOX_CAST_FOLD`, `IL2WASM_NO_BOX_CALL`, f92_box_cast_fold): `value is IFormattable` of a
  generic T that is a value type is answered at compile time, and `((ISpanFormattable)value).TryFormat(...)` calls T's
  own method on a copy in the frame, so DefaultInterpolatedStringHandler.AppendFormatted<int> makes no box.
- **An inline-array struct's references** are all counted (`IL2WASM_NO_INLINE_ARRAY_COUNTS`, f74).
- **Inline frames** are on by default (`IL2WASM_NO_INLINE_SCOPES=1` turns them off): a callee that may throw is
  inlined with a frame of its own, so traces keep the callee's name. Not inlined: callees that touch runtime raw
  addresses (Rt.AddressOf), callees of Il2Wasm.Runtime.* or System.Array that may throw, and, by default, anything into
  a type initializer (`IL2WASM_INLINE_CCTOR=1` restores).

## Tree and allocation, measured and left alone

- The final plan of the bench's tree has no count work to remove: Build per node is one allocation, the counter, three
  field stores and two calls; Walk's loads are borrowed. The only count work is the free, `rt.destroy` per node. Plan
  dumps that show a `Release` after a Walk call are the first round's naive plans (`IL2WASM_MEM_WHY` shows both).
- The free path, ns per node: a right-only chain 1.6 (the sealed tail loop on the last field of the own type), a
  balanced tree 3.3, a left-only chain 4.6 (recursion past the depth counter of 48 into the deferred list). A destroy
  function of its own for the node type gained nothing; the rest is memory traffic (the child's count word, its
  block's link, the hot slot, the page's list). c219_deep_tree_chains covers a million-node chain in each shape: no
  stack overflow, live 0.
- Allocation in a fragmented heap (five classes of 24 to 136 bytes mixed, same code on both sides): churn of a live
  array costs il2wasm 16 to 21 ns per operation fresh or fragmented (+10%), NativeAOT 74 to 96 with its collections;
  the steady state settles by round 10 with no drift. The fresh-to-fragmented difference is cache misses (the old
  object's count, its page header), not the allocator. The page choice (Runtime.cs PageAlloc: a current page per size
  class, its freed-block list then its bump pointer, a ring of pages with freed blocks) was left as it is.
- Not built: the Dictionary probe loop's lazy comparer read (FindValue is cache-miss bound).

## The boundary: calls between the module and its JavaScript host

SPEC 8: a boundary call should cost a few nanoseconds. A web framework's Web API is `[WasmImportLinkage]` P/Invokes
(docs/PACKAGES.md, "Host imports from a package"), so this cost is its speed. `node tools/boundary.mjs [--runs N]
[--no-aot]` measures it: tools/boundary is one program (Bench.cs) on a package of host imports (BoundaryLib, with
its JavaScript, boundary.imports.mjs), built by il2wasm and by NativeAOT-LLVM (browser-wasm, Emscripten 3.1.56), both
run in Node 24 with the same JavaScript (naot/run.cjs gives it to the Emscripten instance). ns per operation, best of
five repetitions of 2 million calls (500,000 for the handles), best of 3 runs, one 4-core Linux container,
2026-12-05. "Before" is the compiler at 912b329, before the changes below.

| Case | NativeAOT | il2wasm before | il2wasm now |
|---|---|---|---|
| empty loop, per iteration | 0.30 | 0.46 | 0.45 |
| import `void()` | 4.2 | 3.5 | 3.5 |
| import `int(int, int)` | 4.7 | 4.2 | 4.1 |
| import `double(double, double)` | 12.4 | 10.6 | 10.8 |
| import `int(int, double, int, double)` | 12.6 | 10.7 | 11.0 |
| string, `LPUTF8Str`, 8 chars (host takes the pointer) | 20.2 | 33.0 | 9.2 |
| string, `LPUTF8Str`, 100 chars | 58.7 | 56.8 | 35.0 |
| string, `LPWStr`, 8 chars | 5.0 | 18.4 | 4.3 |
| string, `LPWStr`, 100 chars | 5.0 | 26.7 | 4.2 |
| `char*` and length from `fixed`, decoded by the host, 8 / 100 chars (fast glue) | 52 / 222 | 36 / 203 | 37 / 206 |
| `LPUTF8Str` decoded by the host, 8 / 100 chars (fast glue) | 67 / 292 | 70 / 294 | 46 / 253 |
| span (`fixed` byte*) and length, 64 bytes | 5.0 | 4.5 | 4.5 |
| `byte[]` and length | 5.1 | 4.4 | 4.4 |
| export `int(int, double)` called by the host | 4.9 | 2.6 | 2.6 |
| handle wrapper: new, `Dispose` (frees the host handle, `GC.SuppressFinalize`) | 33.6 | 33.8 | 17.3 |
| handle wrapper: new, dropped, finalizer frees the host handle | 58.4 (collection included) | 39.8 | 22.0 |

What each crossing is:

- **Numbers.** The stub of a blittable P/Invoke is the import call alone, and V8's wasm-to-JS wrapper is the cost
  (about 3.5 ns). A double costs 6 to 7 ns more than an int on both sides: V8 boxes an f64 argument as a heap number
  for JavaScript. A Web API binding that can take an int should.
- **Exports.** An `[UnmanagedCallersOnly]` export is the method in a `try_table` (an escaping exception is reported,
  Exports.cs), no frame to enter or leave: 2.6 ns from JavaScript, against NativeAOT's 4.9 (its reverse P/Invoke
  transition).
- **Strings.** `LPWStr` (and `CharSet.Unicode`) is passed pinned: the string's own chars, which end in a 0 char, as
  the CLR passes an `[In]` LPWStr. Before, it was copied by Marshal.StringToCoTaskMemUni and freed after the call.
  `LPUTF8Str` (and `LPStr`) of up to 256 chars is converted into a buffer on the module's stack
  (Boundary/PInvokeStrings.cs: ASCII four chars at a time, the rest by Encoding.UTF8, the bytes
  StringToCoTaskMemUTF8 writes), as the CLR's stubs use a stack buffer; a longer string still goes through a
  CoTaskMem block. PInvokeProbe checks the bytes against .NET (null, empty, surrogates, lone surrogates, 255 to 300
  chars).
- **Decoding on the host side is the real cost of a string**, not the crossing: a TextDecoder call costs about
  100 ns in Node whatever the length, `String.fromCharCode.apply` over a fresh view 90 ns, a typed array's `slice` of
  the module's SharedArrayBuffer makes a new SharedArrayBuffer (microseconds). The "fast glue" cases are what a
  framework's glue should do: views made again only when the memory grows, a short string (64 chars or fewer) decoded
  eight chars to a `String.fromCharCode` call (8 chars: 15 ns), a long one by a TextDecoder over a view. In a browser
  a TextDecoder refuses a view of a SharedArrayBuffer, so a long string there needs a copy into a reused
  non-shared buffer. The best a framework can do is pass `char*` and length (no conversion at all, no scan for the
  end) and decode UTF-16 in the glue.
- **Spans and arrays** are their address (`fixed`, or the array's data) and cost what an int does.
- **Finalizers and Dispose.** `GC.SuppressFinalize` was a mark in ObjectMarks' hash table (by address, under the
  runtime lock), looked up again at the object's destruction; it is now the finalized bit of the object's header
  (Rt.SetFinalized), as CoreCLR's SuppressFinalize sets BIT_SBLK_FINALIZER_RUN, and ReRegisterForFinalize clears it
  (r61_suppress_finalize). A program that uses no weak handle now has no marks at all, so its destroy path does not
  call ObjectMarks. An inline finalizer runs as the finalizer thread (FinalizerThread.Enter/Leave, rt.fin_swap
  exchanging the thread statics of the program and the libraries); the exchange is written out as loads and stores
  for a block of up to 128 bytes (Finalizers.cs, SwapUnroll) instead of a call of the rt.swap_bytes loop per block.
  In the benchmark the program's thread statics are 5 blocks of 4 to 8 bytes; the finalizer's whole cost with the
  thread switch is now about 5 ns over Dispose's.

Not done, and worth doing next: skipping the thread-statics exchange for a finalizer that provably touches none
(it needs a call graph over the finalizer's callees that also accounts for imports that can call back into
exports); a string result (`PtrToStringUTF8`) still copies, as .NET does; `[In]` UTF-8 strings over 256 chars still
use the heap; and the framework's own bindings should prefer ints, `char*` with a length, and handles that are
disposed rather than finalized.

## Compile speed: the monotone worklist (shelved behind `IL2WASM_IL_WORKLIST=1`)

The idea, from NativeAOT's dependency graph: reach the program once to a fixed point of facts that only descend from
an optimistic Top, then lower once, instead of 8 rounds that each lower everything (Lower/Worklist.cs, Lower/Need.cs;
`IL2WASM_VERIFY_WORKLIST=1|log` checks that every fact is monotone). It is not the default: the speed gain on a large
library program was small (about 6 to 20 s of 142 s), the peak memory was 30 to 50% above the rounds', and Roslyn did
not fit in 14 GB, because the worklist keeps a summary for every reached method alive while each whole round runs and a
whole round still finds new seeds (lowering imports runtime helpers the summaries do not show). It would be worth
finishing with known seeds before lowering (each method's lowering requests recorded at import) and without keeping the
summaries next to a whole round.
