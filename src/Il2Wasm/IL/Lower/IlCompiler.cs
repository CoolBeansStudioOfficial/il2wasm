#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Lower.Preinit;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

/// <summary>An address fixed when the module is laid out.</summary>
sealed class LateAddr(Func<int> f) : IAddress { public int Address => f(); }

/// <summary>The IL front end's whole-program driver: from an entry method, every method reached is imported, counted
/// (naively) and lowered to the back end's WasmModule; then the whole-program parts are made (type ids, the dispatch
/// stubs over the constructed types, type tests, the destroy function, statics and literals, init and main), and the
/// module is encoded by the existing back end.</summary>
public sealed partial class IlCompiler
{
    readonly IlContext _ctx;
    /// <summary>The whole program's facts for each import (Reach/: substitutions, feature switches, calls evaluated).</summary>
    internal readonly Il2Wasm.IL.Reach.ProgramFacts Facts = new();
    internal readonly WasmModule Module = new();
    internal readonly RtFns Rt;
    internal readonly WasmTag ExceptionTag = new("cs_exception", new FuncType([ValType.I32], []));
    internal readonly WasmGlobal StackPointer = new("__stack_pointer", ValType.I32, true, 0) { Export = "__stack_pointer" };
    /// <summary>The shadow stack's size (the operation-tree front end's default).</summary>
    public int StackSize = 1 << 20;
    /// <summary>The module's largest memory in pages (0: the default, 1 GiB); a compiler that compiles large programs asks for up to 65536 (4 GiB).</summary>
    public int MaxPages;
    readonly Dictionary<MethodDesc, WasmFunction> _functions = new();
    readonly Queue<(MethodDesc, WasmFunction)> _queue = new();
    /// <summary>Set once the last compile of what was reached is done (Emit): a method asked for after it would be made and queued but never compiled, its call left to a function with no body, so it is a build error (LateRequest).</summary>
    bool _lateClosed;

    readonly Dictionary<TypeDesc, int> _typeIds = new();
    readonly List<TypeDesc> _types = [];
    readonly HashSet<TypeDesc> _constructed = [];
    readonly List<TypeDesc> _constructedOrder = [];
    readonly Dictionary<MethodDesc, WasmFunction> _stubs = new();
    /// <summary>Per dispatch slot, how many of _constructedOrder (append-only) its implementations were resolved over:
    /// the pairs resolved are a prefix for each slot, so a count stands for them (a set of the pairs was quadratic).</summary>
    readonly Dictionary<MethodDesc, int> _resolvedUpTo = new();
    Dictionary<(TypeDesc, MethodDesc), MethodDesc?> _impl = new();
    DispatchIndex.Defs _dispatchDefs = new();
    DispatchIndex? _dispatchIndex;

    /// <summary>The constructed types (positions in _constructedOrder, from..to) that may implement the slot (DispatchIndex).</summary>
    IEnumerable<TypeDesc> RelatedConstructed(TypeDesc owner, int from, int to)
    {
        _dispatchIndex ??= new DispatchIndex(_dispatchDefs);
        foreach (int i in _dispatchIndex.Candidates(_constructedOrder, owner, from, to)) yield return _constructedOrder[i];
    }
    readonly Dictionary<TypeDesc, WasmFunction> _isinst = new(), _cast = new(), _unbox = new(), _init = new();
    readonly Dictionary<string, (IAddress addr, int index)> _literals = new();
    readonly List<string> _literalOrder = [];
    readonly Dictionary<(TypeDesc, int), int> _staticBlockAt = new();
    readonly List<(TypeDesc t, bool gc, int size, int align)> _staticBlocks = [];
    readonly Dictionary<TypeDesc, IAddress> _initFlags = new();
    int _dataEnd, _staticsBase, _staticsEnd, _heapBase;
    readonly int[] _literalAt;
    IAddress? _nameTable;
    int[] _finalIds = [];
    /// <summary>A static method of no arguments returning an int, exported as il2wasm_live (the tests' leak check: the
    /// blocks the allocator holds).</summary>
    public MethodDesc? LiveCounter;
    /// <summary>Count the objects the runtime allocates and frees (Rt.AllocObject, FreeObject, FreeFixed), exported as
    /// il2wasm_live: the tests' leak check on the IL CoreLib (IL2WASM_IL_COUNT_OBJECTS=1).</summary>
    public bool CountObjects
    {
        get => _countObjects;
        // (a group's members are freed one by one through Rt.FreeObjectArena, which counts, not in a list by their
        // pages: Rt.NoFreeList reads 1, Ir/Constants.cs)
        set { _countObjects = value; Ir.Constants.ObjectsCounted = value; }
    }
    bool _countObjects = SetCounted(Environment.GetEnvironmentVariable("IL2WASM_IL_COUNT_OBJECTS") == "1");
    static bool SetCounted(bool v) { Ir.Constants.ObjectsCounted = v; return v; }
    bool _countWrapping;
    IAddress? _liveTypes;
    const int LiveTypeSlots = 16384;
    static readonly bool s_noSqrtBreak = Environment.GetEnvironmentVariable("IL2WASM_NO_SQRT_BREAK") == "1";

    /// <summary>The module's types by the id in their objects' headers (after Compile).</summary>
    public IReadOnlyDictionary<int, TypeDesc> FinalTypes { get; private set; } = new Dictionary<int, TypeDesc>();
    /// <summary>The last round's thread escape (the tests ask which types may be shared); null when unsolved.</summary>
    public Il2Wasm.IL.Memory.ThreadEscape? FinalEscape { get; private set; }
    /// <summary>Keep the last round's thread escape for FinalEscape (it holds the round's solution until the compiler goes).</summary>
    public bool KeepEscape;
    Il2Wasm.IL.Memory.ThreadEscape? _escape;

    Dictionary<int, TypeDesc> FinalTypeMap()
    {
        var r = new Dictionary<int, TypeDesc>();
        if (_finalIds.Length == _types.Count) for (int i = 0; i < _types.Count; i++) r[_finalIds[i]] = _types[i];
        return r;
    }
    IAddress? _counted;
    /// <summary>What is not compiled yet traps where it is reached (each one a warning), instead of failing the build:
    /// to measure how far a program gets (IL2WASM_IL_LENIENT=1).</summary>
    public bool Lenient = Environment.GetEnvironmentVariable("IL2WASM_IL_LENIENT") == "1";
    /// <summary>IL2WASM_IL_DUMP=name: the IR of the methods whose name contains it, on stderr.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2WASM_IL_DUMP") is { Length: > 0 } d ? d : null;

    public IlCompiler(IlContext ctx)
    {
        _ctx = ctx;
        Module.Tags.Add(ExceptionTag);
        Module.Globals.Add(StackPointer);
        // (the back end's frame promotion follows it: Wasm/FrameSlots.cs; FunctionLowering records each frame's places)
        Module.StackPointer = StackPointer;
        Rt = new RtFns(this);
        Facts.Resolve = Implementation;
        // (the manager is the compilation's, not the round's: the facts it answers go into RoundFacts, which outlive the round)
        if (!PreinitOff) { var pm = PreMgr; Facts.PreinitStatic = pm.StaticValue; }
        Facts.Native = NativeMethod;
        if (RcStats.On) RcStats = new RcStats(this);
        _literalAt = [];
        // (string's type id is fixed at 1: the CoreLib's string allocation writes it)
        Constructed(_ctx.GetWellKnownType(WellKnownType.String));
    }

    internal TypeSystemContext Context => _ctx;

    internal MethodDesc CoreMethod(string ns, string type, string name)
    {
        var t = _ctx.SystemModule.GetType(Encoding.UTF8.GetBytes(ns), Encoding.UTF8.GetBytes(type), throwIfNotFound: true);
        var r = t.GetMethods().FirstOrDefault(m => m.GetName() == name) ?? throw new InvalidOperationException($"CoreLib has no {ns}.{type}.{name}");
        // (the generated code calls it with arguments of its own)
        Facts.MarkIndirect(r);
        return r;
    }

    MethodDesc? TryCoreMethod(string ns, string type, string name)
    {
        var t = _ctx.SystemModule.GetType(Encoding.UTF8.GetBytes(ns), Encoding.UTF8.GetBytes(type), throwIfNotFound: false);
        var r = t?.GetMethods().FirstOrDefault(m => m.GetName() == name);
        if (r != null) Facts.MarkIndirect(r);
        return r;
    }

    // ------------------------------------------------------------------ the whole program

    byte[] CompileOnce(MethodDesc? entry)
    {
        PhaseLog.Watch();
        // (plugins: run once, before the compile's first round, PluginHooks.cs)
        if (Plugins.Count > 0 && entry != null && _pluginState == null && _round == 0) RunPlugins(entry);
        if (Il2Wasm.IL.Reach.ImportCache.On && _round == 0) Facts.Cache = new Il2Wasm.IL.Reach.ImportCache();
        // (the whole program to a fixed point, Reach/Rounds.cs: each round reaches the program with what the round
        // before proved of it, until nothing more is proved; the last round's module is the one encoded)
        if (s_worklist && Il2Wasm.IL.Reach.RoundFacts.Rounds > 1 && !Il2Wasm.IL.Reach.ProgramFacts.Off && _round == 0)
            return CompileWorklist(entry);
        if (s_solveRounds && Il2Wasm.IL.Reach.RoundFacts.Rounds > 1 && !Il2Wasm.IL.Reach.ProgramFacts.Off && _round == 0)
            return CompileSolveRounds(entry);
        if (Il2Wasm.IL.Reach.RoundFacts.Rounds > 1 && !Il2Wasm.IL.Reach.ProgramFacts.Off && _round == 0)
        {
            int rounds = Il2Wasm.IL.Reach.RoundFacts.Rounds;
            // (the memory passes that only shape the encoded module run in its round alone, PlanContext.FinalRound:
            // the last round by the cap, or the one more round run after the facts are stable)
            bool gate = Il2Wasm.IL.Memory.Pipeline.Planned;
            // (every round, round 0 included, is a compiler of its own, held only by the holder: a round's compiler,
            // module, bodies and solution are let go before the next round reaches, so one round is held at a time.
            // The rounds run in methods of their own, so that no slot of this frame keeps an old round; a round's
            // main function is the round's own field, for the same reason: its code reaches its compiler)
            var h = new RoundHolder();
            FirstRound(h, entry, !gate);
            // (the cap's last round can still need another (Solver.NeedsAnotherRound: lowering imported late what its
            // solve did not cover, which the next round is seeded with): up to ExtraRounds more are made then, each
            // one encodable; past them it is the error CheckEncodable gives)
            for (int r = 1; r < rounds || h.C!._solver?.NeedsAnotherRound == true && r < rounds + ExtraRounds; r++)
            {
                bool stable = NextRound(h, entry, r, !gate || r >= rounds - 1);
                if (stable)
                {
                    // (stable before the cap with the gate on: one more round from the same facts, the encoded one)
                    if (!h.C!.FinalRound)
                    {
                        LastRound(h, entry, r + 1);
                        // (the encoded round can lower what no round reached (a made type's constructor thunk), and import it late: the solve did not
                        // cover it, so another encoded round is made from it, up to ExtraRounds, as for the cap's last round: Solver.NeedsAnotherRound)
                        for (int extra = 2; h.C!._solver?.NeedsAnotherRound == true && extra <= ExtraRounds + 1; extra++) LastRound(h, entry, r + extra);
                    }
                    break;
                }
            }
            // (the imports kept across the rounds are not read again: the encoded round's go before it is encoded)
            Facts.Cache = null;
            return EmitRound(h);
        }
        var only = Reach(entry);
        _solver?.CheckEncodable();
        var one = Emit(only);
        FinalTypes = FinalTypeMap(); FinalEscape = _escape;
        return one;
    }

    /// <summary>An intrinsic another shift lowers in a file of its own (shift 3: Rt.LocalLock in Lower/MonitorElision.cs), after the
    /// arguments are pushed; set done when it lowered the call (and its result). Without an implementation the call compiles to nothing.</summary>
    partial void ShiftIntrinsic(string key, Emitter e, Node n, FunctionLowering fl, ref bool done);

    /// <summary>The rounds made past the cap (IL2WASM_IL_ROUNDS) while the last one needs another.</summary>
    const int ExtraRounds = 4;

    /// <summary>The round being compiled (IlCompiler.Compile's rounds) and the round before's facts.</summary>
    sealed class RoundHolder { public IlCompiler? C; public Il2Wasm.IL.Reach.RoundFacts? Facts; }
    /// <summary>A round's main function (the round's own, so that the driver holds no function of an old round).</summary>
    WasmFunction? _main;

    IlCompiler FreshRound(int r, bool final)
    {
        PhaseLog.NoteRound();
        var x = new IlCompiler(_ctx) { StackSize = StackSize, MaxPages = MaxPages, LiveCounter = LiveCounter, CountObjects = CountObjects, Lenient = Lenient, Checked = Checked, KeepEscape = KeepEscape, _round = r, FinalRound = final };
        CarryOver(x);
        PhaseLog.Track("c" + r, x);
        x.Facts.Cache = Facts.Cache;
        x.Facts.Pure.ShareWith(Facts.Pure);
        return x;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void FirstRound(RoundHolder h, MethodDesc? entry, bool final)
    {
        var c = h.C = FreshRound(0, final);
        c._main = c.Reach(entry);
        // (round 0's warnings are reported with the encoded round's, as when this compiler ran round 0 itself)
        Diagnostics.AddRange(c.Diagnostics);
        h.Facts = c.Facts.Close(c.SlotImplementations(), c._constructedOrder);
    }

    /// <summary>The next round's compiler from the round held (its seeds), which is let go.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    int Advance(RoundHolder h, int r, bool final)
    {
        var next = FreshRound(r, final);
        next.Facts.Previous = h.Facts;
        h.C!.SeedNext(next);
        int before = h.C._functions.Count;
        h.C = next;
        return before;
    }

    /// <summary>Round r over the round before's facts; true when its facts are the same (stable).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    bool NextRound(RoundHolder h, MethodDesc? entry, int r, bool final)
    {
        int before = Advance(h, r, final);
        var next = h.C!;
        var facts = h.Facts!;
        next._main = next.Reach(entry);
        var nf = next.Facts.Close(next.SlotImplementations(), next._constructedOrder);
        // (stable: the same facts, or the same reach and as many facts of each kind; an argument's value can
        // change between rounds without changing what is reached, and every round's facts are sound)
        bool stable = nf.SameAs(facts) || next._functions.Count == before && nf.ToString() == facts.ToString();
        // (a round whose solve turned out too optimistic, Solver.NeedsAnotherRound, is never the last)
        if (next._solver?.NeedsAnotherRound == true) stable = false;
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1") Console.Error.WriteLine($"round {r}: at {PhaseLog.Stamp} s, {next._functions.Count} methods, {nf}{(stable ? " (stable)" : "")}{CacheText()}");
        h.Facts = nf;
        return stable;
    }

    /// <summary>The one more round after the facts are stable, from the same facts: the encoded one.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void LastRound(RoundHolder h, MethodDesc? entry, int r)
    {
        Advance(h, r, true);
        var last = h.C!;
        last._main = last.Reach(entry);
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1") Console.Error.WriteLine($"round {r}: at {PhaseLog.Stamp} s, {last._functions.Count} methods (final, after stable)");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    byte[] EmitRound(RoundHolder h)
    {
        var c = h.C!;
        c.WriteLinkSites();
        h.C = null; h.Facts = null;
        c._solver?.CheckEncodable();
        var bytes = c.Emit(c._main);
        Diagnostics.AddRange(c.Diagnostics);
        FinalTypes = c.FinalTypeMap(); FinalEscape = c._escape; SourceMap = c.SourceMap;
        return bytes;
    }

    int _round;

    /// <summary>IL2WASM_IL_SOLVE_ROUNDS=1 (MEMORY-IR 3.4, phase 2): round 0 is a whole round (reach, solve, lower), the
    /// rounds after it reach and solve only, to the facts' fixed point, and one more whole round from those facts is
    /// the one encoded. A solve-only round's facts are every reached method's summary merged (a superset of the
    /// lowered ones), with what only lowering sees taken from round 0: the methods lowering marked indirect, the
    /// methods it imported late and the types it constructed (seeds of every later round). Each round reaches a subset
    /// of round 0's program, so round 0's marks stay sound for all of them. IL2WASM_IL_ROUNDS is the safety bound,
    /// reported when it is hit.</summary>
    static readonly int s_solveRoundsMode = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_IL_SOLVE_ROUNDS"), out var sr) ? sr : 0;
    static readonly bool s_solveRounds = s_solveRoundsMode is 1 or 2;
    /// <summary>The solve-only rounds' safety bound when IL2WASM_IL_ROUNDS is not set.</summary>
    const int SolveRoundsBound = 64;

    byte[] CompileSolveRounds(MethodDesc? entry)
    {
        bool trace = Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1";
        int bound = Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS") is { Length: > 0 } ? Il2Wasm.IL.Reach.RoundFacts.Rounds : SolveRoundsBound;
        FinalRound = !Il2Wasm.IL.Memory.Pipeline.Planned;
        Reach(entry);
        var facts = Facts.Close(SlotImplementations(), _constructedOrder);
        var indirect0 = facts.Indirect.ToList();
        var seedMethods = _solver!.LateMethods.Distinct().ToList();
        var seedTypes = _constructedOrder.Where(t => !_solver.IsConstructed(t)).ToList();
        if (trace) Console.Error.WriteLine($"round 0: {_functions.Count} methods, {facts}");
        _solver = null; Solution = null;
        IlCompiler Fresh(int r, bool final)
        {
            var x = new IlCompiler(_ctx) { StackSize = StackSize, MaxPages = MaxPages, LiveCounter = LiveCounter, CountObjects = CountObjects, Lenient = Lenient, Checked = Checked, KeepEscape = KeepEscape, _round = r, FinalRound = final };
            CarryOver(x);
            x.Facts.Previous = facts;
            x.Facts.Cache = Facts.Cache;
            x.Facts.Pure.ShareWith(Facts.Pure);
            x._seedMethods = seedMethods; x._seedTypes = seedTypes;
            return x;
        }
        int round = 1;
        bool fixedPoint = false;
        // (IL2WASM_IL_SOLVE_ROUNDS=2, the hybrid: after the solve-only fixed point a whole round, lowered, gives the
        // lowering-only facts again for what is reached now: the seeds it still lowered and imported, its indirect
        // marks, its constructed types. When its own facts are the fixed point's, it is the round encoded; else the
        // solve-only rounds go on from them)
        bool hybrid = s_solveRoundsMode == 2;
        IlCompiler? last = null;
        WasmFunction? main = null;
        for (int whole = 0; ; whole++)
        {
            fixedPoint = false;
            for (; round < bound; round++)
            {
                var s = Fresh(round, false);
                s.ReachPhase(entry);
                s.SolvePhase();
                var sol = s.Solution!;
                foreach (var m in sol.Methods.Items) if (sol.Summary(m) is { } sum) s.Facts.Merge(sum);
                foreach (var m in indirect0) s.Facts.MarkIndirect(m);
                var impls = new Dictionary<MethodDesc, MethodDesc[]>();
                foreach (var slot in sol.Slots) impls[slot] = sol.Targets(slot).ToArray();
                var nf = s.Facts.Close(impls, sol.Constructed);
                bool same = nf.SameAs(facts) && FieldsText(nf) == FieldsText(facts);
                if (trace) Console.Error.WriteLine($"round {round} (solve only): {sol.Methods.Count} methods, {nf}{(same ? " (fixed point)" : "")}{CacheText()}");
                facts = nf;
                if (same) { fixedPoint = true; break; }
            }
            if (!fixedPoint) Warn(DiagnosticIds.RoundsBound, $"rounds: the solve-only rounds stopped at their bound of {bound} before the facts' fixed point");
            round++;
            last = Fresh(round, true);
            bool canonBefore = s_canonKnown;
            int fatBefore = FatSigCount, rdBefore = RdOwnerCount;
            main = last.Reach(entry);
            // (shared canonical code found to be wanted while this round lowered: its early code was written without it, so the round is made again)
            if (s_canonKnown && !canonBefore || FatSigCount != fatBefore || RdOwnerCount != rdBefore) { round++; last = Fresh(round, true); main = last.Reach(entry); }
            if (!hybrid || !fixedPoint || whole >= MaxWholeRounds) break;
            var wf = last.Facts.Close(last.SlotImplementations(), last._constructedOrder);
            bool settled = wf.SameAs(facts) && FieldsText(wf) == FieldsText(facts);
            if (trace) Console.Error.WriteLine($"round {round} (whole): {last._functions.Count} methods, {wf}{(settled ? " (settled)" : "")}{CacheText()}");
            if (settled) break;
            // (the next solve-only rounds start from this whole round's facts and lowering-only marks)
            indirect0 = wf.Indirect.ToList();
            seedMethods = (seedMethods).Where(last._solver!.WasLowered).Concat(last._solver.LateMethods).Distinct().ToList();
            seedTypes = last._constructedOrder.Where(t => !last._solver.IsConstructed(t)).ToList();
            facts = wf;
            round++;
        }
        if (trace) Console.Error.WriteLine($"round {round} (encoded): {last!._functions.Count} methods");
        var bytes = last.Emit(main!);
        Diagnostics.AddRange(last.Diagnostics);
        FinalTypes = last.FinalTypeMap();
        SourceMap = last.SourceMap;
        FinalEscape = last._escape;
        return bytes;
    }

    /// <summary>The hybrid's bound on whole rounds after the first (IL2WASM_IL_SOLVE_ROUNDS=2).</summary>
    const int MaxWholeRounds = 8;

    /// <summary>The import cache's counts so far, for the rounds' trace (and resets them).</summary>
    string CacheText()
    {
        if (Facts.Cache is not { } k) return "";
        var t = $"; dispatch pairs {ImplCalls}, kept {ImplHits}, none {ImplNull}; imports kept {k.Hits}, made {k.Misses}; pure calls: memo {Il2Wasm.IL.Reach.PureCalls.MemoHits}, local {Il2Wasm.IL.Reach.PureCalls.LocalHits}, run {Il2Wasm.IL.Reach.PureCalls.Runs} ({Il2Wasm.IL.Reach.PureCalls.TaintedRuns} tainted)"; Il2Wasm.IL.Reach.PureCalls.MemoHits = Il2Wasm.IL.Reach.PureCalls.LocalHits = Il2Wasm.IL.Reach.PureCalls.Runs = Il2Wasm.IL.Reach.PureCalls.TaintedRuns = 0; ImplCalls = ImplHits = ImplNull = 0;
        k.Hits = 0; k.Misses = 0;
        return t;
    }

    /// <summary>A round's field values as text in a fixed order (the fingerprint of RoundFacts leaves them out).</summary>
    static string FieldsText(Il2Wasm.IL.Reach.RoundFacts f) =>
        string.Join("\n", f.Fields.Select(kv => kv.Key + "=" + kv.Value).OrderBy(x => x, StringComparer.Ordinal));
    /// <summary>This round's module is the one encoded (PlanContext.FinalRound; true without rounds).</summary>
    internal bool FinalRound = true;
    readonly List<string> _nativePaths = [];

    /// <summary>Each dispatch slot reached, with the implementations over the constructed types (for the next round's
    /// devirtualization).</summary>
    Dictionary<MethodDesc, MethodDesc[]> SlotImplementations()
    {
        var r = new Dictionary<MethodDesc, MethodDesc[]>();
        foreach (var slot in _stubs.Keys)
            r[slot] = RelatedConstructed(slot.OwningType, 0, _constructedOrder.Count).Select(x => Implementation(x, slot)).Concat(TemplateDispatch(slot).Select(p => Implementation(p.Template, p.Slot))).Where(i => i != null).Distinct().ToArray()!;
        return r;
    }

    /// <summary>One round over the whole program, in the three phases of docs/MEMORY-IR.md 1.2: reach (every method
    /// reached is imported and summarized, nothing lowered: Memory/Solver.cs), the solve, then lowering from main in
    /// the order lowering reaches methods (each one planned, then lowered with the body the reach phase imported).</summary>
    WasmFunction? Reach(MethodDesc? entry)
    {
        ReachPhase(entry);
        SolvePhase();
        var main = LowerPhase(entry);
        _solver!.Report();
        return main;
    }

    /// <summary>Phase 1: the program reached from its roots (the entry and the exports), each method imported.</summary>
    MethodDesc? _entryMethod;

    void ReachPhase(MethodDesc? entry)
    {
        _entryMethod = entry;
        _solver = new Il2Wasm.IL.Memory.Solver(this) { Entry = entry };
        if (entry != null) _solver.Root(entry);
        foreach (var (_, m) in AllExports(entry)) _solver.Root(m);
        // (what the round before's generated code reached and constructed: the parts lowering makes, which the IR
        // does not show; each round reaches a subset of the round before's program, so these are a sound start)
        if (_seedMethods != null) foreach (var m in _seedMethods) _solver.Root(m);
        if (_seedTypes != null) foreach (var t in _seedTypes) _solver.SeedConstructed(t);
        RootPluginExports();
        RootStateExports();
        _solver.Reach();
        PhaseLog.Mark($"r{_round} reach");
    }

    List<MethodDesc>? _seedMethods;
    /// <summary>The requesters of the seed methods (Need.cs), from the round that made them late imports.</summary>
    internal Dictionary<MethodDesc, MethodDesc[]?>? _seedNeeds;
    List<TypeDesc>? _seedTypes;

    /// <summary>Each seed's requesters: this round's record of the late ones, and the earlier rounds' for a seed carried on.</summary>
    internal Dictionary<MethodDesc, MethodDesc[]?> NeedsOfSeeds(IEnumerable<MethodDesc> seeds)
    {
        var r = new Dictionary<MethodDesc, MethodDesc[]?>();
        foreach (var m in seeds)
        {
            var now = Needs.MethodRequesters(m);
            if (_seedNeeds != null && _seedNeeds.TryGetValue(m, out var before) && !_lateWhy.ContainsKey(m)) r[m] = before;
            else r[m] = now;
        }
        return r;
    }

    /// <summary>The next round's seeds from this round: the methods lowering imported itself and this round's seeds
    /// that were lowered, and the types lowering constructed that the reach phase did not see in the IR.</summary>
    void SeedNext(IlCompiler next)
    {
        next._seedMethods = (_seedMethods ?? []).Where(_solver!.WasLowered).Concat(_solver.LateMethods).Distinct().ToList();
        next._seedNeeds = NeedsOfSeeds(next._seedMethods);
        CarryQueries(next);
        next._seedTypes = _constructedOrder.Where(t => !_solver.IsConstructed(t)).ToList();
        // (this round's solve is done with: its summaries go)
        _solver = null;
        Solution = null;
    }

    /// <summary>Phase 2: the whole-program solution (what plans read).</summary>
    void SolvePhase()
    {
        Solution = _solver!.Solve();
        Solution.Entry = _entryMethod;
        CheckThreadsSeen(); // (Threads.cs: a program that can start a thread is compiled as the threaded build)
        CheckGenerationsSeen(); // (Threads.cs: a program that can ask GC.GetGeneration is compiled with the births recorded)
        PhaseLog.Track("s" + _round, Solution);
        // (IL2WASM_BORROW_STATS: the borrows are measured on the naive plan with the solve the planner would see)
        if (Il2Wasm.IL.Memory.Pipeline.Planned || Il2Wasm.IL.Memory.Borrows.Stats) { Il2Wasm.IL.Memory.Signatures.Compute(Solution); Solution.SignaturesComputed = true; }
        PhaseLog.Mark($"r{_round} signatures");
    }

    /// <summary>Executed counts per count site (IL2WASM_COUNT_RC=1, Lower/RcStats.cs), or null.</summary>
    internal readonly RcStats? RcStats;

    Il2Wasm.IL.Memory.Solver? _solver;
    /// <summary>IL2WASM_MEM_TRACE=2: each method lowering imports itself (not reached by the reach phase), with what
    /// reached it.</summary>
    static readonly bool s_lateTrace = Environment.GetEnvironmentVariable("IL2WASM_MEM_TRACE") == "2";
    static readonly bool s_noDataPacking = Environment.GetEnvironmentVariable("IL2WASM_NO_DATA_PACKING") == "1";
    /// <summary>The round's whole-program solution (null before the solve phase).</summary>
    internal Il2Wasm.IL.Memory.ProgramSolution? Solution;

    /// <summary>Phase 3: every method reached from main lowered (and the generated parts, and what they reach).</summary>
    WasmFunction? LowerPhase(MethodDesc? entry)
    {
        _lateClosed = false;
        var main = entry != null ? FunctionFor(entry) : null;
        // il-runtime: [UnmanagedCallersOnly(EntryPoint)] exports, wrapped (Exports.cs)
        foreach (var (name, m) in AllExports(entry)) Export(name, m);
        ExportPluginParts();
        ExportStateParts();
        for (; ; )
        {
            while (_queue.Count > 0) { var (m, f) = _queue.Dequeue(); CompileMethod(m, f); }
            if (!ResolveDispatch()) break;
        }
        // the runtime's whole-program functions
        _compiling = null;
        Finish(main, entry);
        // the generated parts may reach more code (a destroy reaches FreeObject): compile it too
        for (; ; )
        {
            while (_queue.Count > 0) { var (m, f) = _queue.Dequeue(); CompileMethod(m, f); }
            if (!ResolveDispatch()) break;
        }
        // the reflection records the code reads (Assemblies.cs: assemblies' attributes), and what their factories reach
        _compiling = null;
        _programModule = entry?.OwningType is MetadataType emt ? emt.Module as EcmaModule : ProgramModule;
        while (RequestBoxedElements() | RequestArrayTypes() | RequestAttributeData() | RequestAssemblyRecords() | RequestDelegateThunks() | RequestProgramTypes() | RequestTypeAttributes() | RequestMarshalRecords() | RequestMemberRecords())
            for (; ; )
            {
                while (_queue.Count > 0) { var (m, f) = _queue.Dequeue(); CompileMethod(m, f); }
                _compiling = null;
                if (!ResolveDispatch()) break;
            }
        _compiling = null;
        // A module with no Main is embedded by a host, which calls its exports (Packages.cs): the host also gets the
        // function table, to call the function pointers the program hands it and to hand the program its own (stock
        // GodotSharp's start takes the engine's functions as a table of function pointers), and the heap, for the
        // data it hands the program by address.
        bool embedded = main == null && HasExports(entry);
        if (embedded) Module.TableExport = "__indirect_function_table";
        // (a native library shipped as WASM allocates from the module's heap: NativeLibraries.cs, Boundary/NativeHeap.cs)
        if (_nativeSection || embedded)
        {
            var nm = _ctx.SystemModule.GetType(Encoding.UTF8.GetBytes("System.Runtime.InteropServices"), Encoding.UTF8.GetBytes("NativeMemory"));
            var nalloc = nm.GetMethods().First(x => x.GetName() == "AlignedAlloc" && x.Signature.Length == 2);
            var nfree = nm.GetMethods().First(x => x.GetName() == "AlignedFree" && x.Signature.Length == 1);
            Facts.MarkIndirect(nalloc); Facts.MarkIndirect(nfree);
            var af = Module.AddFunction("il2wasm_native_alloc", new FuncType([ValType.I32], [ValType.I32]));
            af.Exports.Add("il2wasm_native_alloc");
            var ae = new Emitter(af); ae.Get(0); ae.I32(16); ae.Call(FunctionFor(nalloc)); // (16-aligned, as malloc's)
            var ff = Module.AddFunction("il2wasm_native_free", new FuncType([ValType.I32], []));
            ff.Exports.Add("il2wasm_native_free");
            var fe = new Emitter(ff); fe.Get(0); fe.Call(FunctionFor(nfree));
            for (; ; )
            {
                while (_queue.Count > 0) { var (m, f) = _queue.Dequeue(); CompileMethod(m, f); }
                _compiling = null;
                if (!ResolveDispatch()) break;
            }
        }
        PhaseLog.Mark($"r{_round} lower");
        return main;
    }


    static string Worklist_Alive() => $"{s_weakWl?.IsAlive}/{s_weakHost?.IsAlive}";

    byte[] Emit(WasmFunction? main)
    {
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_HEAPSTAT") is "1" or "wait") { Console.Error.WriteLine($"heapstat: live heap at the start of encode (after a full collection): {GC.GetTotalMemory(true) / (1 << 20)} MB, {_functions.Count} functions, pure memo {Facts.Pure.MemoCount}, pure bodies {Facts.Pure.BodyCount}, worklist alive {Worklist_Alive()}, impl cache {_impl.Count}, preinit scans {(_ctx.PreinitState is Il2Wasm.IL.Lower.Preinit.PreinitManager pmx ? pmx.ResultCounts.ToString() : "-")}"); if (Environment.GetEnvironmentVariable("IL2WASM_IL_HEAPSTAT") == "wait") System.Threading.Thread.Sleep(60000); }
        // (IL2WASM_THREADS_COMPARE=1: where the interim late-function rule (FunctionLowering.LateMethod) still decides something the
        // analysis does not cover: the lowered functions outside the solution's call graph, and the late seeds the analysis took in)
        if (ThreadBuild && Environment.GetEnvironmentVariable("IL2WASM_THREADS_COMPARE") == "1" && Solution is { } cs)
        {
            var outside = _functions.Keys.Where(m => !cs.Covers(m)).Select(m => m.ToString()!).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Console.Error.WriteLine($"threads-compare: round {_round}: {outside.Count} lowered functions outside the analysis (the interim rule's), {_seedNeeds?.Count ?? 0} late seeds with requesters");
            foreach (var o in outside) Console.Error.WriteLine("threads-compare:   outside: " + o);
        }
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_LIST_FUNCS") is { Length: > 0 } lf) System.IO.File.WriteAllLines(lf, _functions.Keys.Select(k => k.ToString()!).OrderBy(x => x, StringComparer.Ordinal));
        _lateClosed = true;
        GenerateLate();
        AddPluginSections();
        ReportPreinit();
        PhaseLog.Mark($"r{_round} generate late");
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_REACH") is { Length: > 0 } reach) WriteReach(reach);
        Layout();
        PhaseLog.Mark($"r{_round} layout");
        // (lowering is done: the round's summaries and solution are not read by encoding, which is the heaviest step)
        // (the thread escape the tests ask about, kept only when they say so: it holds the solution)
        if (KeepEscape && Solution != null) _escape = Solution.ThreadEscape;
        _solver = null; Solution = null; Facts.Cache = null;
        AddNativeLibrarySection(); // (where the native libraries' WASM goes: NativeLibraries.cs)
        AddProgramSections(); // (the version section and the project's and packages' sections: Sections.cs)
        PhaseLog.Mark($"r{_round} late parts, layout");
        Module.TypeIdMap = id => _finalIds[id];
        Module.ValidateAlways = true;
        if (MaxPages > 0) Module.MemoryMaxPages = MaxPages;
        Module.PosShown = p => p >= 0 && p < _positions.Count; // il-runtime: positions are the program's own (DebugInfo.cs)
        // (IL2WASM_IL_BODY=name: the WASM bodies of the functions whose name contains it, before the back end's passes)
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_BODY") is { Length: > 0 } wb)
            foreach (var f in Module.Functions.Where(f => f.Name.Contains(wb)))
            {
                Console.Error.WriteLine($"== {f.Name} ({string.Join(" ", f.Locals)})");
                int depth = 0;
                for (int i = 0; i < f.Body.Count; i++)
                {
                    var ins = f.Body[i];
                    if (ins.Op is WOp.End or WOp.Else) depth--;
                    Console.Error.WriteLine($"{i,4}: {new string(' ', 2 * Math.Max(0, depth))}{ins.Op} {ins.Imm} {(ins.Ref is int[] t ? string.Join(",", t) : ins.Ref)}");
                    if (ins.Op is WOp.Block or WOp.Loop or WOp.If or WOp.TryTable or WOp.Else) depth++;
                }
            }
        // (the back end's passes for a build with no threads: no memory-size syncs, the counts' common case written out where they are done)
        Module.UsesThreads = Ir.Constants.Threads || Environment.GetEnvironmentVariable("IL2WASM_IL_THREAD_PASSES") == "1";
        Module.CountFastPaths = !Checked && Environment.GetEnvironmentVariable("IL2WASM_IL_WATCH") is not { Length: > 0 };
        WasmModule.Encoded enc;
        try { enc = Module.Encode(optimize: Environment.GetEnvironmentVariable("IL2WASM_IL_NO_OPT") != "1"); }
        catch when (Environment.GetEnvironmentVariable("IL2WASM_IL_BODY") is { Length: > 0 } wb2)
        {
            foreach (var f in Module.Functions.Where(f => f.Name.Contains(wb2))) { Console.Error.WriteLine("== after: " + f.Name); for (int i = 0; i < f.Body.Count; i++) Console.Error.WriteLine($"{i,4}: {f.Body[i].Op} {f.Body[i].Imm} {f.Body[i].Ref}"); }
            throw;
        }
        PhaseLog.Mark($"r{_round} encode");
        if (Module.ValidationProblems.Count > 0) throw new InvalidOperationException("invalid module:\n" + string.Join("\n", Module.ValidationProblems.Take(10)));
        return WithDebugSections(enc); // il-runtime: the frames and lines sections (DebugInfo.cs)
    }

    static FuncType Sig(MethodDesc m)
    {
        var ps = new List<ValType>();
        if (!m.Signature.IsStatic) ps.Add(ValType.I32);
        for (int i = 0; i < m.Signature.Length; i++) ps.Add(FunctionLowering.ValOf(Kinds.Of(m.Signature[i])));
        var r = m.Signature.ReturnType;
        // (a struct result: the caller's buffer, the last parameter)
        if (!r.IsVoid && Kinds.Of(r) == VK.Struct) { ps.Add(ValType.I32); return new FuncType(ps.ToArray(), []); }
        return new FuncType(ps.ToArray(), r.IsVoid ? [] : [FunctionLowering.ValOf(Kinds.Of(r))]);
    }

    static readonly string? s_fnTrace = Environment.GetEnvironmentVariable("IL2WASM_FN_TRACE") is { Length: > 0 } ft ? ft : null;
    /// <summary>A method first asked for once everything reached is compiled (the parts GenerateLate makes call it) would have no body: the module is wrong, silently (a call to it is dropped), so the build fails. The runtime function the generated code calls is asked for earlier (Finish, or where its call is first lowered).</summary>
    void LateRequest(MethodDesc m)
    {
        if (_lateClosed) throw new InvalidOperationException($"{m} was first asked for after the last compile (GenerateLate): it would never be compiled; ask for it in Finish");
    }

    internal WasmFunction FunctionFor(MethodDesc m)
    {
        // (a method reached other than by the calls the constant propagation saw: its arguments are not known)
        if (_compiling == null || !Facts.IsDirectCallee(_compiling, m)) Facts.MarkIndirect(m);
        if (s_fnTrace != null && !_functions.ContainsKey(m) && m.ToString()!.Contains(s_fnTrace)) Console.Error.WriteLine("fn: " + m + " first asked for by " + _compiling);
        if (_functions.TryGetValue(m, out var f)) return f;
        if (m is ArrayMethod am) return MdArrayMethod(am);
        // (a delegate type's Invoke has no IL: the generated invoke, also as a function value, a delegate of a
        // delegate's Invoke)
        if (IsDelegateInvoke(m) && m.GetTypicalMethodDefinition() is EcmaMethod { IsRuntimeImplemented: true }) return _functions[m] = DelegateInvoke(m);
        if (m.GetTypicalMethodDefinition() is EcmaMethod em && em.GetDecodedCustomAttribute("Il2Wasm.Runtime", "ImportAttribute") is { } imp)
        {
            f = Module.AddImport((string)imp.FixedArguments[0].Value!, (string)imp.FixedArguments[1].Value!, m.ToString(), Sig(m));
            f = SuppressibleImport(m, f); // (a plugin's clone may suppress it: PluginHooks.cs)
            _functions[m] = f;
            return f;
        }
        // (CountObjects: the runtime's allocation and free of objects counted, il2wasm_live reads the count)
        if (CountObjects && m.OwningType is MetadataType { Name: var _ } rtt && rtt.GetName() == "Rt" && rtt.GetNamespace() == "Il2Wasm.Runtime"
            && m.GetName() is "AllocObject" or "FreeObject" or "FreeFixed" or "FreeObjectArena" && !_countWrapping)
        {
            _countWrapping = true;
            var inner = FunctionFor(m);
            _countWrapping = false;
            _countInner[m] = inner;
            var w = Module.AddFunction("counted " + m, inner.Type);
            _functions[m] = w;
            _counted ??= NamedStatic("il2wasm.live", 4, 4);
            var e = new Emitter(w);
            // (IL2WASM_IL_WATCH=address: a free of that block traps, so its stack shows who)
            if (m.GetName() != "AllocObject") WatchEvent(e, 4);
            // (per type, by the type id in the header: an allocation's argument, a free's object before it goes; an id
            // past the table counts in its last slot. The tests' leak check reads it, il2wasm_live_types)
            _liveTypes ??= NamedStatic("il2wasm.live_types", 4 * LiveTypeSlots, 4);
            {
                int tid = e.AddLocal(ValType.I32);
                if (m.GetName() == "AllocObject") e.Get(1); else { e.Get(0); e.Load(WOp.I32Load, 4); }
                e.Set(tid);
                e.Get(tid); e.I32(LiveTypeSlots - 1); e.Get(tid); e.I32(LiveTypeSlots); e.Op(WOp.I32LtU); e.Op(WOp.Select);
                e.I32(2); e.Op(WOp.I32Shl); e.I32Addr(_liveTypes); e.Op(WOp.I32Add); e.Set(tid);
                // (threads: the counts are atomic, or the leak check reads what two threads' updates lost)
                if (ThreadBuild) { e.Get(tid); e.I32(m.GetName() == "AllocObject" ? 1 : -1); e.Load(WOp.I32AtomicRmwAdd); e.Op(WOp.Drop); }
                else { e.Get(tid); e.Get(tid); e.Load(WOp.I32Load); e.I32(m.GetName() == "AllocObject" ? 1 : -1); e.Op(WOp.I32Add); e.Store(WOp.I32Store); }
            }
            for (int i = 0; i < inner.Type.Params.Length; i++) e.Get(i);
            e.Call(inner);
            if (m.GetName() == "AllocObject") { int res = e.AddLocal(ValType.I32); e.Tee(res); e.Set(res); WatchEvent(e, 3, res); e.Get(res); }
            if (ThreadBuild) { e.I32Addr(_counted); e.I32(m.GetName() == "AllocObject" ? 1 : -1); e.Load(WOp.I32AtomicRmwAdd); e.Op(WOp.Drop); }
            else { e.I32Addr(_counted); e.I32Addr(_counted); e.Load(WOp.I32Load); e.I32(m.GetName() == "AllocObject" ? 1 : -1); e.Op(WOp.I32Add); e.Store(WOp.I32Store); }
            return w;
        }
        // a P/Invoke or an internal call: the runtime's method that serves it (or what .NET throws)
        if (m.GetTypicalMethodDefinition() is EcmaMethod nm && (nm.IsPInvoke || nm.IsInternalCall) && NativeFunction(m, nm) is { } native)
        {
            _functions[m] = native;
            return native;
        }
        f = Module.AddFunction(m.ToString(), Sig(m));
        SetFrame(f, m); // il-runtime: its frame in traces (DebugInfo.cs)
        _functions[m] = f;
        LateRequest(m);
        _queue.Enqueue((m, f));
        _why[m] = _compiling;
        if (_dispatchWhy.slot != null) _whyDispatch[m] = _dispatchWhy;
        else if (_compiling == null && s_reachFile) _whyGen[m] = GeneratedBy();
        return f;
    }

    // ------------------------------------------------------------------ the variant queue (docs/MEMORY-IR.md 4.4)

    readonly Dictionary<(MethodDesc, Il2Wasm.IL.Memory.Variant), WasmFunction> _variantFns = new();
    readonly Dictionary<WasmFunction, Il2Wasm.IL.Memory.Variant> _variantOf = new();

    /// <summary>A specialization variant of a method (an owned entry, a borrowed-return entry: Signatures.VariantsOf),
    /// the function a direct call whose plan chose it calls (MethodPlan.Callees). Made when first asked for, named by
    /// its stable suffix, with the entry's own signature, and queued as the methods are: CompileMethodCore lowers it
    /// from a fresh import of the method, planned for that entry.</summary>
    internal WasmFunction VariantFor(MethodDesc m, Il2Wasm.IL.Memory.Variant v)
    {
        if (v.Kind == Il2Wasm.IL.Memory.VariantKind.Entry) return FunctionFor(m);
        if (_variantFns.TryGetValue((m, v), out var f)) return f;
        // (only a method lowered from its own IL has variants: not an array's method, a delegate's Invoke, an import,
        // a P/Invoke, an internal call, the counted allocator)
        var typical = m.GetTypicalMethodDefinition() as EcmaMethod;
        if (m is ArrayMethod || typical == null || IsDelegateInvoke(m) && typical.IsRuntimeImplemented || typical.IsPInvoke || typical.IsInternalCall
            || typical.HasCustomAttribute("Il2Wasm.Runtime", "ImportAttribute"))
            throw new Il2Wasm.IL.Memory.PlanVerifyException($"{m} has no IL body of its own: it has no variant {v.Suffix}");
        if (Il2Wasm.IL.Memory.Pipeline.Verify && Solution != null && Solution.Covers(m) && !Il2Wasm.IL.Memory.Signatures.VariantsOf(Solution, m).Contains(v))
            throw new Il2Wasm.IL.Memory.PlanVerifyException($"{m}: the variant {v.Suffix} is not one Signatures.VariantsOf makes");
        if (_compiling == null || !Facts.IsDirectCallee(_compiling, m)) Facts.MarkIndirect(m);
        f = Module.AddFunction(m.ToString() + v.Suffix, Sig(m));
        SetFrame(f, m);
        _variantFns[(m, v)] = f;
        _variantOf[f] = v;
        LateRequest(m);
        _queue.Enqueue((m, f));
        if (!_why.ContainsKey(m)) _why[m] = _compiling;
        return f;
    }

    readonly Dictionary<MethodDesc, MethodDesc?> _whyStub = new();
    readonly Dictionary<MethodDesc, (MethodDesc slot, TypeDesc type)> _whyDispatch = new();
    (MethodDesc slot, TypeDesc type) _dispatchWhy;

    /// <summary>IL2WASM_IL_REACH=path: every method compiled with what first reached it (a caller, or a dispatch slot and
    /// the constructed type it was resolved for), and every constructed type with the method that first made it: the
    /// size report's first-caller chains (tools/il-reach.mjs reads it with IL2WASM_SIZES_FILE's sizes).</summary>
    void WriteReach(string path)
    {
        var lines = new List<string>();
        // (a method compiled only as a specialization variant has no entry function: its first variant names it)
        var variantName = new Dictionary<MethodDesc, string>();
        foreach (var ((vm, _), vf) in _variantFns) variantName.TryAdd(vm, vf.Name);
        string N(MethodDesc? c) => c == null ? "" : _functions.TryGetValue(c, out var cf) ? cf.Name : variantName.GetValueOrDefault(c, "nofn " + c);
        foreach (var (m, f) in _functions)
        {
            if (_whyDispatch.TryGetValue(m, out var d)) lines.Add($"M\t{f.Name}\tD\tdispatch {d.slot}\t{d.type}");
            else if (_whyGen.TryGetValue(m, out var g)) lines.Add($"M\t{f.Name}\tG\t\t{g}");
            else lines.Add($"M\t{f.Name}\tC\t{N(_why.GetValueOrDefault(m))}");
        }
        // (each variant is reached as its method is; a variant other than the first is reached by the first)
        foreach (var ((vm, _), vf) in _variantFns)
        {
            string first = variantName[vm];
            if (_functions.TryGetValue(vm, out var entry)) lines.Add($"M\t{vf.Name}\tC\t{entry.Name}");
            else if (vf.Name != first) lines.Add($"M\t{vf.Name}\tC\t{first}");
            else lines.Add($"M\t{vf.Name}\tC\t{N(_why.GetValueOrDefault(vm))}");
        }
        foreach (var (slot, f) in _stubs) lines.Add($"M\t{f.Name}\tC\t{N(_whyStub.GetValueOrDefault(slot))}");
        foreach (var (t, c) in _whyConstructed) lines.Add($"T\t{t}\t{N(c)}");
        // the data: field data by field, literals, the other blobs (type tables)
        foreach (var (fd, b) in _rva) lines.Add($"D\t{b.Bytes.Length}\tfield {fd}");
        lines.Add($"D\t{_literalOrder.Sum(s => 18 + 2 * s.Length)}\t{_literalOrder.Count} literals");
        lines.Add($"D\t{_blobs.Where(b => !_rva.ContainsValue(b)).Sum(b => b.Bytes.Length)}\tother blobs");
        // each literal (its bytes, who asked for it first, its text's start) and each other blob (who made it)
        for (int i = 0; i < _literalOrder.Count; i++)
            lines.Add($"L\t{18 + 2 * _literalOrder[i].Length}\t{_literalWhy.GetValueOrDefault(i)}\t{Clip(_literalOrder[i])}");
        foreach (var b in _blobs.Where(b => !_rva.ContainsValue(b))) lines.Add($"B\t{b.Bytes.Length}\t{b.Why}");
        System.IO.File.WriteAllLines(path, lines.Select(Il2Wasm.Wasm.WasmModule.EscapeLoneSurrogates), new System.Text.UTF8Encoding(false));
        static string Clip(string s) => (s.Length > 80 ? s[..80] : s).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }

    readonly Dictionary<MethodDesc, MethodDesc?> _why = new();
    MethodDesc? _compiling;
    internal static readonly bool s_reachFile = Environment.GetEnvironmentVariable("IL2WASM_IL_REACH") is { Length: > 0 };
    readonly Dictionary<MethodDesc, string> _whyGen = new();
    readonly Dictionary<int, string> _literalWhy = new();

    /// <summary>For IL2WASM_IL_REACH: the compiler's own methods that asked for a function or data no method's code
    /// reached (the generated code: runtime tables, static initializers, destroy functions), innermost first.</summary>
    internal static string GeneratedBy()
    {
        var names = new List<string>();
        foreach (var fr in new System.Diagnostics.StackTrace(2, false).GetFrames())
        {
            var mb = fr.GetMethod();
            if (mb == null || mb.Name is "FunctionFor" or "VariantFor" or "StringLiteral" or "DataBlob") continue;
            names.Add(mb.DeclaringType?.Name + "." + mb.Name);
            if (names.Count == 4) break;
        }
        return "gen " + string.Join(" < ", names);
    }

    /// <summary>For an error's message: the chain of methods whose code first reached this one.</summary>
    string WhyReached(MethodDesc m)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<MethodDesc>();
        for (var x = _why.GetValueOrDefault(m); x != null && seen.Add(x) && seen.Count < 25; x = _why.GetValueOrDefault(x)) sb.Append("\n    ").Append(x);
        return sb.ToString();
    }

    /// <summary>A method's code; outside it no method is being compiled (what is reached then is reached by the generated
    /// code, not by a call the constant propagation saw: ProgramFacts.MarkIndirect).</summary>
    void CompileMethod(MethodDesc m, WasmFunction f)
    {
        try { CompileMethodCore(m, f); }
        finally { _compiling = null; }
    }

    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2WASM_IL_WHY") is { Length: > 0 } why0 ? why0 : null;

    void CompileMethodCore(MethodDesc m, WasmFunction f)
    {
        _compiling = m;
        PhaseLog.Lowered++;
        // (IL2WASM_IL_WHY=name: for each method whose name contains it, the chain of methods that first reached it)
        if (s_why != null && m.ToString()!.Contains(s_why))
            Console.Error.WriteLine($"why {m}:{WhyReached(m)}");
        // (the body the reach phase imported; a method only lowering reaches is imported now: a late import. A variant
        // is imported afresh, as the inliner's callees are: the entry's body is the entry's; its facts are merged
        // again, which changes nothing, and stand even when no call uses the entry)
        bool isVariant = _variantOf.TryGetValue(f, out var variant);
        var u = isVariant ? ImportMethod(m) : _solver?.Take(m);
        if (u == null)
        {
            u = ImportMethod(m);
            _solver?.Late(u);
            _lateWhy[m] = _compiling;
            Needs.Method(m, _compiling);
            if (s_lateTrace) Console.Error.WriteLine($"mem: late {m} <- {(_why.GetValueOrDefault(m) is { } w ? w.ToString() : _whyDispatch.TryGetValue(m, out var d) ? "dispatch " + d.slot : "generated")}");
        }
        if (u.ErrorBeforeImport) u.Error!.Throw();
        var typical = m.GetTypicalMethodDefinition() as EcmaMethod;
        if (u.Il == null)
        {
            // (a delegate's BeginInvoke and EndInvoke are the runtime's, and .NET's throw PlatformNotSupportedException)
            if (m.OwningType.IsDelegate && m.Name.ToString() is "BeginInvoke" or "EndInvoke")
            {
                var pe = new Emitter(f);
                pe.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", "PlatformNotSupported")));
                pe.Op(WOp.Unreachable);
                return;
            }
            // (an internal call the runtime does not serve, or a member that needs a capability the module lacks (MissingCapability): what
            // .NET throws where the platform lacks a feature, catchable, instead of a trap that ends the program)
            if (typical is { IsInternalCall: true } || typical?.HasCustomAttribute("Il2Wasm.Runtime", "MissingCapabilityAttribute") == true)
            {
                Warn(DiagnosticIds.NeedsCapability, $"{m} needs a capability the module does not have: it throws PlatformNotSupportedException", m);
                var pe = new Emitter(f);
                pe.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", "PlatformNotSupported")));
                pe.Op(WOp.Unreachable);
                return;
            }
            // (any other member without a body, a method the runtime would implement: the same catchable exception, not a trap)
            Warn(DiagnosticIds.NoBody, $"{m} has no IL body: it throws PlatformNotSupportedException", m);
            var ne = new Emitter(f);
            ne.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", "PlatformNotSupported")));
            ne.Op(WOp.Unreachable);
            return;
        }
        if (typical?.IsAggressiveInlining == true) f.InlineHint = true;
        if (typical?.IsNoInlining == true) f.NoInline = true;
        // (an ILLink substitution: the stub is the body)
        if (Facts.Substitutions.Method(m) is { } stub)
        {
            if (isVariant) throw new Il2Wasm.IL.Memory.PlanVerifyException($"{m} is an ILLink substitution: it has no variant {variant.Suffix}");
            var se = new Emitter(f);
            if (stub.HasValue) { if (f.Type.Results[0] == ValType.I64) se.I64(stub.Value); else se.I32((int)stub.Value); }
            return;
        }
        try
        {
            // (this round's facts from the method's constant propagation, recorded where its import used to be)
            if (u.Summary != null) Facts.Merge(u.Summary);
            u.Error?.Throw();
            var body = u.TakeBody()!;
            Il2Wasm.IL.Ir.GuardedDevirt.Run(body, Solution); // (a call over a few classes: exact tests and direct calls, the dispatch the last case)
            Il2Wasm.IL.Ir.IfConversion.Run(body); // (a branch around a few number operations is a select; after the plugins read the branches)
            var plan = PlanMethod(m, body, variant);
            if (s_dump != null && m.ToString().Contains(s_dump)) Console.Error.WriteLine($"== {m}\n{body.Dump()}");
            new FunctionLowering(this, body, plan, f).Run();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidProgramException)
        {
            if (!Lenient) throw new InvalidOperationException($"{m}: {e.Message}\n  reached from: {WhyReached(m)}", e);
            Warn(DiagnosticIds.NotCompiled, "not compiled: " + e.Message);
            f.Body.Clear(); f.Locals.Clear(); new Emitter(f).Op(WOp.Unreachable);
        }
    }

    // ------------------------------------------------------------------ types

    internal int TypeId(TypeDesc t)
    {
        if (_typeIds.TryGetValue(t, out int id)) return id;
        id = _types.Count;
        _typeIds[t] = id;
        _types.Add(t);
        return id;
    }

    /// <summary>A type whose objects the program makes (dispatch and destroy cover these).</summary>
    internal void Constructed(TypeDesc t)
    {
        TypeId(t);
        Needs.Type(t, _compiling);
        if (_constructed.Add(t)) { _constructedOrder.Add(t); _whyConstructed[t] = _compiling; }
        // a value element's box is made by the runtime (Array.Copy, GetValue, Clone box an element of the array's type):
        // that box must be a constructed type too, or an unbox or a cast to the element type cannot find it
        if (t is ArrayType { ElementType.IsValueType: true } vt) Constructed(vt.ElementType);
    }

    readonly Dictionary<TypeDesc, MethodDesc?> _whyConstructed = new();
    /// <summary>The method being lowered when lowering imported a method late (the worklist ties the seed to it).</summary>
    internal readonly Dictionary<MethodDesc, MethodDesc?> _lateWhy = new();
    /// <summary>Every request of lowering that the IR's summaries do not show, with its requesters (Lower/Need.cs).</summary>
    internal readonly NeedLog Needs = new();
    internal MethodDesc? WhyConstructed(TypeDesc t) => _whyConstructed.GetValueOrDefault(t);

    // ------------------------------------------------------------------ dispatch

    internal WasmFunction DispatchFor(MethodDesc slot)
    {
        if (_stubs.TryGetValue(slot, out var f)) return f;
        // (a generic virtual method: a stub per instantiation called, every program method instantiated; each case the
        // override of the method's definition on the receiver's type, instantiated as called: NativeAOT's resolution)
        f = Module.AddFunction("dispatch " + slot, Sig(slot));
        _stubs[slot] = f;
        _whyStub[slot] = _compiling;
        return f;
    }

    readonly Dictionary<string, (WasmFunction F, MethodDesc Slot, HashSet<TypeDesc> Tested)> _guardFallbacks = new();
    /// <summary>The last case of a guarded devirtualization (Ir/GuardedDevirt.cs): the dispatch of the call. Where every constructed class that
    /// has an implementation of the slot is among the ones tested before it (known once the types are final: GenerateLate), the case can only
    /// be reached by null, and is the null check and a trap: nothing returns to the loop, whose values the engine then keeps in registers
    /// across it (a call that returns, in a loop, costs three times the loop in the engine's optimizing tier). Otherwise it is the stub.</summary>
    internal WasmFunction GuardFallback(MethodDesc slot, TypeDesc[] tested)
    {
        var key = slot + "|" + string.Join(",", tested.Select(t => t.ToString()).OrderBy(x => x, StringComparer.Ordinal));
        if (_guardFallbacks.TryGetValue(key, out var g)) { if (g.Slot != slot) Console.Error.WriteLine($"guard fallback key collision: {key}: {g.Slot} ({g.Slot.GetHashCode()}) and {slot}"); return g.F; }
        DispatchFor(slot);
        var f = Module.AddFunction("guard fallback " + slot, Sig(slot));
        _guardFallbacks[key] = (f, slot, tested.ToHashSet());
        return f;
    }

    internal static long ImplCalls, ImplHits, ImplNull;

    MethodDesc? Implementation(TypeDesc x, MethodDesc slot)
    {
        ImplCalls++;
        if (_impl.TryGetValue((x, slot), out var r)) { ImplHits++; return r; }
        r = ImplementationOn(_ctx, x, slot);
        if (r == null) ImplNull++;
        // (a type unrelated to the slot's owner is answered by CanCastTo alone: not kept, so that the cache grows with
        // the pairs that can dispatch, not with every constructed type times every slot)
        if (r != null || slot.HasInstantiation && !slot.IsGenericMethodDefinition) _impl[(x, slot)] = r;
        if (s_dispatchTrace) Console.Error.WriteLine($"dispatch {slot} on {x}: {r?.ToString() ?? "none"}");
        return r;
    }

    /// <summary>The implementation of a slot on objects of this exact type (also the static constructor interpreter's
    /// virtual calls, Preinit/Interp.cs: it must not hold a round's compiler).</summary>
    internal static MethodDesc? ImplementationOn(IlContext _ctx, TypeDesc x, MethodDesc slot)
    {
        if (slot.HasInstantiation && !slot.IsGenericMethodDefinition)
        {
            // a generic virtual method: the override of its definition (on the slot's instantiated type), then that
            // method instantiated with the call's method arguments
            var def = ImplementationOn(_ctx, x, slot.GetMethodDefinition());
            return def == null ? null : _ctx.GetInstantiatedMethod(def.GetMethodDefinition(), slot.Instantiation);
        }
        MethodDesc? impl = null;
        bool related = x.CanCastTo(slot.OwningType);
        if (x is ArrayType arr && related)
        {
            // an array: the generic collection interfaces through SZArrayHelper (with the interface's element type, so
            // IList<Base> on a Derived[] works), the rest through System.Array's own methods
            var owner = slot.OwningType;
            if (owner.IsInterface && owner.HasInstantiation && arr.IsSzArray)
            {
                var helper = _ctx.SystemModule.GetType("System"u8, "SZArrayHelper"u8, throwIfNotFound: false);
                var name = slot.GetName();
                var hm = helper?.GetMethods().FirstOrDefault(h => h.GetName() == name && h.Signature.Length == slot.Signature.Length + 1);
                if (hm != null) impl = _ctx.GetInstantiatedMethod(hm, new Instantiation(owner.Instantiation[0]));
            }
            else if (owner.IsInterface)
            {
                for (var c = x.BaseType; c != null && impl == null; c = c.BaseType) impl = c.ResolveInterfaceMethodToVirtualMethodOnType(slot);
                if (impl != null && impl.IsVirtual) impl = x.BaseType!.FindVirtualFunctionTargetMethodOnObjectType(impl) ?? impl;
            }
            else impl = x.BaseType!.FindVirtualFunctionTargetMethodOnObjectType(slot);
            if (impl != null && impl.IsAbstract) impl = null;
        }
        else if (related)
        {
            if (slot.OwningType.IsInterface)
            {
                // (the type or the nearest base that implements the interface; then the override on the type)
                for (var c = x; c != null && impl == null; c = c.BaseType) impl = c.ResolveInterfaceMethodToVirtualMethodOnType(slot) ?? c.ResolveVariantInterfaceMethodToVirtualMethodOnType(slot);
                if (impl == null)
                {
                    var res = _ctx.GetVirtualMethodAlgorithmForType(x).ResolveInterfaceMethodToDefaultImplementationOnType(slot, x, out var dim);
                    if (res == DefaultInterfaceMethodResolution.DefaultImplementation) impl = dim;
                }
                else if (impl.IsVirtual && !x.IsArray) impl = x.FindVirtualFunctionTargetMethodOnObjectType(impl) ?? impl;
            }
            else if (x.IsArray) impl = slot.OwningType.IsObject ? slot : null;
            else impl = x.FindVirtualFunctionTargetMethodOnObjectType(slot);
            if (impl != null && impl.IsAbstract) impl = null;
        }
        return impl;
    }

    static readonly bool s_dispatchTrace = Environment.GetEnvironmentVariable("IL2WASM_IL_DISPATCH") == "1";

    /// <summary>Every (constructed type, called slot) pair gets its implementation compiled; true when anything new was
    /// queued.</summary>
    bool ResolveDispatch()
    {
        bool any = false;
        // (each slot over the types constructed since it was last resolved; a type constructed meanwhile is seen by the
        // slots after it in this pass and by every slot in the next)
        foreach (var slot in _stubs.Keys.ToList())
        {
            int n = _constructedOrder.Count;
            foreach (var x in RelatedConstructed(slot.OwningType, _resolvedUpTo.GetValueOrDefault(slot), n))
            {
                if (Implementation(x, slot) is { } impl && !_functions.ContainsKey(impl)) { _compiling = null; _dispatchWhy = (slot, x); FunctionFor(impl); _dispatchWhy = default; any = true; }
            }
            // (the templates that serve this slot of an instance over reference arguments: the canonical slot's implementations)
            foreach (var (tmpl, cslot, _) in TemplateDispatch(slot))
                if (Implementation(tmpl, cslot) is { } timpl && !_functions.ContainsKey(timpl)) { _compiling = null; _dispatchWhy = (slot, tmpl); FunctionFor(timpl); _dispatchWhy = default; any = true; }
            _resolvedUpTo[slot] = n;
        }
        if (RequestFinalizers()) any = true;
        if (RequestGroupRuntime()) any = true;
        if (RequestActivation()) any = true;
        if (RequestDynTypes()) any = true;
        if (RequestDynamicCastables()) any = true;
        if (s_rcDiagOn && _rcDiag == null && Rt.RetainContentsIfMade != null) { _rcDiag = FunctionFor(CoreMethod("Il2Wasm.Runtime", "RcDiag", "Report")); any = true; }
        return any || _queue.Count > 0;
    }

    // ------------------------------------------------------------------ type tests

    /// <summary>(this) -> 1 when the receiver's exact type implements any of the slots by another method than the slot
    /// itself (Stream.HasOverriddenBeginEndRead); the body is made with the type tests.</summary>
    internal WasmFunction OverriddenFn(string key, MethodDesc[] slots)
    {
        if (_overridden.TryGetValue(key, out var f)) return f.Item1;
        var fn = Module.AddFunction("rt.overridden " + key, new FuncType([ValType.I32], [ValType.I32]));
        _overridden[key] = (fn, slots);
        return fn;
    }
    readonly Dictionary<string, (WasmFunction, MethodDesc[])> _overridden = new();

    internal WasmFunction IsInstFn(TypeDesc t)
    {
        if (_isinst.TryGetValue(t, out var f)) return f;
        f = Module.AddFunction("rt.isinst " + t, new FuncType([ValType.I32], [ValType.I32]));
        _isinst[t] = f;
        // (a type test against an instance a made instance may be: the instance is a type with an id, a name and arguments, so that the made instance's interfaces find it: DynTypes.Intern)
        if (CanonActive && t is MetadataType { HasInstantiation: true } && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any)) Reflectable(t);
        else if (CanonActive) TypeId(t);
        return f;
    }

    internal WasmFunction CastFn(TypeDesc t)
    {
        if (_cast.TryGetValue(t, out var f)) return f;
        f = Module.AddFunction("rt.cast " + t, new FuncType([ValType.I32], [ValType.I32]));
        _cast[t] = f;
        var e = new Emitter(f);
        e.Get(0); e.Op(WOp.I32Eqz); e.If(); e.I32(0); e.Op(WOp.Return); e.End();
        e.Get(0); e.Call(IsInstFn(t)); e.Op(WOp.I32Eqz);
        e.If(); e.Get(0); e.I32Addr(StringLiteral(TypeName(t))); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", "InvalidCast"))); e.Op(WOp.Unreachable); e.End();
        e.Get(0);
        return f;
    }

    /// <summary>The box checked for an unbox to t. exact: of t itself (a Nullable&lt;T&gt;'s unbox from a box, which the
    /// CLR allows only of T exactly); otherwise as UnboxableKind allows for an enum or a primitive.</summary>
    internal WasmFunction UnboxFn(TypeDesc t, bool exact = false)
    {
        bool loose = !exact && UnboxableKind(t) != null;
        var cache = loose ? _unbox : _unboxExact;
        if (cache.TryGetValue(t, out var f)) return f;
        f = Module.AddFunction((loose ? "rt.unbox " : "rt.unbox_exact ") + t, new FuncType([ValType.I32], [ValType.I32]));
        cache[t] = f;
        var e = new Emitter(f);
        e.Get(0); e.Call(Rt.NonNull); e.Call(loose ? UnboxTestFn(t) : IsInstFn(t)); e.Op(WOp.I32Eqz);
        e.If(); e.Get(0); e.I32Addr(StringLiteral(TypeName(t))); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", "InvalidCast"))); e.Op(WOp.Unreachable); e.End();
        e.Get(0);
        return f;
    }

    /// <summary>An enum's or a primitive's element type, which unbox compares (ECMA-335 III.4.33, as the CLR and
    /// NativeAOT read it: an enum's box unboxes as its underlying primitive, a primitive's box as an enum of it, and an
    /// enum's as another enum of the same underlying type; int and uint, bool and byte, char and ushort stay apart);
    /// null for any other type.</summary>
    static TypeFlags? UnboxableKind(TypeDesc t) => t.IsEnum ? t.UnderlyingType.Category : t.IsPrimitive ? t.Category : null;

    /// <summary>The unbox test of an enum or a primitive: the constructed boxes of the same element type (UnboxableKind).</summary>
    WasmFunction UnboxTestFn(TypeDesc t)
    {
        if (_unboxTest.TryGetValue(t, out var f)) return f;
        f = Module.AddFunction("rt.unboxtest " + t, new FuncType([ValType.I32], [ValType.I32]));
        _unboxTest[t] = f;
        return f;
    }
    readonly Dictionary<TypeDesc, WasmFunction> _unboxTest = new(), _unboxExact = new();

    // ------------------------------------------------------------------ statics and initializers

    /// <summary>A type's block of statics: 0 plain, 1 references, 2 thread-static plain, 3 thread-static references
    /// (one thread for now: a thread static is a static of its own block).</summary>
    IAddress StaticBlock(TypeDesc owner, int kind)
    {
        NoteStaticOwner(owner);
        if (!_staticBlockAt.TryGetValue((owner, kind), out int i))
        {
            var dt = (DefType)owner;
            int size = kind switch
            {
                0 => dt.NonGCStaticFieldSize.AsInt, 1 => dt.GCStaticFieldSize.AsInt,
                2 => dt.ThreadNonGcStaticFieldSize.AsInt, _ => dt.ThreadGcStaticFieldSize.AsInt,
            };
            int align = kind switch
            {
                0 => Math.Max(4, dt.NonGCStaticFieldAlignment.AsInt), 2 => Math.Max(8, dt.ThreadNonGcStaticFieldAlignment.AsInt), _ => 8,
            };
            i = _staticBlocks.Count;
            _staticBlockAt[(owner, kind)] = i;
            _staticBlocks.Add((owner, kind != 0, size, align));
            NotePreinitBlock(i, owner, kind);
        }
        int idx = i;
        return new LateAddr(() => _blockOffsets[idx]);
    }

    int[] _blockOffsets = [];

    internal IAddress StaticAddress(FieldDesc f)
    {
        if (f.IsLiteral) throw new NotSupportedException($"a load of the literal field {f}");
        // (a field with data in the image: "..."u8, array initializers: the data itself)
        if (f.HasRva) return FieldData(f);
        // (one address object per field: Wasm/StaticLoads.cs knows a slot by its object)
        if (_staticAddrs.TryGetValue(f, out var known)) return known;
        var block = StaticBlock(f.OwningType, (f.IsThreadStatic ? 2 : 0) + (f.HasGCStaticBase ? 1 : 0));
        int off = f.Offset.AsInt;
        return _staticAddrs[f] = new LateAddr(() => block.Address + off);
    }

    readonly Dictionary<FieldDesc, IAddress> _staticAddrs = new();
    static readonly bool s_noStaticHoist = Environment.GetEnvironmentVariable("IL2WASM_NO_STATIC_HOIST") == "1";
    static readonly bool s_staticHoistDebug = Environment.GetEnvironmentVariable("IL2WASM_STATIC_HOIST_DEBUG") == "1";

    /// <summary>A plain load of a reference static (FunctionLowering's LdSFld): the function may read the slot once
    /// before a loop (Wasm/StaticLoads.cs, the back end's pass the old front end fed through Driver.ResolveStaticLoads)
    /// when nothing but the field's own type's static constructor ever stores it or takes its address
    /// (ProgramSolution.WrittenOnlyByOwnCctor), the function is not that constructor, and the program starts no thread.
    /// The pass leaves a loop that refers to the type's initialization flag, so the constructor has run (or is running
    /// further up the stack, storing nothing while the loop runs) before the loop. IL2WASM_NO_STATIC_HOIST=1: off.</summary>
    internal void NoteStableStatic(WasmFunction fn, MethodDesc m, FieldDesc f, IAddress slot)
    {
        if (s_noStaticHoist || Solution is not { } sol || f.IsThreadStatic || f.HasRva || sol.Threaded) return;
        if (fn.StableStatics != null && fn.StableStatics.ContainsKey(slot)) return;
        bool ok = !(m.IsStaticConstructor && m.OwningType.GetTypeDefinition() == f.OwningType.GetTypeDefinition()) && sol.WrittenOnlyByOwnCctor(f);
        if (s_staticHoistDebug) Console.Error.WriteLine($"static hoist {m} {f}: {(ok ? "yes" : "no")}");
        if (!ok) return;
        // (a preinitialized type has no flag: its constructor ran at compile time)
        (fn.StableStatics ??= new(ReferenceEqualityComparer.Instance))[slot] = f.OwningType.GetStaticConstructor() != null && Preinit(f.OwningType) == null ? InitFlag(f.OwningType) : null;
    }

    readonly Dictionary<string, IAddress> _named = new();
    readonly Dictionary<string, int> _namedAt = new();

    /// <summary>A zeroed static block of the runtime's own, by name.</summary>
    internal IAddress NamedStatic(string name, int size, int align)
    {
        if (_named.TryGetValue(name, out var a)) return a;
        int i = _staticBlocks.Count;
        _staticBlocks.Add((null!, false, size, align));
        a = new LateAddr(() => _blockOffsets[i]);
        _named[name] = a;
        _namedAt[name] = i;
        return a;
    }

    IAddress InitFlag(TypeDesc t)
    {
        if (_initFlags.TryGetValue(t, out var a)) return a;
        int i = _staticBlocks.Count;
        _staticBlocks.Add((t, false, 4, 4));
        a = new LateAddr(() => _blockOffsets[i]);
        _initFlags[t] = a;
        return a;
    }


    // ------------------------------------------------------------------ literals

    internal IAddress StringLiteral(string s)
    {
        if (_literals.TryGetValue(s, out var l)) return l.addr;
        int i = _literalOrder.Count;
        _literalOrder.Add(s);
        if (s_reachFile) _literalWhy[i] = _compiling?.ToString() ?? GeneratedBy();
        var a = new LateAddr(() => _literalOffsets[i]);
        _literals[s] = (a, i);
        return a;
    }

    int[] _literalOffsets = [];

    internal static string TypeName(TypeDesc t)
    {
        switch (t)
        {
            case ArrayType a: return TypeName(a.ElementType) + (a.IsSzArray ? "[]" : "[" + new string(',', a.Rank - 1) + "]");
            case PointerType p: return TypeName(p.ParameterType) + "*";
            case ByRefType r: return TypeName(r.ParameterType) + "&";
            case MetadataType m:
            {
                var def = (MetadataType)m.GetTypeDefinition();
                // (a nested type's name has its containing types' names without arguments, the arguments last, as
                // .NET's "X`1+In[System.Int32]": a nested type of a generic type has the containing type's parameters)
                var name = DefinitionName(def);
                if (m.HasInstantiation) name += "[" + string.Join(",", Enumerable.Range(0, m.Instantiation.Length).Select(i => TypeName(m.Instantiation[i]))) + "]";
                return name;
            }
            default: return t.ToString()!;
        }
        static string DefinitionName(MetadataType def) => def.ContainingType is MetadataType ct
            ? DefinitionName((MetadataType)ct.GetTypeDefinition()) + "+" + def.GetName()
            : (def.GetNamespace().Length > 0 ? def.GetNamespace() + "." : "") + def.GetName();
    }

    // ------------------------------------------------------------------ intrinsics

    internal bool TryIntrinsic(Emitter e, MethodDesc m, Node n, FunctionLowering fl)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return false;
        if (!em.HasCustomAttribute("Il2Wasm.Runtime", "IntrinsicAttribute")) return TryUpstreamIntrinsic(e, m, n, fl);
        var key = ((MetadataType)m.OwningType).GetName() + "." + m.GetName();
        fl.PushArgs(n);
        if (key.StartsWith("TypeInfo.") && TryTypeInfo(e, key[9..])) { fl.SetResult(n); return true; }
        bool shifted = false;
        ShiftIntrinsic(key, e, n, fl, ref shifted); // (shift 3's lock elision: Rt.LocalLock, Lower/MonitorElision.cs)
        if (shifted) return true;
        switch (key)
        {
            // (reflection's tables, empty for now: no assembly, resource, name or instance records are kept yet; a
            // type has no reflection record and no generic parameter is a type with an id)
            // (the assemblies and their kept attributes, the manifest resources: Assemblies.cs)
            case "TypeInfo.AssemblyNames": _assembliesWanted = true; e.I32Addr(new LateAddr(() => _assemblyTable!.Address)); fl.SetResult(n); return true;
            case "TypeInfo.ManifestResources": _assembliesWanted = true; _resourcesWanted = true; e.I32Addr(new LateAddr(() => _resourceTable!.Address)); fl.SetResult(n); return true;
            case "TypeInfo.FieldPlans":
                if (!_fieldPlansWanted)
                {
                    // (the value types boxed so far; later ones are planned as they are boxed: Boxed)
                    _fieldPlansWanted = true;
                    foreach (var c in _boxedValues.ToList()) PlanOf(c);
                }
                e.I32Addr(new LateAddr(() => _fieldPlans!.Address)); fl.SetResult(n); return true;
            case "TypeInfo.ResourceInit": e.Call(ResourceInitFn); return true;
            case "TypeInfo.ResourceUnpack": e.Call(ResourceUnpackFn); return true;
            case "TypeInfo.Invoke":
            {
                // (thunk + 1, target, args): the thunk's call through the table
                int a2 = e.AddLocal(ValType.I32), a1 = e.AddLocal(ValType.I32), fi = e.AddLocal(ValType.I32);
                e.Set(a2); e.Set(a1); e.Set(fi);
                e.Get(a1); e.Get(a2); e.Get(fi); e.I32(1); e.Op(WOp.I32Sub);
                e.Emit(WOp.CallIndirect, 0, 0, ThunkType);
                fl.SetResult(n); return true;
            }
            case "TypeInfo.Instances": e.I32Addr(InstancesTable); fl.SetResult(n); return true;
            case "TypeInfo.AttributeData": e.I32Addr(AttributeDataTable); fl.SetResult(n); return true;
            case "TypeInfo.NameTable": e.I32Addr(NameTableBlob); fl.SetResult(n); return true;
            case "TypeInfo.ProgramTypes": e.I32Addr(ProgramTypesBlob); fl.SetResult(n); return true;
            case "TypeInfo.GenericConstraints": e.Op(WOp.Drop); e.I32Addr(EmptyTable); fl.SetResult(n); return true;
        }
        // (the cycle groups' intrinsics, when some type is cycle-capable: Lower/Groups.cs)
        if (TryGroupIntrinsic(e, key)) { fl.SetResult(n); return true; }
        // (the threaded build's thread intrinsics: Lower/Threads.cs)
        if (TryThreadIntrinsic(e, key)) { fl.SetResult(n); return true; }
        switch (key)
        {
            // (x is raised to max(x, -inf), the same value: a square root whose input is a value of its own is not made to wait for the register's last writer, which the engine's sqrtsd merges into, a chain from one iteration of a loop to the next: nbody 2.8 ms to 1.8; IL2WASM_NO_SQRT_BREAK=1: plain)
            case "Rt.Sqrt": if (!s_noSqrtBreak) { e.F64(double.NegativeInfinity); e.Op(WOp.F64Max); } e.Op(WOp.F64Sqrt); break;
            case "Rt.Floor": e.Op(WOp.F64Floor); break;
            case "Rt.Ceiling": e.Op(WOp.F64Ceil); break;
            case "Rt.Truncate": e.Op(WOp.F64Trunc); break;
            case "Rt.RoundEven": e.Op(WOp.F64Nearest); break;
            case "Rt.Abs": e.Op(WOp.F64Abs); break;
            case "Rt.Min": e.Op(WOp.F64Min); break;
            case "Rt.Max": e.Op(WOp.F64Max); break;
            case "Rt.CopySign": e.Call(Rt.CanonF64); e.Op(WOp.F64Copysign); break;
            case "Rt.SqrtF": if (!s_noSqrtBreak) { e.F32(float.NegativeInfinity); e.Op(WOp.F32Max); } e.Op(WOp.F32Sqrt); break;
            case "Rt.FloorF": e.Op(WOp.F32Floor); break;
            case "Rt.CeilingF": e.Op(WOp.F32Ceil); break;
            case "Rt.TruncateF": e.Op(WOp.F32Trunc); break;
            case "Rt.RoundEvenF": e.Op(WOp.F32Nearest); break;
            case "Rt.AbsF": e.Op(WOp.F32Abs); break;
            case "Rt.MinF": e.Op(WOp.F32Min); break;
            case "Rt.MaxF": e.Op(WOp.F32Max); break;
            case "Rt.F64Bits": e.Op(WOp.I64ReinterpretF64); break;
            case "Rt.F64FromBits": e.Op(WOp.F64ReinterpretI64); break;
            case "Rt.F32Bits": e.Op(WOp.I32ReinterpretF32); break;
            case "Rt.F32FromBits": e.Op(WOp.F32ReinterpretI32); break;
            case "Rt.I64Clz": e.Op(WOp.I64Clz); break;
            case "Rt.I64Ctz": e.Op(WOp.I64Ctz); break;
            case "Rt.I64Popcnt": e.Op(WOp.I64Popcnt); break;
            case "Rt.I32Rotl": e.Op(WOp.I32Rotl); break;
            case "Rt.I32Rotr": e.Op(WOp.I32Rotr); break;
            case "Rt.I64Rotl": e.Op(WOp.I64Rotl); break;
            case "Rt.I64Rotr": e.Op(WOp.I64Rotr); break;
            case "Rt.Retain": e.Call(fl.InPartProtocol ? RetainPlain : Rt.Retain); e.Op(WOp.Drop); break;
            case "Rt.Release": e.Call(fl.InPartProtocol ? ReleasePlain : Rt.Release); break;
            case "Rt.RetainContents": e.Call(Rt.RetainContents); break;
            case "Rt.IsInstanceOf": e.Call(IsInstFn(m.Instantiation[0])); e.I32(0); e.Op(WOp.I32Ne); break;
            case "Rt.BoxDataOffset": e.I32(IlContext.ObjectHeader); break;
            case "Rt.NullRef": e.I32(0); break;
            case "Rt.Share": e.Op(WOp.Drop); break; // (one thread: nothing is shared)
            case "Rt.Rethrow": e.Call(Rt.Retain); e.Emit(WOp.Throw, 0, 0, ExceptionTag); break;
            // (the note of a throw in a hidden method, taken: FrameMethods.cs)
            case "Rt.TakeThrowSite" when Ir.Constants.Frames: e.GGet(ThrowSiteGlobal); e.I32(0); e.GSet(ThrowSiteGlobal); break;
            case "Rt.FrameMethods" when Ir.Constants.Frames: e.I32Addr(FrameMethodsTable); break;
            case "Rt.ThrowSites" when Ir.Constants.Frames: e.I32Addr(ThrowSitesTable); break;
            case "Rt.TlsBase": case "Rt.TlsSize": case "Rt.TakeThrowSite": case "Rt.FirstChanceWanted": case "Rt.FramesWanted": case "Rt.WeakAny": case "Rt.DeadlockDump":
                e.I32(0); break;
            case "Rt.FusedDrop": e.I32(0); break; // (S2: a group's members are let go in the three passes, Lower/Groups.cs)
            // (a delegate's Target: the object it holds; lambdas' singletons are .NET's targets too, as the IL has them)
            case "Delegate.TargetOf": { int t = e.AddLocal(ValType.I32); e.Set(t); e.Op(WOp.Drop); e.Get(t); e.Call(Rt.Retain); break; }
            case "Rt.DelegateMethodEntry": _delegateMethodUsed = true; e.Call(DelegateMethodFn); break;
            // (decided by the instantiation: the string is a literal naming a generic definition in CoreLib)
            case "Generics.IsNullable": e.I32(m.Instantiation[0].IsNullable ? 1 : 0); break;
            case "Generics.IsEnum": e.I32(m.Instantiation[0].IsEnum ? 1 : 0); break;
            case "Generics.Implements":
            {
                e.Op(WOp.Drop);
                var gi = GenericDefinition(n.A[0]);
                var t = m.Instantiation[0];
                e.I32(t.CanCastTo(gi.MakeInstantiatedType(t)) ? 1 : 0);
                break;
            }
            case "Generics.New": case "Generics.NewOfNullableArg":
            {
                e.Op(WOp.Drop);
                var gd = GenericDefinition(n.A[0]);
                var args = Enumerable.Range(0, m.Instantiation.Length).Select(i => m.Instantiation[i]).ToArray();
                // (an instantiation the code's own test rules out, IsNullable<T>, is never reached)
                if (key == "Generics.NewOfNullableArg")
                {
                    if (!args[0].IsNullable) { e.Op(WOp.Unreachable); break; }
                    args = [args[0].Instantiation[0]];
                }
                var t = (DefType)gd.MakeInstantiatedType(args);
                if (t.GetDefaultConstructor() is not { } ctor) { e.Op(WOp.Unreachable); break; }
                Constructed(t);
                int o = e.AddLocal(ValType.I32);
                e.I32(IlContext.InstanceSize(t)); e.Tid(TypeId(t)); e.Call(Rt.AllocObject); e.Set(o);
                e.Get(o); e.Call(FunctionFor(ctor));
                e.Get(o);
                break;
            }
            case "Rt.PlaceLockWord":
                // (the lock word of a place: (addr >> 2 & 63) * 64 in a table of 64 words, each on a line of its own)
                e.I32(2); e.Op(WOp.I32ShrU); e.I32(63); e.Op(WOp.I32And); e.I32(6); e.Op(WOp.I32Shl);
                e.I32Addr(NamedStatic("rt.ref.locks", 64 * 64, 64)); e.Op(WOp.I32Add);
                break;
            // (no groups yet: a store through an address is a plain one)
            case "Rt.LinkAt": e.Op(WOp.Drop); break;
            case "Rt.UnlinkAt": e.Op(WOp.Drop); e.Call(Rt.Release); break;
            case "Rt.ArenaIsSlot": e.Op(WOp.Drop); e.Op(WOp.Drop); e.I32(0); break;
            // (no type is cycle-capable yet: no object is ever a group's member, and these are never reached at run time)
            case "Rt.ArenaClearObject": case "Rt.ArenaFinalizeObject": case "Rt.ArenaFreeObject": case "Rt.ArenaVisitObject": e.Op(WOp.Drop); break;
            case "Rt.ArenaFinType": case "Rt.ArenaSlots": e.Op(WOp.Drop); e.I32(0); break;
            case "Rt.ThrowSites": case "Rt.FrameMethods": e.I32(0); break;
            case "Rt.ArrayGrow": e.Op(WOp.Drop); e.Op(WOp.Drop); e.Op(WOp.Drop); e.Op(WOp.Drop); e.I32(0); break;
            case "Rt.ReleaseThreadStatics": case "Rt.RefLock": case "Rt.RefUnlock": break;
            case "Rt.FinSwap": e.Call(FinSwapFn); break; // (FinalizerThread: Finalizers.cs)
            case "Rt.WeakDying": case "Rt.MemStatsRecord": e.Op(WOp.Drop); if (n.HasValue) e.I32(0); break;
            case var sw when IsSwitch(sw, out int value): e.I32(value); break;
            case "Rt.SccOf": case "Rt.GroupLocalType": e.Op(WOp.Drop); e.I32(0); break; // (no type is cycle-capable yet: no groups)
            case "Rt.PartUOff": if (Parts) e.Call(PartUOffFn); else { e.Op(WOp.Drop); e.I32(0); } break;
            case "Rt.PartListInfo": if (Parts) e.Call(PartListInfoFn); else { e.Op(WOp.Drop); e.I32(0); } break;
            case "Rt.MemStatsHash": e.Op(WOp.Drop); break;
            case "Rt.ArrayMoveMode": e.I32(0); break;
            case "Rt.MarkConstructed": Constructed(m.Instantiation[0]); e.Tid(TypeId(m.Instantiation[0])); break;
            // (the delegate thunks: DelegateThunks.cs, the dispatch written once the types are final)
            case "Rt.ObjectArrayDelegate": _objectArrayUsed = true; e.Call(ObjectArrayDelegateFn); break;
            case "Rt.DelegateArity": _dynamicUsed = true; e.Call(DelegateArityFn); break;
            case "Rt.DynamicInvokeRaw": _dynamicUsed = true; e.Call(DynamicInvokeFn); break;
            case "Rt.DynamicArguments": _dynamicUsed = true; e.Call(DynamicArgumentsFn); break;
            case "Rt.ArrayRankAt": case "Il2WasmArrays.RankOf": e.Call(ArrayFn("rank")); break;
            case "Rt.ArrayElementSizeAt": case "Il2WasmArrays.ElementSize": e.Call(ArrayFn("elem_size")); break;
            case "Il2WasmArrays.HasCountedElements": e.Call(ArrayFn("counted")); break;
            case "Il2WasmArrays.CopyElements": e.Call(ArrayFn("copy")); break;
            case "Il2WasmArrays.ClearElements": e.Call(ArrayFn("clear")); break;
            case "Il2WasmArrays.BoxesElements": _boxesElements = true; break;
            case "TextScan.Eq16":
            {
                int v = e.AddLocal(ValType.I32);
                e.Set(v); e.Emit(WOp.V128Load); e.Get(v); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8Eq); e.Op(WOp.I16x8Bitmask);
                break;
            }
            case "TextScan.Upper16": case "TextScan.Lower16":
            {
                // eight chars: the lanes above 127 of src as a mask; when there are none, the ASCII letters' case
                // changed (x -/+ 32 where x - base <u 26) into dst (with one, nothing is written: the scalar loop
                // stops at that char, and .NET writes nothing past it)
                bool up = key == "TextScan.Upper16";
                int d = e.AddLocal(ValType.I32), s = e.AddLocal(ValType.I32), mk = e.AddLocal(ValType.I32);
                e.Set(d); e.Set(s);
                e.Get(s); e.Emit(WOp.V128Load); e.I32(127); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8GtU); e.Op(WOp.I16x8Bitmask); e.Set(mk);
                e.Get(mk); e.Op(WOp.I32Eqz);
                e.If();
                e.Get(d);
                e.Get(s); e.Emit(WOp.V128Load);
                e.Get(s); e.Emit(WOp.V128Load); e.I32(up ? 'a' : 'A'); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8Sub);
                e.I32(26); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8LtU); e.I32(32); e.Op(WOp.I16x8Splat); e.Op(WOp.V128And);
                e.Op(up ? WOp.I16x8Sub : WOp.I16x8Add);
                e.Emit(WOp.V128Store);
                e.End();
                e.Get(mk);
                break;
            }
            case "TextScan.Eq16Any3":
            {
                int c = e.AddLocal(ValType.I32), b = e.AddLocal(ValType.I32), a = e.AddLocal(ValType.I32), ad = e.AddLocal(ValType.I32);
                e.Set(c); e.Set(b); e.Set(a); e.Set(ad);
                e.Get(ad); e.Emit(WOp.V128Load); e.Get(a); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8Eq);
                e.Get(ad); e.Emit(WOp.V128Load); e.Get(b); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8Eq); e.Op(WOp.V128Or);
                e.Get(ad); e.Emit(WOp.V128Load); e.Get(c); e.Op(WOp.I16x8Splat); e.Op(WOp.I16x8Eq); e.Op(WOp.V128Or);
                e.Op(WOp.I16x8Bitmask);
                break;
            }
            case "Mem.LoadI32": e.Load(WOp.I32Load); break;
            case "Mem.LoadU8": e.Load(WOp.I32Load8U); break;
            case "Mem.LoadI8": e.Load(WOp.I32Load8S); break;
            case "Mem.LoadU16": e.Load(WOp.I32Load16U); break;
            case "Mem.LoadI16": e.Load(WOp.I32Load16S); break;
            case "Mem.LoadI64": e.Load(WOp.I64Load); break;
            case "Mem.LoadF32": e.Load(WOp.F32Load); break;
            case "Mem.LoadF64": e.Load(WOp.F64Load); break;
            case "Mem.StoreI32": e.Store(WOp.I32Store); break;
            case "Mem.StoreU8": e.Store(WOp.I32Store8); break;
            case "Mem.StoreU16": e.Store(WOp.I32Store16); break;
            case "Mem.StoreI64": e.Store(WOp.I64Store); break;
            case "Mem.StoreF32": e.Store(WOp.F32Store); break;
            case "Mem.StoreF64": e.Store(WOp.F64Store); break;
            case "Mem.Copy": e.Emit(WOp.MemoryCopy); break;
            case "Mem.Fill": e.Emit(WOp.MemoryFill); break;
            case "Mem.Size": e.Emit(WOp.MemorySize); break;
            case "Mem.Grow": e.Emit(WOp.MemoryGrow); break;
            case "Rt.AddressOf": break;
            case "Rt.Take": if (m.Instantiation[0] is { IsValueType: false, IsInterface: false, IsObject: false } tk && tk is not MetadataType { IsAbstract: true }) Constructed(tk); break;
            case "Rt.Borrow": e.Call(fl.InPartProtocol ? RetainPlain : Rt.Retain); break;
            case "Rt.TypeId": e.Call(Rt.NonNull); if (CanonActive) e.Call(ExactTidFn); else e.Load(WOp.I32Load, 4); break;
            case "DynTypes.Info": e.I32Addr(CanonInfoTable); break;
            case "DynTypes.RunCctor": e.Call(RunCctorFn); break;
            case "DynTypes.SetCtx": e.GSet(CanonCtxGlobal()); break;
            case "DynTypes.InitEnter":
                if (ThreadBuild) e.Call(CctorEnterFn);
                else
                {
                    int f = e.AddLocal(ValType.I32);
                    e.Set(f); e.Get(f); e.Load(WOp.I32Load); e.Op(WOp.I32Eqz);
                    e.If(ValType.I32); e.Get(f); e.I32(-1); e.Store(WOp.I32Store); e.I32(1); e.Else(); e.I32(0); e.End();
                }
                break;
            case "DynTypes.InitExit": if (ThreadBuild) e.Call(CctorExitFn); else e.Op(WOp.Drop); break;
            case "DynTypes.InitFail":
            {
                int f = e.AddLocal(ValType.I32);
                e.Set(f); e.Get(f); e.I32(-2); e.Store(ThreadBuild ? WOp.I32AtomicStore : WOp.I32Store);
                if (ThreadBuild) { e.Get(f); e.I32(-1); e.Load(WOp.MemoryAtomicNotify); e.Op(WOp.Drop); }
                break;
            }
            case "DynTypes.ProgramStatics": e.Call(ProgramStaticsFn); break;
            case "DynTypes.ReleaseDynBlock": e.Call(ReleaseDynBlockFn); break;
            case "DynTypes.ProgramThreadStatics": e.Call(ProgramThreadStaticsFn); break;
            case "DynTypes.ExactTypeId": e.Call(Rt.NonNull); e.Call(ExactTidFn); break;
            case "Rt.TypeIdOf": Reflectable(m.Instantiation[0]); e.Tid(TypeId(m.Instantiation[0])); break;
            case "Rt.HeapBase": e.I32Addr(new LateAddr(() => _heapBase)); break;
            case "Rt.StaticsEnd": e.I32Addr(new LateAddr(() => _staticsEnd)); break;
            case "Rt.Unreachable": e.Op(WOp.Unreachable); break;
            case "Mem.RefI32": break;
            case "Rt.I32Clz": e.Op(WOp.I32Clz); break;
            case "Rt.I32Ctz": e.Op(WOp.I32Ctz); break;
            case "Rt.I32Popcnt": e.Op(WOp.I32Popcnt); break;
            case "Rt.IsReference": e.I32(Kinds.Of(m.Instantiation[0]) == VK.Ref ? 1 : 0); break;
            case "Rt.ContainsReferences": e.I32(Kinds.Counted(m.Instantiation[0]) ? 1 : 0); break;
            case "Rt.SizeOf": e.I32(Kinds.Of(m.Instantiation[0]) == VK.Struct ? ((DefType)m.Instantiation[0]).InstanceFieldSize.AsInt : Kinds.SizeOf(m.Instantiation[0])); break;
            case "Rt.ReleaseElements": e.Call(Rt.Range(m.Instantiation[0], false)); break;
            case "Rt.RetainElements": e.Call(Rt.Range(m.Instantiation[0], true)); break;
            // (the program as compiled here: one thread, no groups, the allocator's narrow size steps; the runtime's
            // switches at their defaults)
            case "Rt.MemStatsOn": e.I32(Ir.Constants.MemStats ? 1 : 0); break;
            case "Rt.CanonOn": e.I32(IlContext.CanonEnabled ? 1 : 0); break;
            case "Rt.ThreadMode": case "Rt.ShareCheck": case "Rt.WideSizes": case "Rt.RuntimeLockHeld": case "Rt.StateWanted": e.I32(0); break;
            case "Rt.Checked": e.I32(Checked ? 1 : 0); break; // il-runtime: the checked build (Checks.cs)
            case "Rt.SingleThreaded": case "Rt.RipePages": case "Rt.HoldPages": e.I32(1); break;
            case "Rt.ThreadId": e.I32(1); break;
            case "Rt.StateSafePoint": case "Rt.StateWorkerEnter": case "Rt.StateWorkerExit": case "Rt.BulkEnter": case "Rt.BulkExit": case "Rt.HoldEpoch": case "Rt.ReleaseEpoch": case "Rt.RuntimeLock": case "Rt.RuntimeUnlock": case "Rt.MemStatsGrow": break;
            case "Rt.PartWeak": e.Op(WOp.Drop); break;
            // (no groups: a dependent is a plain counted reference, Runtime.cs's dependents)
            case "Rt.LinkDependent": e.Op(WOp.Drop); e.Op(WOp.Drop); break;
            case "Rt.UnlinkDependent": e.Op(WOp.Drop); e.Op(WOp.Drop); e.Call(Rt.Release); break;
            case "Rt.MoveRefs": e.Op(WOp.Drop); e.Op(WOp.Drop); e.Op(WOp.Drop); e.I32(0); break;
            case "Rt.MoveStructs":
                if (LinksLeaves(m.Instantiation[0])) e.Call(MoveStructsFn(m.Instantiation[0]));
                else { e.Op(WOp.Drop); e.Op(WOp.Drop); e.Op(WOp.Drop); e.I32(0); }
                break;
            // (the shared memory's atomic instructions: right with one thread, and with more)
            // (a location no other thread can reach, Memory/Threads.cs, 6.6: the plain operation; lock elision is this)
            case "Atomic.Load32" when fl.UnsharedLocation(n): e.Load(WOp.I32Load); break;
            case "Atomic.Store32" when fl.UnsharedLocation(n): e.Store(WOp.I32Store); break;
            case "Atomic.Add32" when fl.UnsharedLocation(n): e.Call(Rt.PlainRmw(false)); break;
            case "Atomic.Exchange32" when fl.UnsharedLocation(n): e.Call(Rt.PlainXchg()); break;
            case "Atomic.CompareExchange32" when fl.UnsharedLocation(n): e.Call(Rt.PlainRmw(true)); break;
            case "Atomic.Load32": e.Load(WOp.I32AtomicLoad); break;
            case "Atomic.Store32": e.Store(WOp.I32AtomicStore); break;
            case "Atomic.Add32": case "Atomic.CountAdd32": e.Load(WOp.I32AtomicRmwAdd); break;
            case "Atomic.Exchange32": e.Load(WOp.I32AtomicRmwXchg); break;
            case "Atomic.CompareExchange32": case "Atomic.CountCompareExchange32": e.Load(WOp.I32AtomicRmwCmpxchg); break;
            case "Atomic.Load64": e.Load(WOp.I64AtomicLoad); break;
            case "Atomic.Store64": e.Store(WOp.I64AtomicStore); break;
            case "Atomic.Add64": e.Load(WOp.I64AtomicRmwAdd); break;
            case "Atomic.Exchange64": e.Load(WOp.I64AtomicRmwXchg); break;
            case "Atomic.CompareExchange64": e.Load(WOp.I64AtomicRmwCmpxchg); break;
            case "Atomic.Fence": e.Emit(WOp.AtomicFence); break;
            case "Atomic.Wait32": e.Op(WOp.Drop); e.Op(WOp.Drop); e.Op(WOp.Drop); e.I32(2); break; // ("timed out": no other thread can change it)
            case "Atomic.Notify": e.Op(WOp.Drop); e.Op(WOp.Drop); e.I32(0); break;
            case "Rt.TypeName":
                e.Call(Rt.NonNull); e.Load(WOp.I32Load, 4);
                _nameTable ??= StaticNameTable();
                e.I32(2); e.Op(WOp.I32Shl); e.I32Addr(_nameTable); e.Op(WOp.I32Add); e.Load(WOp.I32Load);
                break;
            case "Rt.TypeNameById":
                _nameTable ??= StaticNameTable();
                e.I32(2); e.Op(WOp.I32Shl); e.I32Addr(_nameTable); e.Op(WOp.I32Add); e.Load(WOp.I32Load);
                break;
            default:
                if (!Lenient) throw new NotSupportedException($"the intrinsic {key}");
                Warn(DiagnosticIds.MissingIntrinsic, "missing intrinsic " + key);
                e.Op(WOp.Unreachable);
                return true;
        }
        fl.SetResult(n);
        return true;
    }

    IAddress StaticNameTable() => new LateAddr(() => _nameTableAt);
    int _nameTableAt;

    // ------------------------------------------------------------------ the generated whole-program parts

    WasmFunction? _mainExport;

    /// <summary>The main export: the entry, with an exception that escapes it reported to the host.</summary>
    void MainExport(WasmFunction main, MethodDesc entry)
    {
        // main: the entry, with an exception that escapes it reported to the host
        // (it returns the exit code, as .NET's process gets it: an int Main's result, otherwise Environment.ExitCode;
        // Main(string[]) gets the command line after the program's name, never null)
        var mf = Module.AddFunction("main", new FuncType([], [ValType.I32]));
        mf.Exports.Add("main");
        _mainExport = mf;
        var e = new Emitter(mf);
        int argv = -1;
        if (entry.Signature.Length == 1 && TryCoreMethod("Il2Wasm.Runtime", "CommandLine", "MainArgs") is { } mainArgs)
        { argv = e.AddLocal(ValType.I32); e.Call(FunctionFor(mainArgs)); e.Set(argv); }
        var caught = e.Block(ValType.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        if (entry.Signature.Length == 1) { if (argv >= 0) e.Get(argv); else e.I32(0); }
        e.Call(main);
        bool intMain = !entry.Signature.ReturnType.IsVoid;
        // (the caller lends the arguments: generated code never hands a count over; released once Main returns)
        if (argv >= 0) { e.Get(argv); e.Call(Rt.Release); }
        if (!intMain) { if (TryCoreMethod("System", "Environment", "get_ExitCode") is { } exitCode) e.Call(FunctionFor(exitCode)); else e.I32(0); }
        e.Op(WOp.Return);
        e.End();
        e.Op(WOp.Unreachable);
        e.End();
        // (the exception is released once reported: the program has ended)
        int ex = e.AddLocal(ValType.I32);
        e.Set(ex);
        if (TryCoreMethod("Il2Wasm.Runtime", "Rt", "ReportUnhandled") is { } report) { e.Get(ex); e.Call(FunctionFor(report)); }
        e.Get(ex); e.Call(Rt.Release);
        e.I32(0); // (the host reports the exception and sets the exit code)
    }

    void Finish(WasmFunction? main, MethodDesc? entry)
    {
        if (main != null && entry != null) MainExport(main, entry);

        if (CountObjects)
        {
            var lf = Module.AddFunction("il2wasm_live", new FuncType([], [ValType.I32]));
            lf.Exports.Add("il2wasm_live");
            _counted ??= NamedStatic("il2wasm.live", 4, 4);
            var le = new Emitter(lf);
            le.I32Addr(_counted); le.Load(WOp.I32Load);
            // (the objects per type: the table's address and its slots, by final type id)
            _liveTypes ??= NamedStatic("il2wasm.live_types", 4 * LiveTypeSlots, 4);
            var tf = Module.AddFunction("il2wasm_live_types", new FuncType([], [ValType.I32]));
            tf.Exports.Add("il2wasm_live_types");
            new Emitter(tf).I32Addr(_liveTypes);
            var nf = Module.AddFunction("il2wasm_live_types_n", new FuncType([], [ValType.I32]));
            nf.Exports.Add("il2wasm_live_types_n");
            new Emitter(nf).I32(LiveTypeSlots);
        }
        else if (LiveCounter != null)
        {
            var lf = Module.AddFunction("il2wasm_live", new FuncType([], [ValType.I32]));
            lf.Exports.Add("il2wasm_live");
            new Emitter(lf).Call(FunctionFor(LiveCounter));
        }
        // IL2WASM_MEMSTATS=1: the heap's report, which the host prints at the end (Runtime.cs, MemStatsReport)
        if (Ir.Constants.MemStats && TryCoreMethod("Il2Wasm.Runtime", "Rt", "MemStatsReport") is { } memstats)
        {
            var mf = Module.AddFunction("il2wasm_memstats", new FuncType([], []));
            mf.Exports.Add("il2wasm_memstats");
            new Emitter(mf).Call(FunctionFor(memstats));
        }
        // the destroy function's callee
        Rt.Free = FunctionFor(CoreMethod("Il2Wasm.Runtime", "Rt", "FreeObject"));
        // (the part protocol's calls the generated destroys make, asked for before the last compile: a call asked for later has no body)
        if (Parts)
        {
            if (Groups.PartTypes.Count > 0) _ = PartDetachFn;
            if (Groups.PartListTypes.Any()) _ = PartListSlotDetachFn;
        }
        _ = Rt.NonNull;
        _ = ThrowHook; _ = OnCatchFn; // il-runtime: throws the generated parts make (Filters.cs, DebugInfo.cs)
        EmitThreadEntry(); // (the threaded build: __thread_entry, Threads.cs)
        // (the names, for TypeNameById: made in GenerateLate, once the reflectable types are known)
    }

    /// <summary>The functions whose bodies need the whole program: dispatch stubs, type tests, destroy.</summary>
    void GenerateLate()
    {
        // il-runtime: the first pass's functions (before the type tests: they make some)
        EmitEhSupport();
        // (the executed-count table and its dump: Lower/RcStats.cs)
        // (an object of a cycle-capable type gets the arena prefix, Lower/Groups.cs: before the counters RcStats puts at
        // Rt.AllocObject's start, which count it as any)
        if (_groups is { Any: true }) PrefixAlloc();
        AllocClasses();
        RcStats?.EmitLate();
        // type ids: 1 is string's (CoreLib's contract); the others in a preorder of the class hierarchy from 2
        CloseTypeIds();
        foreach (var t in _types.ToList()) if (IsReflectable(t)) StringLiteral(TypeName(t));
        var order = new List<TypeDesc>();
        var children = new Dictionary<TypeDesc, List<TypeDesc>>();
        var roots = new List<TypeDesc>();
        foreach (var t in _types)
        {
            if (t.IsString) continue;
            var b = t.BaseType;
            if (b != null && _typeIds.ContainsKey(b) && !b.IsString) { if (!children.TryGetValue(b, out var l)) children[b] = l = []; l.Add(t); }
            else roots.Add(t);
        }
        void Pre(TypeDesc t) { order.Add(t); if (children.TryGetValue(t, out var l)) foreach (var c in l) Pre(c); }
        foreach (var r in roots) Pre(r);
        _finalIds = new int[_types.Count];
        var byFinal = new TypeDesc?[_types.Count + 2];
        _finalIds[_typeIds[_ctx.GetWellKnownType(WellKnownType.String)]] = 1;
        for (int i = 0; i < order.Count; i++) _finalIds[_typeIds[order[i]]] = i + 2;
        int Final(TypeDesc t) => _finalIds[_typeIds[t]];
        // (IL2WASM_IL_TYPE_IDS=file: each type's id in the module, to read a dispatch trace's type id)
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_TYPE_IDS") is { Length: > 0 } idsFile)
            System.IO.File.WriteAllLines(idsFile, _types.Select((t, i) => $"{_finalIds[i]}\t{t}").OrderBy(l => int.Parse(l.AsSpan(0, l.IndexOf('\t')))));

        // dispatch stubs: a switch on the receiver's type id over the constructed types
        foreach (var (slot, f) in _stubs)
        {
            var e = new Emitter(f);
            int tid = e.AddLocal(ValType.I32);
            e.Get(0); e.Call(Rt.NonNull); e.Load(WOp.I32Load, 4); e.Set(tid);
            foreach (var g in RelatedConstructed(slot.OwningType, 0, _constructedOrder.Count).Select(x => (x, impl: Implementation(x, slot))).Concat(TemplateDispatch(slot).Where(p => p.MethodArgs == null).Select(p => (x: p.Template, impl: Implementation(p.Template, p.Slot)))).Where(p => p.impl != null).GroupBy(p => p.impl!))
            {
                EmitIdTest(e, tid, g.Select(p => Final(p.x)));
                e.If();
                // (a struct's method on its box: this is the value, after the header)
                for (int i = 0; i < f.Type.Params.Length; i++) { e.Get(i); if (i == 0 && g.Key.OwningType.IsValueType) { e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); } }
                e.Call(FunctionFor(g.Key));
                e.Op(WOp.Return);
                e.End();
            }
            // (a generic virtual method on a template's object: the canonical instantiation, told the arguments by the context record before the call)
            foreach (var (tmpl, cslot, margs) in TemplateDispatch(slot).Where(p => p.MethodArgs != null))
            {
                if (Implementation(tmpl, cslot) is not { } gimpl) continue;
                EmitIdTest(e, tid, [Final(tmpl)]);
                e.If();
                EmitMethodContext(e, margs!);
                for (int i = 0; i < f.Type.Params.Length; i++) e.Get(i);
                e.Call(FunctionFor(gimpl));
                e.Op(WOp.Return);
                e.End();
            }
            // (a receiver that implements IDynamicInterfaceCastable and no more of the interface: DynamicCasts.cs)
            if (_dynamicCasts) EmitDynamicDispatch(e, f, slot, tid, DynamicTypes().Select(Final).ToList(), Final);
            // (IL2WASM_IL_TRACE_DISPATCH=1: the type id no case had, the object's count and address, before the trap)
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_TRACE_DISPATCH") == "1") { e.Get(tid); e.Get(0); e.Load(WOp.I32Load); e.Get(0); e.Call(TraceImport); }
            // (with shared canonical code about, a receiver no case has is a type of a call shared code makes that the program has no dispatch for: a clear exception, not a trap)
            if (CanonActive && _canonTemplateList.Count > 0)
            {
                e.I32Addr(StringLiteral("shared generic code: a call of " + slot + " on an object whose type has no implementation of it in the program (a generic virtual method on an exact type, or a type the program does not make)"));
                e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynTypes", "Unsupported")));
            }
            e.Op(WOp.Unreachable);
        }
        // the guarded devirtualizations' last cases (GuardFallback)
        foreach (var (f, slot, tested) in _guardFallbacks.Values)
        {
            var e = new Emitter(f);
            bool reachable = RelatedConstructed(slot.OwningType, 0, _constructedOrder.Count).Any(x => !tested.Contains(x) && Implementation(x, slot) != null);
            if (reachable) { for (int i = 0; i < f.Type.Params.Length; i++) e.Get(i); e.Call(DispatchFor(slot)); }
            else { e.Get(0); e.Call(Rt.NonNull); e.Op(WOp.Drop); e.Op(WOp.Unreachable); }
            if (Environment.GetEnvironmentVariable("IL2WASM_GUARDED_DEVIRT_TRACE") == "1") Console.Error.WriteLine($"guard fallback emitted: {f.Name} params [{string.Join(",", f.Type.Params)}] results [{string.Join(",", f.Type.Results)}] body {f.Body.Count} reachable {reachable}");
        }
        // overridden slots: the constructed types that implement one of the slots by another method
        foreach (var (_, (f, slots)) in _overridden)
        {
            var e = new Emitter(f);
            var ids = RelatedConstructed(slots[0].OwningType, 0, _constructedOrder.Count).Where(x => slots.Any(s => Implementation(x, s) is { } impl && impl != s)).Select(Final).ToList();
            if (ids.Count == 0) { e.I32(0); continue; }
            int tid = e.AddLocal(ValType.I32);
            e.Get(0); e.Call(Rt.NonNull); e.Load(WOp.I32Load, 4); e.Set(tid);
            EmitIdTest(e, tid, ids);
        }
        // type tests: the constructed types that cast to the target (an unbox test: the boxes of the same element type)
        foreach (var (t, f, unbox) in _isinst.Select(p => (p.Key, p.Value, false)).Concat(_unboxTest.Select(p => (p.Key, p.Value, true))).ToList())
        {
            var e = new Emitter(f);
            var ids = (unbox ? _constructedOrder.Where(x => x.IsValueType && UnboxableKind(x) == UnboxableKind(t)) : RelatedConstructed(t, 0, _constructedOrder.Count).Where(x => x.CanCastTo(t))).Select(Final).ToList();
            e.Get(0); e.Op(WOp.I32Eqz); e.If(); e.I32(0); e.Op(WOp.Return); e.End();
            // (the objects of a canonical template are the instance they hold the id of: the test is DynTypes.IsInstance's, the template's own test aside)
            if (!unbox && (CanonTemplates.Count > 0 || _canonArrayType != null))
            {
                var tmplIds = CanonTemplates.Where(x => _typeIds.ContainsKey(x)).Select(Final).ToList();
                foreach (var (cat, _) in CanonArrayTemplates()) tmplIds.Add(Final(cat));
                int th = e.AddLocal(ValType.I32);
                e.Get(0); e.Load(WOp.I32Load, 4); e.Set(th);
                if (!IlContext.IsCanonTemplate(t))
                {
                    ids = ids.Where(x => !tmplIds.Contains(x)).ToList();
                    EmitIdTest(e, th, tmplIds); e.If();
                    e.Get(0); e.I32(Final(t)); e.Call(_dynIsInst!); e.If(ValType.I32); e.Get(0); e.Else(); e.I32(0); e.End(); e.Op(WOp.Return);
                    e.End();
                }
            }
            // (an interface, with objects that implement IDynamicInterfaceCastable about: DynamicCasts.cs)
            bool dynamic = !unbox && _dynamicCasts && t.IsInterface;
            if (ids.Count == 0 && !dynamic) { e.I32(0); continue; }
            int tid = e.AddLocal(ValType.I32);
            e.Get(0); e.Load(WOp.I32Load, 4); e.Set(tid);
            if (dynamic)
            {
                if (ids.Count > 0) { EmitIdTest(e, tid, ids); e.If(); e.Get(0); e.Op(WOp.Return); e.End(); }
                EmitIdTest(e, tid, DynamicTypes().Select(Final));
                e.If(ValType.I32); e.Get(0); e.I32(Final(t)); e.I32(0); e.Call(_dynamicHelper!); e.If(ValType.I32); e.Get(0); e.Else(); e.I32(0); e.End(); e.Else(); e.I32(0); e.End();
                continue;
            }
            EmitIdTest(e, tid, ids);
            e.If(ValType.I32); e.Get(0); e.Else(); e.I32(0); e.End();
        }
        EmitDynamicCasts(Final);
        EmitDynamicStoreCheck(Final);
        // destroy: each constructed type's references released, then its memory freed, inside the depth queue's
        // prologue and epilogue (DestroyDepth.cs)
        {
            var e = new Emitter(Rt.Destroy);
            int tid = e.AddLocal(ValType.I32), i = e.AddLocal(ValType.I32), n = e.AddLocal(ValType.I32);
            e.Get(0); e.Load(WOp.I32Load, 4); e.Set(tid);
            void Case(TypeDesc x)
            {
                if (SealedTail(x) is { } tail) { EmitSealedTailDestroy(e, x, tail); return; }
                EmitFinalizeStep(e, x);
                if (x is ArrayType at)
                {
                    int es = Kinds.SizeOf(at.ElementType);
                    if (Kinds.Of(at.ElementType) == VK.Ref)
                    {
                        // the elements, first to last
                        e.Get(0); e.Load(WOp.I32Load, 12); e.Set(n); e.I32(0); e.Set(i);
                        var brk = e.Block(); var loop = e.Loop();
                        e.Get(i); e.Get(n); e.Op(WOp.I32GeU); e.BrIf(brk);
                        e.Get(0); e.Get(i); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); e.Load(WOp.I32Load, ArrayDataOffset(at)); e.Call(ReleaseOfHeldElements(at.ElementType));
                        e.Get(i); e.I32(1); e.Op(WOp.I32Add); e.Set(i); e.Br(loop);
                        e.End(); e.End();
                    }
                    else if (Kinds.Counted(at.ElementType)) { e.Get(0); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32Add); e.Get(0); e.Load(WOp.I32Load, 12); e.Call(Rt.Range(at.ElementType, false)); }
                    e.Get(0); e.Get(0); e.Load(WOp.I32Load, 12); e.I32(es); e.Op(WOp.I32Mul); e.I32(ArrayDataOffset(at) + (IlContext.CanonEnabled && (at.ElementType is CanonBaseType || IlContext.IsCanonStruct(at.ElementType)) ? 4 : 0)); e.Op(WOp.I32Add);
                }
                else if (x.IsString)
                {
                    e.Get(0); e.Get(0); e.Load(WOp.I32Load, 12); e.I32(1); e.Op(WOp.I32Shl); e.I32(18); e.Op(WOp.I32Add);
                }
                else
                {
                    for (TypeDesc? c = x.IsValueType ? null : x; c != null; c = c.BaseType) // (a box: its value's counts below)
                        foreach (var fd in c.GetFields())
                        {
                            if (fd.IsStatic) continue;
                            if (Kinds.Of(fd.FieldType) == VK.Ref) ReleaseField(e, () => e.Get(0), fd);
                            else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
                        }
                    if (Kinds.Of(x) == VK.Struct && Kinds.Counted(x)) { e.Get(0); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(x)); }
                    e.Get(0); e.I32(x.IsValueType ? IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(x)) : IlContext.InstanceSize((DefType)x));
                }
                e.Call(FreeFor(x));
                // (a leaf is destroyed outside the depth count: EmitDestroySwitch)
                if (IsLeafDestroy(x) && !s_noDestroySwitch) e.Op(WOp.Return); else EmitDestroyLeave(e);
            }
            EmitDestroySwitch(e, tid, _constructedOrder.Select(x => (Final(x), IsLeafDestroy(x), (Action)(() => Case(x)))).ToList(), _types.Count + 2);
            e.Call(_destroyDone!); // (no case: as one)
        }
        // retain_contents: each constructed type's references counted (an object copied whole: MemberwiseClone)
        if (Rt.RetainContentsIfMade is { } rcf)
        {
            var e = new Emitter(rcf);
            int tid = e.AddLocal(ValType.I32);
            e.Get(0); e.Load(WOp.I32Load, 4); e.Set(tid);
            foreach (var x in _constructedOrder)
            {
                if (x is ArrayType at)
                {
                    if (!Kinds.Counted(at.ElementType)) continue;
                    e.Get(tid); e.I32(Final(x)); e.Op(WOp.I32Eq); e.If();
                    e.Get(0); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32Add); e.Get(0); e.Load(WOp.I32Load, 12); e.Call(Rt.Range(at.ElementType, true));
                    e.Op(WOp.Return); e.End();
                    continue;
                }
                if (x.IsValueType)
                {
                    if (!Kinds.Counted(x)) continue;
                    e.Get(tid); e.I32(Final(x)); e.Op(WOp.I32Eq); e.If();
                    e.Get(0); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); e.Call(Rt.RetainStruct(x)); e.Op(WOp.Return); e.End();
                    continue;
                }
                var refs = new List<FieldDesc>();
                for (TypeDesc? c = x; c != null; c = c.BaseType)
                    foreach (var fd in c.GetFields()) if (!fd.IsStatic && Kinds.Counted(fd.FieldType)) refs.Add(fd);
                if (refs.Count == 0) continue;
                e.Get(tid); e.I32(Final(x)); e.Op(WOp.I32Eq); e.If();
                foreach (var fd in refs)
                {
                    if (Kinds.Of(fd.FieldType) == VK.Ref)
                    {
                        // (IL2WASM_RC_DIAG=1: a reference that is not a pointer is reported before it is counted: Boundary/RcDiag.cs)
                        if (_rcDiag != null)
                        {
                            int rv = e.AddLocal(ValType.I32);
                            e.Get(0); e.Load(WOp.I32Load, IlContext.FieldOffset(fd)); e.Set(rv);
                            e.Get(rv); e.If();
                            e.Get(rv); e.I32(3); e.Op(WOp.I32And); e.Get(rv); e.I32(0x20000000); e.Op(WOp.I32GeU); e.Op(WOp.I32Or);
                            e.If(); e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Get(rv); e.Call(_rcDiag); e.End();
                            e.End();
                            e.Get(rv); e.Call(Rt.Retain); e.Op(WOp.Drop);
                        }
                        else { e.Get(0); e.Load(WOp.I32Load, IlContext.FieldOffset(fd)); e.Call(Rt.Retain); e.Op(WOp.Drop); }
                    }
                    else { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(WOp.I32Add); e.Call(Rt.RetainStruct(fd.FieldType)); }
                }
                e.Op(WOp.Return); e.End();
            }
        }
        // the type name table, in final id order
        _typeNamesByFinal = new string[_types.Count + 2];
        foreach (var t in _types) { if (IsReflectable(t)) _typeNamesByFinal[Final(t)] = TypeName(t); byFinal[Final(t)] = t; }
        FillCanonInfo(Final, _types.Count + 2);
        EmitExactTid(Final);
        EmitCanonStoreCheck(Final);
        EmitStaticsSupport(Final);
        EmitTypeTables(Final, _types.Count + 2, byFinal);
        EmitFieldPlans(Final);
        EmitArrayFns(Final);
        // (the cycle groups' fallback: only when some type is cycle-capable, Lower/Groups.cs)
        EmitGroupsLate(Final, _types.Count + 2);
        EmitPartsLate(Final, _types.Count + 2);
        EmitThreadsLate(); // (the threaded build: atomic counts, Threads.cs)
        EmitDelegateSupport();
        EmitDelegateMethods();
        EmitFrameTables();
        EmitCreateInstance(Final);
        EmitAssemblyTables(Final);
        EmitFinSwapLate(); // (the finalizer thread's statics, once every block of thread statics is known: Finalizers.cs)
    }

    string?[] _typeNamesByFinal = [];

    /// <summary>tid is one of the ids: ranges of consecutive ids, each one unsigned comparison.</summary>
    static void EmitIdTest(Emitter e, int tid, IEnumerable<int> idsIn)
    {
        var ids = idsIn.Distinct().OrderBy(x => x).ToList();
        bool first = true;
        for (int i = 0; i < ids.Count;)
        {
            int j = i;
            while (j + 1 < ids.Count && ids[j + 1] == ids[j] + 1) j++;
            if (ids[i] == ids[j]) { e.Get(tid); e.I32(ids[i]); e.Op(WOp.I32Eq); }
            else { e.Get(tid); e.I32(ids[i]); e.Op(WOp.I32Sub); e.I32(ids[j] - ids[i]); e.Op(WOp.I32LeU); }
            if (!first) e.Op(WOp.I32Or);
            first = false;
            i = j + 1;
        }
        if (first) e.I32(0);
    }

    /// <summary>The memory: data (literals, the name table) from 16, then the statics, a KiB for the allocator's
    /// free lists, then the heap.</summary>
    void Layout()
    {
        PrepareThreadLayout(); // (the main thread's thread statics, Threads.cs)
        var data = new List<byte>();
        const int dataBase = 16;
        int stringId = 1;
        _literalOffsets = new int[_literalOrder.Count];
        void Align(int a) { while ((dataBase + data.Count) % a != 0) data.Add(0); }
        void I32(int v) => data.AddRange(BitConverter.GetBytes(v));
        for (int i = 0; i < _literalOrder.Count; i++)
        {
            Align(8);
            _literalOffsets[i] = dataBase + data.Count;
            var s = _literalOrder[i];
            I32(-1); I32(stringId); I32(0); I32(s.Length);
            foreach (var ch in s) data.AddRange(BitConverter.GetBytes((ushort)ch));
            data.Add(0); data.Add(0);
        }
        Align(4);
        _nameTableAt = dataBase + data.Count;
        foreach (var name in _typeNamesByFinal) I32(name != null ? _literalOffsets[_literals[name].index] : 0);
        // the preinitialized objects and statics (Preinit/Emit.cs), then the blobs (field data, type tables), then their
        // addresses patched in
        BuildPreinitData();
        foreach (var b in _blobs)
        {
            Align(Math.Max(1, b.Align));
            b.Offset = dataBase + data.Count;
            data.AddRange(b.Bytes);
        }
        foreach (var b in _blobs)
            foreach (var (off, a) in b.Relocs)
            {
                var v = BitConverter.GetBytes(a.Address);
                for (int k = 0; k < 4; k++) data[b.Offset - dataBase + off + k] = v[k];
            }
        _dataEnd = dataBase + data.Count;
        int at = (_dataEnd + 15) & ~15;
        _staticsBase = at;
        _blockOffsets = new int[_staticBlocks.Count];
        for (int i = 0; i < _staticBlocks.Count; i++)
        {
            // (a preinitialized type's block is in the data, with its values)
            if (_preBlockBlobs.TryGetValue(i, out var pb)) { _blockOffsets[i] = pb.Offset; continue; }
            var (_, _, size, align) = _staticBlocks[i];
            at = (at + align - 1) / align * align;
            _blockOffsets[i] = at;
            at += Math.Max(size, 0);
        }
        _staticsEnd = at;
        int stackTop = ((at + 15) & ~15) + StackSize;
        _heapBase = stackTop + 1024;
        // (SPEC 5, packing data: the segment travels LZ-packed when that is smaller with the expander, docs/SIZE-HELLO.md
        // cause 8; IL2WASM_NO_DATA_PACKING=1 keeps it plain)
        byte[] raw = [.. data];
        byte[]? packed = !s_noDataPacking && raw.Length >= 1024 ? DataCompression.Compress(raw) : null;
        if (packed != null && packed.Length + 256 >= raw.Length) packed = null;
        var seg = new DataSegment();
        seg.Bytes.AddRange(packed ?? raw);
        Module.Data.Add(seg);
        // init: the data in place
        var init = Module.AddFunction("init", new FuncType([], []));
        init.Exports.Add("init");
        var e = new Emitter(init);
        e.I32(stackTop); e.GSet(StackPointer);
        EmitThreadInit(e);
        if (packed != null)
        {
            // the packed bytes to the heap's start, which nothing uses yet, expanded into place, and that memory zeroed
            // again (the allocator takes fresh memory as zeros)
            var unpack = Module.AddFunction("rt.data_unpack", new FuncType([ValType.I32, ValType.I32, ValType.I32], []));
            DataCompression.EmitDecoder(new Emitter(unpack));
            e.I32(_heapBase); e.I32(0); e.I32(packed.Length); e.Emit(WOp.MemoryInit, 0, 0, seg);
            e.Emit(WOp.DataDrop, 0, 0, seg);
            e.I32(_heapBase); e.I32(dataBase); e.I32(dataBase + raw.Length); e.Call(unpack);
            e.I32(_heapBase); e.I32(0); e.I32(packed.Length); e.Emit(WOp.MemoryFill);
        }
        else if (data.Count > 0)
        {
            e.I32(dataBase); e.I32(0); e.I32(data.Count); e.Emit(WOp.MemoryInit, 0, 0, seg);
            e.Emit(WOp.DataDrop, 0, 0, seg);
        }
        long need = (long)_heapBase + Math.Max(1 << 20, packed?.Length ?? 0);
        if (need > (long)Module.MemoryMinPages * 65536) Module.MemoryMinPages = (int)((need + 65535) / 65536);
    }

    internal sealed class RtFns(IlCompiler c)
    {
        readonly WasmModule M = c.Module;
        readonly Dictionary<string, WasmFunction> _cache = new();
        WasmFunction? _retain, _release, _destroy, _nonNull;
        public WasmFunction Free = null!;

        static FuncType FT(ValType[] p, ValType[] r) => new(p, r);
        static readonly ValType I = ValType.I32, L = ValType.I64;

        public WasmFunction Destroy => _destroy ??= M.AddFunction("rt.destroy", FT([I], []));

        /// <summary>retain(p) -> p: count + 1 unless null or immortal (a count of 0 or below).</summary>
        public WasmFunction Retain
        {
            get
            {
                if (_retain != null) return _retain;
                _retain = M.AddFunction("rt.retain", FT([I], [I]));
                var e = new Emitter(_retain);
                int r = e.AddLocal(I);
                c.WatchEvent(e, 1);
                c.CheckedCount(e, false); // il-runtime: the checked build traps on a freed object (Checks.cs)
                e.Get(0); e.If();
                e.Get(0); e.Load(WOp.I32Load); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
                e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
                if (c.Parts) { e.Else(); c.PartRetainTail(e, r); }
                e.End();
                e.End();
                e.Get(0);
                return _retain;
            }
        }

        /// <summary>release(p): count - 1; at the last, the count is cleared and the object destroyed.</summary>
        public WasmFunction Release
        {
            get
            {
                if (_release != null) return _release;
                _release = M.AddFunction("rt.release", FT([I], []));
                var e = new Emitter(_release);
                int r = e.AddLocal(I);
                // (IL2WASM_IL_WATCH=address, a debugging aid: each release of that object logged, and the one that
                // frees it traps, so its stack shows who)
                c.WatchEvent(e, 2);
                c.CheckedCount(e, true); // il-runtime: the checked build traps on a release too many (Checks.cs)
                e.Get(0); e.If();
                e.Get(0); e.Load(WOp.I32Load); e.Tee(r); e.I32(1); e.Op(WOp.I32GtS);
                e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
                e.Else();
                e.Get(r); e.I32(1); e.Op(WOp.I32Eq); e.If(); e.Get(0); e.I32(0); e.Store(WOp.I32Store); e.Get(0); e.Call(Destroy);
                if (c.Parts) { e.Else(); c.PartReleaseTail(e, r); }
                e.End();
                e.End();
                e.End();
                return _release;
            }
        }

        WasmFunction Throw(string name) => c.FunctionFor(c.CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", name));

        /// <summary>(p) -> p, throwing NullReferenceException when p is null (the back end's NullChecks knows this one).</summary>
        public WasmFunction NonNull
        {
            get
            {
                if (_nonNull != null) return _nonNull;
                _nonNull = M.AddFunction("rt.nonnull", FT([I], [I]));
                var e = new Emitter(_nonNull);
                e.Get(0); e.Op(WOp.I32Eqz); e.If(); e.Call(Throw("NullReference")); e.End(); e.Get(0);
                return _nonNull;
            }
        }

        public WasmFunction AllocObject => c.FunctionFor(c.CoreMethod("Il2Wasm.Runtime", "Rt", "AllocObject"));
        public WasmFunction AllocArray => c.FunctionFor(c.CoreMethod("Il2Wasm.Runtime", "Rt", "AllocArray"));

        WasmFunction Cached(string key, FuncType t, Action<Emitter> body)
        {
            if (_cache.TryGetValue(key, out var f)) return f;
            f = M.AddFunction(key, t);
            _cache[key] = f;
            body(new Emitter(f));
            return f;
        }

        /// <summary>(array, index) -> the element's address, after the null and bounds checks.</summary>
        public WasmFunction ElemAddr(int size) => Cached("rt.elem_addr " + size, FT([I, I], [I]), e =>
        {
            e.Get(0); e.Call(NonNull); e.Load(WOp.I32Load, 12); e.Get(1); e.Op(WOp.I32LeU);
            e.If(); e.Call(Throw("IndexOutOfRange")); e.End();
            e.Get(0); e.Get(1); e.I32(size); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.I32(16); e.Op(WOp.I32Add);
        });

        /// <summary>Division and remainder (DivideByZeroException; OverflowException for MinValue / -1, as .NET
        /// throws it for both), and the overflow-checked add, subtract and multiply.</summary>
        public WasmFunction Checked(BinOp op, bool i64, bool ovf, bool un)
        {
            var t = i64 ? L : I;
            return Cached($"rt.{op}{(ovf ? ".ovf" : "")}{(un ? ".un" : "")} {(i64 ? "i64" : "i32")}", FT([t, t], [t]), e =>
            {
                void Const(long v) { if (i64) e.I64(v); else e.I32((int)v); }
                WOp O(WOp a32, WOp a64) => i64 ? a64 : a32;
                if (op is BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn)
                {
                    e.Get(1); e.Op(O(WOp.I32Eqz, WOp.I64Eqz)); e.If(); e.Call(Throw("DivideByZero")); e.End();
                    if (op is BinOp.Div or BinOp.Rem)
                    {
                        e.Get(1); Const(-1); e.Op(O(WOp.I32Eq, WOp.I64Eq));
                        e.Get(0); Const(i64 ? long.MinValue : int.MinValue); e.Op(O(WOp.I32Eq, WOp.I64Eq));
                        e.Op(WOp.I32And); e.If(); e.Call(Throw("Overflow")); e.End();
                    }
                    e.Get(0); e.Get(1);
                    e.Op(op switch
                    {
                        BinOp.Div => O(WOp.I32DivS, WOp.I64DivS), BinOp.DivUn => O(WOp.I32DivU, WOp.I64DivU),
                        BinOp.Rem => O(WOp.I32RemS, WOp.I64RemS), _ => O(WOp.I32RemU, WOp.I64RemU),
                    });
                    return;
                }
                if (!i64)
                {
                    // in 64 bits, then the range test
                    int r = e.AddLocal(L);
                    e.Get(0); e.Op(un ? WOp.I64ExtendI32U : WOp.I64ExtendI32S);
                    e.Get(1); e.Op(un ? WOp.I64ExtendI32U : WOp.I64ExtendI32S);
                    e.Op(op switch { BinOp.Add => WOp.I64Add, BinOp.Sub => WOp.I64Sub, _ => WOp.I64Mul });
                    e.Set(r);
                    if (un) { e.Get(r); e.I64(0xFFFFFFFFL); e.Op(WOp.I64GtU); }
                    else { e.Get(r); e.I64(int.MinValue); e.Op(WOp.I64LtS); e.Get(r); e.I64(int.MaxValue); e.Op(WOp.I64GtS); e.Op(WOp.I32Or); }
                    e.If(); e.Call(Throw("Overflow")); e.End();
                    e.Get(r); e.Op(WOp.I32WrapI64);
                    return;
                }
                int res = e.AddLocal(L);
                e.Get(0); e.Get(1); e.Op(op switch { BinOp.Add => WOp.I64Add, BinOp.Sub => WOp.I64Sub, _ => WOp.I64Mul }); e.Set(res);
                switch (op)
                {
                    case BinOp.Add when un: e.Get(res); e.Get(0); e.Op(WOp.I64LtU); break;
                    case BinOp.Sub when un: e.Get(0); e.Get(1); e.Op(WOp.I64LtU); break;
                    case BinOp.Add: e.Get(0); e.Get(res); e.Op(WOp.I64Xor); e.Get(1); e.Get(res); e.Op(WOp.I64Xor); e.Op(WOp.I64And); e.I64(0); e.Op(WOp.I64LtS); break;
                    case BinOp.Sub: e.Get(0); e.Get(1); e.Op(WOp.I64Xor); e.Get(0); e.Get(res); e.Op(WOp.I64Xor); e.Op(WOp.I64And); e.I64(0); e.Op(WOp.I64LtS); break;
                    default:
                        // a * b overflows when a != 0 and res / a != b; signed, a = -1 overflows only for b = MinValue
                        // (and res / -1 would trap there: MinValue / -1)
                        e.Get(0); e.I64(0); e.Op(WOp.I64Ne);
                        e.If(ValType.I32);
                        if (!un)
                        {
                            e.Get(0); e.I64(-1); e.Op(WOp.I64Eq);
                            e.If(ValType.I32); e.Get(1); e.I64(long.MinValue); e.Op(WOp.I64Eq);
                            e.Else(); e.Get(res); e.Get(0); e.Op(WOp.I64DivS); e.Get(1); e.Op(WOp.I64Ne); e.End();
                        }
                        else { e.Get(res); e.Get(0); e.Op(WOp.I64DivU); e.Get(1); e.Op(WOp.I64Ne); }
                        e.Else(); e.I32(0); e.End();
                        break;
                }
                e.If(); e.Call(Throw("Overflow")); e.End();
                e.Get(res);
            });
        }

        /// <summary>An unchecked float to a 1- or 2-byte integer (conv.i1, conv.u1, conv.i2, conv.u2, char): saturated to
        /// the target's range, NaN to 0. Saturating to int32 and clamping to the target's bounds gives that; narrowing the
        /// int32 bits instead would wrap +Infinity to -1 for sbyte.</summary>
        public WasmFunction ConvSaturateSmall(VK from, byte small, bool unsignedTarget)
        {
            var ft = from == VK.F32 ? ValType.F32 : ValType.F64;
            int bits = small * 8;
            int lo = unsignedTarget ? 0 : -(1 << (bits - 1)), hi = unsignedTarget ? (1 << bits) - 1 : (1 << (bits - 1)) - 1;
            return Cached($"rt.conv_sat {from} {(unsignedTarget ? "u" : "i")}{bits}", FT([ft], [I]), e =>
            {
                e.Get(0); if (from == VK.F32) e.Op(WOp.F64PromoteF32);
                e.Op(WOp.I32TruncSatF64S);
                int v = e.AddLocal(I); e.Set(v);
                e.Get(v); e.I32(lo); e.Op(WOp.I32LtS); e.If(); e.I32(lo); e.Set(v); e.End();
                e.Get(v); e.I32(hi); e.Op(WOp.I32GtS); e.If(); e.I32(hi); e.Set(v); e.End();
                e.Get(v);
            });
        }

        /// <summary>Overflow-checked conversions: the value against the target's range, then converted.</summary>
        public WasmFunction ConvOvf(VK from, VK to, byte small, bool unsignedTarget, bool fromUn)
        {
            var ft = from switch { VK.I64 => L, VK.F32 => ValType.F32, VK.F64 => ValType.F64, _ => I };
            var tt = to == VK.I64 ? L : I;
            int bits = to == VK.I64 ? 64 : small * 8;
            return Cached($"rt.conv_ovf {from}{(fromUn ? ".un" : "")} {(unsignedTarget ? "u" : "i")}{bits}", FT([ft], [tt]), e =>
            {
                // the bounds, inclusive
                decimal lo = unsignedTarget ? 0 : -(decimal)Math.Pow(2, bits - 1);
                decimal hi = unsignedTarget ? (decimal)Math.Pow(2, bits) - 1 : (decimal)Math.Pow(2, bits - 1) - 1;
                if (from is VK.F32 or VK.F64)
                {
                    e.Get(0); if (from == VK.F32) e.Op(WOp.F64PromoteF32);
                    int d = e.AddLocal(ValType.F64); e.Set(d);
                    // (truncation first: -0.9 converts to 0)
                    e.Get(d); e.Op(WOp.F64Trunc); e.F64((double)lo); e.Op(WOp.F64Lt);
                    // (the bound past the largest, exact as a double: 2^63 - 1 is not one, 2^63 is)
                    e.Get(d); e.Op(WOp.F64Trunc); e.F64((double)(hi + 1)); e.Op(WOp.F64Ge); e.Op(WOp.I32Or);
                    e.Get(d); e.Get(d); e.Op(WOp.F64Ne); e.Op(WOp.I32Or);
                    e.If(); e.Call(Throw("Overflow")); e.End();
                    e.Get(d);
                    e.Op(to == VK.I64 ? (unsignedTarget ? WOp.I64TruncSatF64U : WOp.I64TruncSatF64S) : (unsignedTarget || bits == 32 && unsignedTarget ? WOp.I32TruncSatF64U : WOp.I32TruncSatF64S));
                    if (to != VK.I64 && bits == 32 && unsignedTarget) { }
                    return;
                }
                // integers: in 64 bits (an unsigned source zero-extended), compared signed unless the source is an
                // unsigned 64-bit value
                e.Get(0);
                if (from != VK.I64) e.Op(fromUn ? WOp.I64ExtendI32U : WOp.I64ExtendI32S);
                int v = e.AddLocal(L); e.Set(v);
                bool srcUnsigned64 = from == VK.I64 && fromUn;
                if (srcUnsigned64)
                {
                    e.Get(v); e.I64((long)Math.Min(hi, long.MaxValue)); e.Op(WOp.I64GtU);
                    if (hi > long.MaxValue) { e.Op(WOp.Drop); e.I32(0); }
                }
                else
                {
                    e.Get(v); e.I64((long)lo); e.Op(WOp.I64LtS);
                    if (hi <= long.MaxValue) { e.Get(v); e.I64((long)hi); e.Op(WOp.I64GtS); e.Op(WOp.I32Or); }
                }
                e.If(); e.Call(Throw("Overflow")); e.End();
                e.Get(v);
                if (to != VK.I64) e.Op(WOp.I32WrapI64);
            });
        }

        /// <summary>(addr, count): the counts of count elements of T from addr (nothing for a T without references).</summary>
        public WasmFunction Range(TypeDesc t, bool retain) => Cached((retain ? "rt.retain_range " : "rt.release_range ") + t, FT([I, I], []), e =>
        {
            if (!Kinds.Counted(t)) return;
            int size = Kinds.SizeOf(t), i = e.AddLocal(I);
            var brk = e.Block(); var loop = e.Loop();
            e.Get(i); e.Get(1); e.Op(WOp.I32GeU); e.BrIf(brk);
            e.Get(0); e.Get(i); e.I32(size); e.Op(WOp.I32Mul); e.Op(WOp.I32Add);
            if (Kinds.Of(t) == VK.Ref) { bool plain = PlainElements(t); e.Load(WOp.I32Load); if (retain) { e.Call(plain ? c.RetainPlain : Retain); e.Op(WOp.Drop); } else e.Call(plain ? c.ReleasePlain : Release); }
            else e.Call(StructCounts(t, retain));
            e.Get(i); e.I32(1); e.Op(WOp.I32Add); e.Set(i); e.Br(loop);
            e.End(); e.End();
        });

        /// <summary>(addr, count) for references: each element read, its slot set to null, then the reference released.
        /// Array.Clear's order as a program can see it: a release may run a finalizer (or a destruction) that reads or
        /// stores the slot (List.Clear's finalizer that adds its object to the list being cleared), which must find it
        /// null already, as under .NET, where the finalizer runs only after the clear.</summary>
        public WasmFunction ClearRange(TypeDesc t) => Cached("rt.clear_range " + t, FT([I, I], []), e =>
        {
            int i = e.AddLocal(I), a = e.AddLocal(I), v = e.AddLocal(I);
            bool plain = PlainElements(t);
            var brk = e.Block(); var loop = e.Loop();
            e.Get(i); e.Get(1); e.Op(WOp.I32GeU); e.BrIf(brk);
            e.Get(0); e.Get(i); e.I32(4); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Set(a);
            // (threads: the slot exchanged for null under its place's lock, as a store does: a plain read and store raced with
            // a load under the lock, which counted the reference this clear had already let go)
            if (ThreadBuild && SharedElements(t) && Environment.GetEnvironmentVariable("IL2WASM_NO_LOCKED_REFS") != "1") { e.Get(a); e.I32(0); e.Call(c.StoreRefFn); e.Set(v); }
            else
            {
                e.Get(a); e.Load(WOp.I32Load); e.Set(v);
                e.Get(a); e.I32(0); e.Store(WOp.I32Store);
            }
            e.Get(v); e.Call(plain ? c.ReleasePlain : Release);
            e.Get(i); e.I32(1); e.Op(WOp.I32Add); e.Set(i); e.Br(loop);
            e.End(); e.End();
        });

        /// <summary>One thread: (location, value) -> old, location += value; (location, expected, replacement) -> old,
        /// replaced when it was the expected.</summary>
        public WasmFunction PlainRmw(bool cmpxchg) => cmpxchg
            ? Cached("rt.plain_cmpxchg", FT([I, I, I], [I]), e =>
            {
                int old = e.AddLocal(I);
                e.Get(0); e.Load(WOp.I32Load); e.Set(old);
                e.Get(old); e.Get(1); e.Op(WOp.I32Eq); e.If(); e.Get(0); e.Get(2); e.Store(WOp.I32Store); e.End();
                e.Get(old);
            })
            : Cached("rt.plain_add", FT([I, I], [I]), e =>
            {
                int old = e.AddLocal(I);
                e.Get(0); e.Load(WOp.I32Load); e.Set(old);
                e.Get(0); e.Get(old); e.Get(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
                e.Get(old);
            });

        /// <summary>(location, value) -> old, location = value.</summary>
        public WasmFunction PlainXchg() => Cached("rt.plain_xchg", FT([I, I], [I]), e =>
        {
            int old = e.AddLocal(I);
            e.Get(0); e.Load(WOp.I32Load); e.Set(old);
            e.Get(0); e.Get(1); e.Store(WOp.I32Store);
            e.Get(old);
        });

        /// <summary>(address of a struct): each reference in it retained or released, nested structs too.</summary>
        public WasmFunction RetainStruct(TypeDesc t) => StructCounts(t, true);
        public WasmFunction ReleaseStruct(TypeDesc t) => StructCounts(t, false);

        static readonly bool NoInlineArrayCounts = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_ARRAY_COUNTS") == "1";
        static readonly bool s_noPlainStructCounts = Environment.GetEnvironmentVariable("IL2WASM_NO_PLAIN_STRUCT_COUNTS") == "1";

        /// <summary>What a struct's reference field holds, or the elements of a reference array, can be reached by no other thread
        /// (thread escape, by the field's or the elements' key): the count of such a reference is the plain one in the threaded build.
        /// IL2WASM_NO_PLAIN_STRUCT_COUNTS=1: always the atomic one.</summary>
        bool PlainField(FieldDesc f) => ThreadBuild && !s_noPlainStructCounts && c.Solution is { } sol && !sol.ThreadEscape.MayShareField(f, f.FieldType);
        /// <summary>Elements of type e may be read or stored by another thread (the threaded build).</summary>
        public bool SharedElements(TypeDesc e) => ThreadBuild && (c.Solution is not { } sol || sol.ThreadEscape.MayShareElements(e, false, e));
        bool PlainElements(TypeDesc e) => ThreadBuild && !s_noPlainStructCounts && c.Solution is { } sol && !sol.ThreadEscape.MayShareElements(e, false, e);
        WasmFunction StructCounts(TypeDesc t, bool retain) => Cached((retain ? "rt.retain_struct " : "rt.release_struct ") + t, FT([I], []), e =>
        {
            // (an inline array: its one field is the element, repeated InlineArrayLength times at the element's size)
            int repeat = !NoInlineArrayCounts && t is MetadataType { IsInlineArray: true } ia ? ia.GetClassLayout().InlineArrayLength : 1;
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic) continue;
                var ft = f.FieldType;
                var k = Kinds.Of(ft);
                int stride = repeat > 1 ? Kinds.SizeOf(ft) : 0;
                for (int i = 0; i < repeat; i++)
                {
                    int off = IlContext.FieldOffset(f) + i * stride;
                    if (k == VK.Ref) { bool plain = PlainField(f); e.Get(0); e.Load(WOp.I32Load, off); if (retain) { e.Call(plain ? c.RetainPlain : Retain); e.Op(WOp.Drop); } else e.Call(plain ? c.ReleasePlain : Release); }
                    else if (k == VK.Struct && Kinds.Counted(ft)) { e.Get(0); e.I32(off); e.Op(WOp.I32Add); e.Call(StructCounts(ft, retain)); }
                }
            }
        });

        /// <summary>(f64) -> the same, a NaN made the canonical one (SPEC 7.3).</summary>
        public WasmFunction CanonF64 => Cached("rt.canon_f64", FT([ValType.F64], [ValType.F64]), e =>
        {
            e.Get(0); e.Get(0); e.Op(WOp.F64Ne);
            e.If(ValType.F64); e.I64(0x7FF8000000000000L); e.Op(WOp.F64ReinterpretI64); e.Else(); e.Get(0); e.End();
        });

        WasmFunction? _retainContents;
        /// <summary>(object): a count for each reference in it (its body: by type, when the program's types are known).</summary>
        public WasmFunction RetainContents => _retainContents ??= M.AddFunction("rt.retain_contents", FT([I], []));
        public WasmFunction? RetainContentsIfMade => _retainContents;

        public WasmFunction PlainAdd64 => Cached("rt.plain_add64", FT([I, L], [L]), e =>
        {
            int old = e.AddLocal(L);
            e.Get(0); e.Load(WOp.I64Load); e.Set(old);
            e.Get(0); e.Get(old); e.Get(1); e.Op(WOp.I64Add); e.Store(WOp.I64Store);
            e.Get(old);
        });

        /// <summary>C#'s floating remainder (fmod, exact): the runtime's Rt.FMod; a float's through double (exact: the
        /// remainder of two floats is a float).</summary>
        public WasmFunction FRem(bool d)
        {
            var fmod = c.FunctionFor(c.CoreMethod("Il2Wasm.Runtime", "Rt", "FMod"));
            if (d) return fmod;
            return Cached("rt.fmodf", FT([ValType.F32, ValType.F32], [ValType.F32]), e =>
            {
                e.Get(0); e.Op(WOp.F64PromoteF32); e.Get(1); e.Op(WOp.F64PromoteF32);
                e.Call(fmod);
                e.Op(WOp.F32DemoteF64);
            });
        }
    }
}
