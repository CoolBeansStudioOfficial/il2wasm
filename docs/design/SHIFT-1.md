# Shift 1: compile time — memoized per-method work, cached across builds, lowered in parallel

Design lead: `design-lead-1`. Branch: `work/shift-1`. Thread: `shift-1`. Test range: 500–549 (all prefixes).
This file is the single source of truth for the shift; implementers ask in `shift-1-<piece>` and the answers land here.

## 1. The problem, measured

### 1.1 How it was measured

Container: 4 cores, 15 GB, Linux, .NET SDK 11.0.100, Node 24, main at defd846, framework from
`node tools/build-corelib.mjs`. Every compile ran alone, with `IL2WASM_IL_PHASES=1 IL2WASM_IL_ROUNDS_TRACE=1` and a
heap cap of `DOTNET_GCHeapHardLimit=0x300000000`; wall, CPU and peak RSS come from `getrusage` of the child
(`/usr/bin/time` is not in the image; the wrapper is in §9).

- hello: `Console.WriteLine("Hello, World!")`, through `Il2Wasm.IL.Tests framework <fw> hello.cs hello.wasm`.
- bench: `tools/bench/Programs.cs` plus `Bench.RunAll()` as Main, the same way (what `tools/bench.mjs` builds).
- self: `il2wasm src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll -o self.wasm --max-pages 65536` (SELFHOST-IL.md).

### 1.2 Numbers

| | hello | bench | self |
|---|---|---|---|
| wall | 13.5 s | 22.9 s | see §1.4 |
| CPU (user) | 15.6 s | 29.4 s | |
| peak RSS | 328 MB | 428 MB | |
| rounds | 8 (cap hit; never stable) | 8 (cap hit) | |
| methods reached, round 1 → encoded round | 1409 → 732 | 2970 → 2064 | |
| module | 216,645 B | 556,130 B | |

Per phase, summed over the rounds (ms):

| phase | hello | bench |
|---|---|---|
| reach (import + SCCP + summaries, all rounds) | 2,259 | 4,515 |
| solve (summaries, type sets, groups, released, signatures) | ~2,300 | ~2,600 |
| lower, rounds 0..6 (output **thrown away**) | 5,369 | 8,704 |
| lower, encoded round 7 (planner + IR inliner) | 822 | 1,252 |
| generate late + layout | 140 | ~200 |
| encode (back end) | 1,452 | 2,464 |

### 1.3 What the numbers say (the structural causes)

1. **Rounds multiply everything, and most of each round is discarded.** `IlCompiler.CompileOnce` runs up to
   `RoundFacts.Rounds` = 8 whole rounds. Every round reaches, imports, solves *and lowers* every reached method, but
   only the last round's module is encoded. Rounds 0..6 are lowered only to learn the three things lowering knows and
   the IR does not: the methods it imports late, the types it constructs, and the methods it marks indirect (`NeedLog`,
   `SeedNext`, `Facts.MarkIndirect`). That is **40% of hello's wall time and 38% of bench's** spent producing code
   that is dropped. Non-final rounds lower the *naive* plan (`PlanMethod`: `Pipeline.Planned` gates the planner and
   the inliner to `FinalRound`), so their lowering is a function of the imported body and of compiler state, not of the
   solve.
2. **Nothing is reused across builds.** CoreLib and the stock libraries are imported, summarized and lowered from IL on
   every build, although their IL changes only when the framework does. In hello essentially every reached method is a
   framework method.
3. **Within a build, reuse already works — for imports only.** `Reach/ImportCache.cs` keeps each method's import with
   the list of round facts it read and their answers; a later round reuses it when every read answers the same
   (round 2 of hello: 1393 kept, 165 made). This is the right mechanism; it is limited to one compile and to imports.
4. **Only the back end is parallel.** CPU/wall is 1.15 (hello) and 1.28 (bench) on 4 cores: import, solve and lowering
   are serial; only `WasmModule.EachFunction` passes run on several threads.
5. **Restart on a late discovery.** A program whose reach finds `Threads.SpawnCore` (or `GC.GetGeneration`) is
   compiled again from scratch with the switch on (`Lower/Threads.cs`). The self-build is one: its first 24.5 s of
   reach are thrown away (§1.4).

### 1.4 The self-build

`il2wasm il2wasm.dll -o self.wasm --max-pages 65536`, heap cap 12 GB, alone in the 4-core, 15 GB container.

**On main (defd846) it does not finish**: stopped after 75.8 min (round 0's lowering took 45.6 min and grew the heap
to 11 GB; round 1's reach then ran 17× slower against the cap). impl-1-measure's run was killed by the kernel at 13.6
GB after 34 min. The cause (design-lead-5, SHIFT-5.md 8): `DebugInfo.cs`'s reflection-based `JsonSerializer` (577868d,
Dec 3) reaches `FieldInfo.SetValue`, which makes every field a closing hub, so all types fall into one cycle-group
component and the rounds' memory is never freed. `baba772` (byte-identical output) fixes it and goes to main ahead of
shift 5 (lead DECISION 20261205-223148).

**On main + baba772: 1,057 s wall, 1,219 s CPU, 8.28 GB peak RSS, 20,945,330 B module, exit 0**, 8 rounds (98,210
methods in round 1 → 82,770 by round 5). Time by phase, summed over the rounds:

| phase | time | share | owner of the cause |
|---|---|---|---|
| cycle groups (`groups`) | 354 s | 33.5% | shift 2 / shift 5 (Memory/Groups.cs) |
| lowering in rounds 0..6 (discarded) | 259 s | 24.6% | shift 6 (one lowering) |
| reach (import + SCCP + summaries) | 156 s | 14.8% | shift 6 (one fixed point); shift 1 (cache, parallel imports) |
| type sets | 90 s | 8.5% | shift 5 (Memory/TypeSets.cs) |
| lowering, encoded round | 84 s | 7.9% | shift 1 (lowering cache, parallel lowering) |
| encode (back end) | 58 s | 5.5% | — (back end; parallel already in part) |
| signatures, released, generate late, rest | 55 s | 5.2% | |

Against NativeAOT-LLVM's 80 s / 8.7 GB: memory is already below it (8.28 GB); time is 13×. Shift 1's own share is
the reach (with shift 6) and the encoded round's lowering, about 23% today; the cycle-group solve alone is a third,
and it runs once per round, so shift 6's single fixed point divides it by the rounds before any solver work.

## 2. Why not "compile CoreLib to an object file once"

Separate compilation of the framework (a per-assembly object, linked per program) cannot keep the output
byte-identical, and the owner's rules make byte-identity non-negotiable. Every lowered framework body depends on
facts of the whole program:

- unwritten statics, constant arguments, return values, field value sets and slot implementations (`RoundFacts`):
  they delete branches and calls inside CoreLib methods;
- the ownership solution (`ProgramSolution`: summaries of callees, type sets, cycle groups, released types,
  signatures): it decides every retain and release the plan places;
- devirtualization over the constructed types; the IR inliner's choices; type ids and the dispatch layout.

So the unit of reuse is not an assembly but **one per-method computation, reused whenever every whole-program fact
it read has the same answer**. For framework methods most answers are the same from one program to the next (a
CoreLib method rarely reads a fact the program changes), so in practice each is computed once and reused across
programs; when a fact does change, only the methods that read it are recomputed, and the output is exactly what a
from-scratch compile makes. The *per-assembly* part of the plan survives as the cache's **invalidation tier**: a
framework method's entries are keyed by the framework's content hash; a program method's by the program's.

## 3. The design

**Revision 2 (after the lead's CHANGES and the lead-thread DECISIONs of 2026-12-05 21:20–21:22).** Shift 6 replaces
the rounds with one optimistic fixed point (`Reach/Dataflow/`, SHIFT-6.md); lowering then runs once. Shift 1 is
caching and parallelism *on top of that engine*. What changed from revision 1: no replay of non-final rounds (Q2 is
gone as an end state; its measurement stays in §3.5 as the evidence for per-method reuse); piece 2 keys imports on
shift 6's `IFactView` reads; piece 3 becomes the final-lowering cache; piece 5 parallelizes the engine's import
batches and lowering; file ownership follows the DECISIONs (§6).

One mechanism, used at two places, plus parallelism.

### 3.1 Memoized per-method computations with recorded reads

A cached computation must be a pure function of:

- its **content key**: the method's stable identity (§4.1), the content hash of the tier it belongs to (framework
  tier: `framework.txt`'s hash; program tier: the program's assemblies' hashes, in order) and the **configuration
  fingerprint** (compiler assembly MVID, shift 6's `ImportConfig` — feature switches, substitutions,
  `Constants.Threads`, `Checked` —, `CountObjects`, `MaxPages`, every `IL2WASM_*` switch read);
- the **facts it reads**, every one through a recorded accessor that appends `FactRead(Cell, Answer)`.

A cached result is reused when re-asking each recorded read gives the recorded answer — ImportCache's rule, in
production across all suites today, made persistent.

**Byte-identity by construction, checked by verify mode.** `IL2WASM_CACHE=verify` recomputes every hit and compares
the serialized forms; a mismatch fails the compile naming the method and the first differing field. Piece 4's runner
mode compiles every IL test program cold, warm and verify and requires identical module bytes.

### 3.2 Where it is used

| | Inputs beyond the content key | Result | Saves |
|---|---|---|---|
| **Q1 import** (piece 2) | the import's `IFactView` reads, recorded by shift 6's engine (including `PreinitValue` and what `PureCalls` reads) | `ImportFacts`, `MethodSummary`, the reads | import + SCCP of every framework method, every build; each re-import the engine does when a fact changes and changes back |
| **Q3 lowering** (piece 3) | Q1's result; lowering's reads of `Result.Facts`; the ownership solution's reads through shift 2's interface; compiler-state reads | the lowered `WasmFunction` (symbolic, §4.2) and its symbol requests (§4.3) | the one lowering of every framework method, every build |

The back end's per-function passes are not cached in this shift (they alternate with whole-module steps); revisited
once the self-build's encode share is known (§1.4).

### 3.3 Persistence

`CacheStore` (§4.5) keeps entries in `$IL2WASM_CACHE_DIR` (default: `il2wasm-cache` beside the framework directory,
else `$XDG_CACHE_HOME/il2wasm`): one directory per configuration fingerprint, one append-only segment per tier per
compile, an index loaded lazily per tier. Writes go to a temp file and are renamed; concurrent compiles (test shards)
write separate segments; a size cap (default 2 GB) drops whole old segments; the compiler MVID is in the key, so a
rebuilt compiler starts cold. `node tools/build-corelib.mjs --warm` fills the store from hello and the bench after
the framework is laid out.

### 3.4 Parallelism

- **Imports.** Shift 6's engine imports in batches and merges in node-id order (SHIFT-6.md 2.6). Shift 1 supplies
  the parallel `IImportExecutor` (§4.6) and makes import thread-safe: the type system (NativeAOT's hashtables are
  lock-free readers; `IlContext`'s additions audited), `Ir/Importer.cs`, `Ir/Inline.cs`'s import-time helpers. Changes
  needed inside shift 6's files (the `PureCalls` memo, `Sccp`, `ImportFacts`) are asked for in `shift-6` and written by
  shift 6.
- **Lowering.** Lowering a method writes a body with symbolic references and makes its symbol requests through
  `ISymbols` (§4.3). A wave is the lowering queue's current content; its methods are lowered on all cores with a
  buffering `ISymbols`, then the buffers are applied serially in queue order. That makes exactly the function, type
  and literal orders the serial loop makes: the module is byte-identical to the serial build.
- **Shared reads during lowering (shift 4's canon sets; shift-4-dict 20261205-235349).** A buffered add is invisible to the
  other methods of its wave, so any read during lowering of a set that lowering adds to could see a different answer than
  it does serially. Each such read is one of three kinds:
  (a) read only after lowering: nothing to do;
  (b) fixed before lowering: freeze it before the waves (CanonActive / Known);
  (c) a genuine read of earlier methods' adds (FatSigs at calli; RdOwners/StaticOwners in RequestDynTypes).
  The rule for (c): snapshot the state (`CanonState.Copy()`) before the lowering, lower in waves, apply the buffers,
  then compare the set counts.
  - If nothing grew, every (c) read saw a complete set, so the bytes equal the serial bytes.
  - If a set grew, restore the snapshot and lower that pass serially. With rounds, this applies to a round that ships
    anyway. With shift 6's single lowering, the engine settles these sets before lowering: they are declared as nodes,
    per SHIFT-6.md 2.4. Growth is then a counted bug: the driver lowers again, and IL2WASM_DATAFLOW_CHECK fails the
    compile (design-lead-6, shift-1-parallel 20261206-013550). So in dataflow mode the fallback should never fire, and
    5b reports its count next to needs' miss counts.
  This costs one serial pass in the rare growing case. Piece 5b checks for it in a test, and every new shared set must be
  classified the same way before 5b turns waves on.

`IL2WASM_PARALLEL=0|1|n` (default 1 once piece 4 shows the suites byte-identical); `tools/determinism.sh` runs both.

### 3.5 Evidence: per-method reuse holds (prototype, f8848b0)

`IL2WASM_Q2=check` logged, in today's non-final rounds, each method's lowering requests (FunctionFor, DispatchFor,
GuardFallback, TypeId, Constructed, StringLiteral, diagnostics) and compared them across rounds where the import was
reused (the same `MethodSummary`, ImportCache's hit):

| | lowerings | import reused | same requests | differ |
|---|---|---|---|---|
| hello | 8,564 (4,465 ms) | 5,320 (2,338 ms) | 5,311 | 9 |
| bench | 19,887 (7,110 ms) | 13,225 (3,206 ms) | 13,223 | 2 |

The differences all came from compiler state lowering reads besides the import (a cctor check once preinit decided a
static, the arena link of a cycle-group member, an overflow/bounds fact): exactly the reads Q3 must record. Module
bytes were unchanged (cmp). The prototype's hooks sat in `Lower/IlCompiler.cs`, now shift 6's file, and were removed
again (next commit); the numbers are the deliverable.

**Across programs (the persisted cache's premise).** `IL2WASM_IMPORT_DUMP=file` (Reach/ImportCache.cs, shift 1's file)
writes each kept import's reads and answers as stable text at exit. hello and bench compared:

| | hello | bench | in both | same reads and answers |
|---|---|---|---|---|
| imports kept | 1,573 | 3,190 | 1,555 | **1,461 (94% of the shared; 46% of bench's)** |

So a cache persisted by hello serves 94% of the imports bench shares with it. The 94 misses differ in argument
values (`a`, 146 reads: a constant or exact type only one program passes), slot implementations (`i`, 61), returns
(`r`, 57). The `i` misses are avoidable: a read records the *whole* implementation set (`object.ToString()`'s 12
vs 16 implementations) when the import only used a coarser fact (one implementation or several; whether a given
one is in). **Piece 2 records the coarsest answer the import used** (an early cutoff, as Salsa and Roslyn's
incremental generators do): `Implementations` read for devirtualization records "exactly one: X" or "more than one";
read to test membership, "contains X: yes/no". The same applies to `Constructed`. This needs the reading call site to
say what it asks, so it is one of the asks to shift 6 (an `IFactView` overload per question, recorded as asked).

## 4. Interfaces

### 4.1 Stable references (`src/Il2Wasm/IL/Cache/SymbolCodec.cs`, piece 1)

```csharp
namespace Il2Wasm.IL.Cache;

/// A type-system entity as bytes that mean the same in another compile of the same inputs: module MVID + metadata
/// token for definitions; the definition plus encoded instantiation for instances; a tag plus stable parts for
/// compiler-made methods (ArrayMethod, ILStubMethod, unsafe accessors, variants).
public sealed class SymbolCodec
{
    public SymbolCodec(Il2Wasm.IL.Types.IlContext ctx);
    public void Write(ref CacheWriter w, TypeDesc t);
    public void Write(ref CacheWriter w, MethodDesc m);
    public void Write(ref CacheWriter w, FieldDesc f);
    public TypeDesc ReadType(ref CacheReader r);
    public MethodDesc ReadMethod(ref CacheReader r);
    public FieldDesc ReadField(ref CacheReader r);
    public Tier TierOf(MethodDesc m);   // Framework when its module and every instantiation argument are the framework's
}
public enum Tier : byte { Framework, Program }
public ref struct CacheWriter { /* LEB128, strings, spans */ }
public ref struct CacheReader { /* inverse; CacheFormatException on a malformed entry */ }
```

### 4.2 Symbolic lowered bodies (`src/Il2Wasm/IL/Cache/LoweredCodec.cs`, piece 1)

Bodies already refer to `WasmFunction`, `WasmGlobal` and `IAddress` objects; the raw numbers left are type ids and
literal indices, which lowering obtains through `ISymbols`. The codec writes every reference by its symbol key and
reads it back through an `ISymbols`:

What a lowered function holds that is not self-contained (Wasm/Ir.cs `Instr`, `WasmFunction`), and how the codec
writes it:

| In the body | Today | Written as |
|---|---|---|
| `Instr.Ref is WasmFunction` (call, ref.func, return_call) | object | its `SymbolKey` (the method, the slot, or the generated part's key); runtime functions (`rt.*`) by name |
| `Instr.Ref is WasmGlobal`, `WasmTag` | object | name (globals and tags are module-wide and named) |
| `Instr.Ref is IAddress` | `LateAddr` closures over compiler lists (`_literalOffsets[i]`, static blocks), `FixedAddress` | the literal's text; the static block's (owner type, block); a fixed address as is |
| `Instr.Ref is TypeIdRef` (`Emitter.Tid`) | provisional id (`IlCompiler.TypeId`, remapped at encode) | the `TypeDesc` |
| `Instr.Ref is int[]` (br_table), `TryTableInfo` (catch clauses with a `WasmTag`), `FuncType` | values | values (tags by name) |
| `Instr.Pos` | index into the compiler's position list | (file, line), re-interned on read |
| `Instr.Inl` | index into `WasmModule.InlineScopes` | the scope's content (inlined method chain), re-interned on read |
| `WasmFunction` fields | `Name`, `FrameName`, `Family`, `RefFamily`, `ProgramCode`, `LendsLines`, `FrameSlots`, `NoFramePromotion`, `InlineHint`, `NoInline`, locals | values |

```csharp
public static class LoweredCodec
{
    public static void Write(ref CacheWriter w, SymbolCodec s, WasmFunction f, SymbolMap map); // map: object -> SymbolKey
    public static void Read(ref CacheReader r, SymbolCodec s, ISymbols into, WasmFunction f);
}
```

**Side effects of lowering that a decoded body must replay.** Lowering records some facts for late emission besides
the symbols it requests. For example, `IlLiteral` (impl-3-tokens, `Lower/InternTable.cs`) records each `ldstr` text for
the intern table. Each such record is its own request kind in `ISymbols` and its own reference kind in the lowered
entry. Then a warm hit replays it, and a wave buffers it and applies it in queue order. A record is a plain addition to a
set, with no ids of its own. Piece 3 checks that every side effect of `FunctionLowering` is either a symbol request or
one of these records (the inventory in `docs/design/shift-1-parallel/lowering-inventory.md`).

### 4.3 Lowering's symbol requests (`src/Il2Wasm/IL/Cache/Symbols.cs`, piece 3; routed by shift 6 in IlCompiler.cs)

```csharp
public interface ISymbols
{
    WasmFunction Function(MethodDesc m);          // IlCompiler.FunctionFor
    WasmFunction Dispatch(MethodDesc slot);        // DispatchFor
    WasmFunction Generated(SymbolKey key);         // IsInst/Cast/Unbox/Init/GuardFallback/thunks/runtime parts
    int TypeId(TypeDesc t);
    void Constructed(TypeDesc t);
    IAddress Literal(string s);
    IAddress StaticAddress(TypeDesc owner, int block);
    void Warn(string id, string message, MethodDesc? at, int ilOffset);
}
public readonly record struct SymbolKey(SymbolKind Kind, TypeDesc? Type, MethodDesc? Method, string? Extra);

/// A method's requests in order (distinct), for the lowering cache (replayed on a hit) and for parallel lowering
/// (applied at the wave's end in queue order).
public sealed class SymbolLog : ISymbols { public SymbolLog(ISymbols inner, bool buffer); public void ApplyTo(ISymbols target); }
```

**Inventory (impl-1-parallel, work/shift-1-parallel cc822c0, `docs/design/shift-1-parallel/lowering-inventory.md`):**
lowering uses 90 compiler members: 62 make a symbol on first request (most are `*Fn` helpers ending in
`FunctionFor(CoreMethod(..))` or `Module.AddFunction`), 10 are notes whose order reaches the module (type ids,
constructed/reflectable order, records), 9 are memos written on read, plus direct `Module` writes (filter functions,
table slots) and the shared `_compiling` field. So `ISymbols` is: the 8 methods above, `Generated(SymbolKey)` covering
every `*Fn` helper by a `SymbolKind` (no method per helper), `TableSlot(WasmFunction)`, `FilterFunction(...)`,
`InlineScope(...)`, and `void Note(NoteKind kind, object key)` for the 10 notes, all buffered and replayed in queue
order; the current method is passed in, never read from `_compiling`; the 9 memos are computed before a wave starts.
The exact shapes are agreed between impl-1-parallel, impl-1-lowered and shift 6's `needs` before `needs` routes them.

Shift 6 adds `internal ISymbols Symbols` to IlCompiler (default: today's methods) and routes the listed calls through
it; FunctionLowering's call sites (piece 5's files) call `C.Symbols`.

### 4.4 Recorded reads and the import cache (`Reach/ImportCache.cs`, piece 2; called by shift 6's engine)

```csharp
public readonly record struct FactRead(Il2Wasm.IL.Reach.Dataflow.Cell Cell, string Answer);
public sealed class ImportCache
{
    public (ImportFacts? Facts, MethodSummary Summary, IReadOnlyList<FactRead> Reads)? Hit(MethodDesc m, IFactView facts);
    public void Put(MethodDesc m, IReadOnlyList<FactRead> reads, ImportFacts? facts, MethodSummary summary);
}
```

Agreed: lead-thread DECISION 20261205-212605 (recorded in SHIFT-6.md 3.7). `Cell` is shift 6's
`record struct Cell(char Kind, object Key, int Index = 0)` (`Reach/Dataflow/Cells.cs`), used as is. Answers for sets
and type sets are sorted stable names; reads are ordered and include `PureCalls`' and preinit's reads during an
import; on a hit the engine takes the returned reads as the import's reads. Serialization of `ImportFacts` and `MethodSummary` lives in shift 1's own files (`Cache/ImportCodec.cs`),
with a test that fails when either type gains a field the codec does not write (reflection over the fields), so a
change by shift 6 or shift 2 cannot silently drop an input.

### 4.5 The store (`src/Il2Wasm/IL/Cache/CacheStore.cs`, piece 1)

```csharp
public sealed class CacheStore : IDisposable
{
    public static CacheStore? Open(string? dir, ConfigKey config);   // null: caching off (IL2WASM_CACHE=off)
    public bool TryGet(QueryKind q, Tier tier, ReadOnlySpan<byte> key, out ReadOnlyMemory<byte> value);
    public void Put(QueryKind q, Tier tier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);  // flushed at Dispose
    public CacheStats Stats { get; }
}
public enum QueryKind : byte { Import = 1, Lowered = 3 }
public sealed record ConfigKey(Guid CompilerMvid, string FrameworkHash, string ProgramHash, string Switches);
```

Switches: `IL2WASM_CACHE=off|on|verify` (`off` until piece 4 shows every suite byte-identical, then `on`),
`IL2WASM_CACHE_DIR`, `IL2WASM_CACHE_STATS=1`.

### 4.6 The import executor (`src/Il2Wasm/IL/Cache/ImportExecutor.cs`, piece 5)

```csharp
// A batch is the engine's whole queue of MethodNodes at that point, never sized by the thread count; the engine applies
// the results in node-id order, so range widening (order-dependent) and the module bytes do not depend on the executor
// (DECISION 20261205-212605, amendment a).
public interface IImportExecutor { void Run(IReadOnlyList<MethodNode> batch, Action<MethodNode> importOne); }
public sealed class ParallelImportExecutor(int workers) : IImportExecutor { /* chunks; exceptions in batch order */ }
```

## 5. Migration plan

1. Piece 1 lands the store and codecs with round-trip tests (no behaviour change).
2. Piece 2: `ImportCache` gains the persisted tier behind `IL2WASM_CACHE`; today's in-memory path is unchanged when it
   is off. It targets today's `RoundFacts.Answer` reads first, and switches to `IFactView` reads when shift 6's core
   lands (the read log has the same shape).
3. Piece 5a: the executor; used by shift 6's engine once it exists; until then measured on today's reach with a
   local harness (no edit to `Memory/Solver.cs`).
4. Piece 3: after shift 6 core and shift 2's solution interface: lowering cache lookup/replay at the one lowering,
   with `SymbolLog`.
5. Piece 5b: parallel lowering waves with a buffering `SymbolLog`.
6. `IL2WASM_CACHE=on` and `IL2WASM_PARALLEL=1` become defaults in the shift's last commit, after piece 4's runs.

## 6. Pieces

Ownership follows the lead's DECISIONs: shift 1 owns `Reach/ImportCache.cs`, everything under
`src/Il2Wasm/IL/Cache/`, and the files listed below; never `Lower/IlCompiler.cs`, `Lower/Phases.cs`, `Lower/Need.cs`,
`Reach/RoundFacts.cs`, `Reach/ProgramFacts.cs`, `Reach/PureCalls.cs`, `Reach/Sccp.cs`, `Ir/ImportFacts.cs` (shift 6),
`Memory/Solver.cs`, `Lower/FunctionLowering.Plan.cs` (shift 2). Hooks inside those are asked for in the owner's thread.

| # | Piece (thread) | Owns | Depends on | Tested by | Range |
|---|---|---|---|---|---|
| 1 | **store** (`shift-1-store`) | `Cache/SymbolCodec.cs`, `CacheStore.cs`, `ConfigKey.cs`, `CacheWriter.cs`, `CacheReader.cs`, `LoweredCodec.cs`; `tests/Il2Wasm.IL.Tests/CacheChecks.cs` | — | every symbol and lowered function of hello and bench round-trips; two processes writing at once; a torn segment ignored | 500–509 |
| 2 | **import** (`shift-1-import`) | `Reach/ImportCache.cs`, `Cache/ImportCodec.cs`, `tests/Il2Wasm.IL.Tests/ImportCacheChecks.cs` | 1's interfaces; shift 6's `IFactView` read log (§4.4) | verify mode clean on the default suite; hit rates hello→bench, bench→hello; codec field-coverage check | 510–519 |
| 3 | **lowered** (`shift-1-lowered`) | `Cache/Symbols.cs`, `Cache/LoweredCache.cs`, `tests/Il2Wasm.IL.Tests/LoweredCacheChecks.cs` | 1; shift 6's `ISymbols` routing in IlCompiler.cs; shift 2's solution read surface | cold/warm/verify byte-identical on all suites; per-method lowering time warm vs cold | 520–529 |
| 4 | **measure** (`shift-1-measure`) | `tools/compile-bench.mjs`, runner mode `cache` in `tests/Il2Wasm.IL.Tests/Program.cs` + `CacheMode.cs`, `tools/build-corelib.mjs` (`--warm`), `tools/determinism.sh` | — | the tool on main; every piece's numbers | 530–539 |
| 5 | **parallel** (`shift-1-parallel`) | `Cache/ImportExecutor.cs`, `Cache/Symbols.cs` (until piece 3 starts), `Lower/FunctionLowering.cs`, `Lower/FunctionLowering.SelfTest.cs` (`FunctionLowering.Threads.cs` is shift 3 piece counts', lead thread 20261205-222547), `Ir/Importer.cs` (thread safety) | 3's `SymbolLog` for lowering; shift 6's batch API for imports | `IL2WASM_PARALLEL=0` vs `1` byte-identical on all suites; wall time hello, bench, self | 540–549 |

Sequencing: 1 and 4 start at once (unchanged). 2 starts at once against today's `RoundFacts` reads. 5's import half
starts at once (executor + thread-safety audit, a list of asks to shift 6). 3 and 5's lowering half start when shift
6's core (the one lowering) and shift 2's solution interface exist; until then 3 prototypes the codec round trip
in-compile ("lower, write, read back, compare").

### 6.1 Piece 3's brief (written 06 Dec from `docs/design/shift-1-parallel/lowering-inventory.md`)

A lowered entry (Q3) is keyed by the method's import entry and the configuration key. It holds:
- **the body**, through `LoweredCodec` (piece 1, round trip already tested in 500–509);
- **the request log**, every `ISymbols` request and `Note` in order, which is the inventory's classes A and B:
  62 symbol makers and 10 notes;
- **the recorded reads with their answers**: class C and C*, plus the plan's answers for this method.

A warm hit checks the reads, replays the log into the compile's `ISymbols` and decodes the body against the answers.
Under verify it lowers again and compares the bytes.

What lowering reads (C/C*), and how each read becomes a recorded read:
| Read | Today | In Q3 |
|---|---|---|
| `Solution` (plan, released, signatures) | shift 2's surface | answers through shift 2's frozen solution interface (depends on it) |
| `Groups`, `LinksLeaves`, `Parts`, `PinsStatic*` | lazy memos over the solution | a recorded read per question asked (the memo stays and only the answer is recorded) |
| `SharesSlot`, `SharesType` (ThreadEscape) | memos; **HoldsSet grows TypeSets' ids** | shift 5's TypeSets freeze before lowering (agreed); then a pure recorded read |
| `CoreMethod` | **`Facts.MarkIndirect` writes ProgramFacts** | shift 6 settles the mark in the fixed point, so on the engine path CoreMethod is a pure lookup; IL2WASM_DATAFLOW_CHECK fails an unset mark (design-lead-6, shift-1-parallel 20261206-024633) |
| `Facts.Substitutions` | lazy XML load | thread-safe load (shift 6 ask 6); the answer is recorded |
| `CanonActive` / Known | computed once | frozen before lowering (3.4) and part of the configuration answer |
| `CheckLiveOn`, `Context`, `ExceptionTag`, `Rt`, `StackPointer`, `TokenAddress` | fixed per compile | covered by the configuration key, or the same for every method |
| `LoweringPos` | **one shared field lowering writes** | per lowering, in the lowering's own state (5b) |
| `TryIntrinsic`'s flags (`_assembliesWanted`, `_resourcesWanted`, `_fieldPlansWanted`, ...) | set during lowering | each one a `Note` |
| `IlLiteral` (intern table) | records text | a `Note` (4.2) |

Done means:
- verify mode is clean on every suite;
- warm and cold are byte-identical to off;
- an unrouted side effect is found by the verify check "the compile's state after a hit equals its state after
  lowering". That check compares the A/B tables' contents and orders after every method, under
  `IL2WASM_CACHE=verify`.

## 7. Targets

Measured with `tools/compile-bench.mjs` in the same container as §1, against main; shift 6's engine is the baseline
once it lands (it removes the rounds; its own target is "no program slower than main by 3%").

- hello: 13.5 s today. With shift 6 (one lowering, ~0.8 s of fixed point measured by SHIFT-6.md) plus a warm cache
  (imports and lowering of framework methods reused) and parallel lowering: under 3 s warm.
- bench: 22.9 s today → under 5 s warm.
- self-build: main + baba772 takes 1,057 s / 8.28 GB (1.4). The owner's comparison is NativeAOT-LLVM's **80 s and 8.7 GB** for the same project. Today: §1.4. What
  the shifts together reach: shift 6 removes the rounds and the restart's repeated rounds; shift 1 removes the
  framework's share of import and lowering on a warm cache and divides the rest by the cores. Shift 1's target: warm
  self-build under 2× NativeAOT-LLVM's time (160 s) on 4 cores and peak memory not above today's; reaching 80 s needs
  the solve (type sets, groups, signatures: shift 2's inference) and the back end to scale too, which this shift
  measures and reports but does not own.
- Cold (empty cache), serial: no slower than the baseline by more than 3% (the cost of recording and writing).
- Output: byte-identical to the baseline for every IL test program, cold, warm, verify, parallel and serial.

## 8. Risks

| Risk | Mitigation |
|---|---|
| An untracked input makes a hit wrong (output differs from a cold compile) | verify mode recomputes every hit; the cache tests run cold/warm/verify on every IL test program; the cache stays `off` by default until piece 4 shows the full suites clean |
| Lowering's compiler-state reads are many and scattered (82 distinct compiler members from FunctionLowering alone), so Q3's read inventory misses one | `ISymbols` makes every request explicit; the remaining reads are found by verify mode on every suite; the cache stays off by default until then |
| `PureCalls` and preinit read static values that differ by program | they read through `IFactView` (asked of shift 6, §4.4), so their answers are recorded reads, not trusted |
| Parallel import finds a thread-unsafe corner of the type system or of a shift 6 file | results are merged serially in node-id order; `IL2WASM_PARALLEL=0` is the fallback; the determinism test runs both |
| Memory: a persisted cache adds an index, parallel lowering holds a wave of bodies | the index is loaded lazily per tier; waves are capped in size; peak RSS is a target in §7 |
| Stale cache after a compiler rebuild | the compiler MVID is in the configuration key |
| The threaded restart doubles the self-build's import work | shift 6 owns the restart; the threaded configuration's entries are persisted, so a warm self-build pays neither configuration's imports |
| Shifts 2 and 6 change `MethodSummary`, `ImportFacts` and the solution's read surface while shift 1 serializes them | codec field-coverage tests fail on any new field; piece 3 starts only on shift 2's interface; the compiler MVID keys the store |
| The self-hosted compiler's store goes through host/fs.mjs | Checked by reading the code (06 Dec). The store uses only create-exclusive (O_EXCL), rename, unlink, mkdir, readdir, stat and positional reads, and host/fs.mjs has all of them. FLock is a no-op in the runtime, and the store doesn't rely on locks. One caveat: the host's random_seed is a constant (host/engine.mjs), so Guid.NewGuid gives the same sequence in every self-hosted process. Two self-hosted compiles finishing in the same millisecond would pick the same segment and .tmp name. CreateNew then fails for one of them, which loses that compile's new entries with a warning but corrupts nothing. Still to do: a real self-hosted cold and warm run once piece 2 lands |
| Interfaces between shifts move while pieces are built | §4.4 is agreed with design-lead-6 in the lead thread before shift 6 freezes its API; §4.3's routing is shift 6's to write |

## 9. Measurement wrapper

```python
# rtime.py: wall, CPU and peak RSS of a child process
import sys, subprocess, resource, time
t=time.time(); p=subprocess.run(sys.argv[1:]); w=time.time()-t
r=resource.getrusage(resource.RUSAGE_CHILDREN)
sys.stderr.write(f"WALL {w:.1f} s  USER {r.ru_utime:.1f} s  SYS {r.ru_stime:.1f} s  MAXRSS {r.ru_maxrss//1024} MB  exit {p.returncode}\n")
```

Piece 4 replaces it with `tools/compile-bench.mjs`.
