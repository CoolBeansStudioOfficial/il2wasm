#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Per-key TypeSets (docs/MEMORY-IR.md 2.6): the exact constructed types a value, a parameter, a method's
/// result, an instance field, a static, an array element or a ref slot can hold, as a flow-insensitive,
/// context-insensitive least fixed point over the bodies the reach phase holds. A set past <see cref="Cap"/> types, or
/// one the solve cannot see all the sources of, is Top: unknown, read as today's cone of the static type. Every set only
/// grows, so the result does not depend on the order methods are visited in (3.1, 3.5).
/// <para>Open (Top) by rule, because stores the IR does not show may write them:</para>
/// <list type="bullet">
/// <item>the parameters of a method something outside the IR can call: a root of the reach phase (the entry, the
/// exports, the methods the generated code calls, seeded from the round before), a method whose address is taken
/// (ldftn, ldvirtftn: delegates, function pointers), a finalizer;</item>
/// <item>the result of a call to a method outside the solution, of an intrinsic other than the few it knows, of calli;</item>
/// <item>the fields of delegate types (lowering writes them at a delegate's construction);</item>
/// <item>every ref slot when the program stores a reference through a raw pointer, and every key the slot keys alias
/// (a ref T aliases the fields, statics and elements of a type T may be; Unsafe.As makes every reference type alias).</item>
/// </list>
/// <para>Reads see the keys a write may have reached (an element key: every element and slot key of a type that may
/// alias; a field or static: the slot keys) and keep the types the read's static type admits (static types are
/// truthful, as the cones assume). Used from round 1 on (ProgramState.Solves > 0): a round whose lowering imports a
/// method late (its stores unseen) needs another round (Solver.NeedsAnotherRound). IL2WASM_NO_TYPESETS=1: off.</para></summary>
public sealed partial class ProgramSolution
{
    public const int Cap = TypeSet.Cap;
    // IL2WASM_TYPESETS_CAP=n (a diagnosis, not sound for the later passes that assume the cap): the type sets' cap.
    static readonly int s_cap = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_CAP"), out int capEnv) ? capEnv : Cap;
    static readonly bool s_noTypeSets = Environment.GetEnvironmentVariable("IL2WASM_NO_TYPESETS") == "1";
    static readonly bool s_typeSetsTrace = Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_TRACE") == "1";

    /// <summary>The type sets were solved for this round (from round 1 on, and not switched off).</summary>
    public bool TypeSetsSolved { get; private set; }
    internal (long Ms, int Methods, int Evaluations, int Vars, int TopVars) TypeSetsTime;

    // a set: null is Top (unknown); otherwise the constructed type indices (into _all), sorted. A method's results
    // by Node.Id (no body is kept alive by them): the values' sets (Has: the value has one) and the virtual calls'
    // targets over their receivers' sets
    sealed class MethodTypes
    {
        public int[] Dense = [];
        public IdSet?[] Types = [];
        public bool[] Has = [];
        public Dictionary<int, MethodDesc[]>? Targets;
    }
    Dictionary<MethodDesc, MethodTypes> _methodTypes = new();

    /// <summary>The exact types a value of a method's body can have (constructed types, in stable order), or null when
    /// not known (Top, or the sets were not solved): then the value's static type's cone is all one can say.</summary>
    public IEnumerable<TypeDesc>? ExactTypes(MethodDesc m, Node n)
    {
        if (!TypeSetsSolved || !_methodTypes.TryGetValue(m, out var mt) || n.Id >= mt.Dense.Length || mt.Dense[n.Id] == 0 || mt.Types[mt.Dense[n.Id] - 1] is not { } set) return null;
        return set.Items.ToArray().Select(i => _all![i]);
    }

    /// <summary>The types a memory key holds (a field, a static, an array's elements, a Slot: what a reference the solve
    /// cannot place reads), or null when not known (or not solved); empty when nothing is stored there.</summary>
    public IEnumerable<TypeDesc>? KeyTypes(MemKey k)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (!st.Ids.TryGetValue(new Var(VarKind.Key, null, 0, k), out int id)) return [];
        return st.Sets[id] is { } set ? Real(set).Items.ToArray().Select(i => _all![i]) : null;
    }

    /// <summary>The constructed types a load of a field (or a static) can give once the type sets are solved, as ReadKey
    /// joins them: the field key's set and those of the slot-like keys it may alias. Null: not solved, or unknown (Top).</summary>
    public IEnumerable<TypeDesc>? FieldHolds(FieldDesc f) => Holds(FKey(f));

    /// <summary>The same for an array's elements (the key Elem of the element type).</summary>
    public IEnumerable<TypeDesc>? ElementsHold(TypeDesc elementType) => Holds(MemKey.Elem(elementType));

    /// <summary>What the elements of an array object whose exact type is e[] can be: its own key, and the views of it as an array of
    /// a wider element type (an object[] store into a string[]), kept to what e admits; not the elements of arrays of
    /// narrower types that a read of the wider type may also see (ElementsHold). IL2WASM_NO_EXACT_ELEMENTS=1: ElementsHold.</summary>
    /// <summary>A key that may alias the elements of an array whose exact element type is e matters for them: the element or
    /// ref-slot key of a wider type (a view of the array as one of those), or a reinterpretation; any other kind of key does.</summary>
    bool ViewOfExactElements(TypeDesc e, MemKey own, MemKey k)
    {
        if (k.Kind is not (KeyKind.Elem or KeyKind.Slot)) return true;
        if (e.CanCastTo((TypeDesc)k.Target!)) return true;
        return !s_noAliasPairs && ReinterpretAliases(own, k) || s_noAliasPairs;
    }

    /// <summary>A read of the elements of arrays whose exact element type is e (the type sets' value of an element read of such
    /// an array), registering the reading method: ReadKey without the aliases that are other arrays' elements.</summary>
    IdSet? ReadElemsExact(State st, TypeDesc e, MethodDesc reader)
    {
        if (s_noExactElements) return ReadKey(st, MemKey.Elem(e), e, reader);
        var own = MemKey.Elem(e);
        int id = VarId(st, new Var(VarKind.Key, null, 0, own));
        st.Readers[id].Add(ReaderState(reader));
        NoteRead(id);
        if (st.ReadKeys.Add(id)) st.ReadKeyList.Add(id);
        IdSet? acc = st.Sets[id];
        if (s_topRoots && acc == null) _readTops.Add(VarCause(st, id));
        foreach (int a in AliasesOf(st, id))
        {
            if (acc == null) break;
            if (!ViewOfExactElements(e, own, st.Vars[a].Key)) continue;
            acc = Join(acc, st.Sets[a]);
            if (s_topRoots && acc == null) _readTops.Add(VarCause(st, a));
        }
        return Filter(acc, e);
    }

    public IEnumerable<TypeDesc>? ElementsHoldExact(TypeDesc e) => ElementsHoldExactSet(e) is { } set ? set.Items.ToArray().Select(i => _all![i]) : null;

    IdSet? ElementsHoldExactSet(TypeDesc e)
    {
        if (s_noExactElements || e.IsValueType || e.IsPointer || e.IsByRef) return HoldsSet(MemKey.Elem(e));
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (IsFrozen(st)) return FrozenRead(_frozenExact, MemKey.Elem(e), () => FrozenExactElements(st, e));
        var own = MemKey.Elem(e);
        int id = VarId(st, new Var(VarKind.Key, null, 0, own));
        IdSet? acc = st.Sets[id];
        foreach (int a in AliasesOf(st, id))
        {
            if (acc == null) break;
            var k = st.Vars[a].Key;
            if (!ViewOfExactElements(e, own, k)) continue;
            acc = Join(acc, k.Kind is KeyKind.Elem or KeyKind.Slot ? Filter(st.Sets[a], e) : st.Sets[a]);
        }
        return Real(acc);
    }
    static readonly bool s_noExactElements = Environment.GetEnvironmentVariable("IL2WASM_NO_EXACT_ELEMENTS") == "1";

    IEnumerable<TypeDesc>? Holds(MemKey k) => HoldsSet(k) is { } set ? set.Items.ToArray().Select(i => _all![i]) : null;

    /// <summary>What a key holds, as the solve's ids (types, or in the site-token solve tokens); null: unknown or not solved.</summary>
    IdSet? HoldsSet(MemKey k)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (IsFrozen(st)) return FrozenRead(_frozenHolds, k, () => FrozenHolds(st, k));
        // (a key no operation named: a fresh one, as a reader would make it, empty but for the slots it may alias)
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        IdSet? acc = st.Sets[id];
        foreach (int s in AliasesOf(st, id))
        {
            if (acc == null) break;
            acc = Join(acc, st.Sets[s]);
        }
        return Real(acc);
    }

    /// <summary>A virtual call's targets over its receiver's types (null: not solved; use the slot's).</summary>
    public IReadOnlyList<MethodDesc>? CallTargetsOf(MethodDesc m, int nodeId) =>
        TypeSetsSolved && _methodTypes.TryGetValue(m, out var mt) && mt.Targets != null && mt.Targets.TryGetValue(nodeId, out var t) ? t : null;

    // ------------------------------------------------------------------ the solve

    /// <summary>The solve's variables: a parameter's or a result's types, a key's types, and for references (byrefs) a
    /// parameter's or a result's address set: the keys (dense ids) it may point at.</summary>
    enum VarKind : byte { Param, Ret, Key, AddrParam, AddrRet, Site }
    readonly record struct Var(VarKind Kind, MethodDesc? Method, int Index, MemKey Key);

    sealed class State
    {
        public readonly Dictionary<Var, int> Ids = new();
        public readonly List<Var> Vars = [];
        public readonly List<IdSet?> Sets = [];
        public readonly List<HashSet<MethodState>> Readers = [];
        /// <summary>The slot-like keys (Slot, Elem) written so far, and the read keys registered, for aliasing.</summary>
        public readonly List<int> SlotLike = [];
        public readonly HashSet<int> ReadKeys = [];
        public readonly List<int> ReadKeyList = [];
        /// <summary>The field and static keys whose address reached what the solve cannot follow (EscapeKeys): only they
        /// share their memory with the Slot keys.</summary>
        public readonly HashSet<int> Escaped = [];
        public bool RawRefStore;
        /// <summary>The key variables a store of a reference through an address wrote (WriteThrough: a key the address
        /// names, or the Slot or Elem key of its type when the address is not known): Groups.cs reads them, a key so written
        /// has stores no direct field or element store shows.</summary>
        public readonly HashSet<int> WrittenThrough = [];
    }

    State? _ts;
    HashSet<MethodDesc>? _externalParams;

    // IL2WASM_TYPESETS_TOPROOTS=1 (a diagnosis): why each variable is unknown (Top). Each Top variable gets a cause: its own (an
    // initialisation that says unknown: an external parameter, a delegate's field, a raw slot; or a value no rule gives a set to) or
    // the causes of the Top values it was written from (a propagation). The roots are the causes with none behind them; the report
    // ranks them by the variables they reach. Off: no cost beyond a flag test.
    static readonly bool s_topRoots = Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_TOPROOTS") == "1";
    sealed class Cause { public string Kind = "", Desc = ""; public List<Cause>? From; public int Id; public int[]? Roots; }
    readonly Dictionary<int, Cause> _varTop = new();
    readonly Dictionary<(MethodDesc, int), Cause> _nodeTop = new();
    readonly List<Cause> _readTops = new();
    int _causeIds;
    Cause NewCause(string kind, string desc, List<Cause>? from = null) => new() { Kind = kind, Desc = desc, From = from is { Count: > 0 } ? from : null, Id = _causeIds++ };
    Cause VarCause(State st, int id) => _varTop.TryGetValue(id, out var c) ? c : _varTop[id] = NewCause("unknown", st.Vars[id].ToString());
    List<Cause> OperandCauses(Node? n)
    {
        var l = new List<Cause>();
        if (n == null) return l;
        int from = n.Op is Opc.StFld or Opc.StElem or Opc.StInd && n.A.Length > 1 ? n.A.Length - 1 : 0;
        for (int i = from; i < n.A.Length; i++) if (n.A[i].Kind == VK.Ref && _nodeTop.TryGetValue((_curMethod!, n.A[i].Id), out var c)) l.Add(c);
        return l;
    }

    // The delegates (MEMORY-IR 5.5, tracked as NativeAOT tracks ldftn targets): per exact delegate type, the methods its creation sites
    // name. A delegate's Invoke returns what those methods return (Value, below), over the receiver's exact types. A type with a
    // creation the sites do not show (an ldvirtftn, a newobj of a pointer that is no ldftn), or any delegate made by reflection
    // (CreateDelegate, a function pointer's delegate, the object-array thunks), is unknown: its Invoke's result is Top, as before.
    // IL2WASM_NO_DELEGATE_MODEL=1: no model.
    static readonly bool s_noDelegateModel = Environment.GetEnvironmentVariable("IL2WASM_NO_DELEGATE_MODEL") == "1";
    readonly Dictionary<TypeDesc, List<MethodDesc>> _dlgMethods = new();
    readonly HashSet<TypeDesc> _dlgUnknown = new();
    bool _dlgDynamic;

    /// <summary>The types a delegate of this exact type can hold as its target (the groups' per-type hub): what its creation
    /// sites pass (their exact types, from the solved sets), or null when unknown: a type made some other way, a delegate
    /// made by reflection, an unsolved round, a site whose target's set is Top. (WithList, MemberwiseClone: the same
    /// type's targets.)</summary>
    /// <summary>The delegate model is on for the groups (the sets solved, no delegate made by reflection or the object-array thunks).</summary>
    internal bool DelegateModelOn => !s_noDelegateModel && TypeSetsSolved && !_dlgDynamic;

    internal IdSet? DelegateTargetSet(TypeDesc d)
    {
        if (s_noDelegateModel || !TypeSetsSolved || _dlgDynamic || _dlgUnknown.Contains(d) || !_dlgMethods.ContainsKey(d)) return null;
        if (_dlgTargets.TryGetValue(d, out var known)) return known;
        if (_dlgSites == null)
        {
            _dlgSites = new();
            foreach (var m in Methods.Items)
                if (Summary(m) is { } su)
                    foreach (var dl in su.Delegates)
                    {
                        if (!_dlgSites.TryGetValue(dl.Delegate, out var l)) _dlgSites[dl.Delegate] = l = [];
                        l.Add((m, dl.TargetNode, dl.TargetType));
                    }
            EnsureIndex();
            _allIndex ??= _all!.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        }
        var ids = new List<int>();
        IdSet? r = null;
        bool ok = _dlgSites.TryGetValue(d, out var sites);
        if (ok)
            foreach (var (caller, node, ttype) in sites!)
            {
                if (ttype == null) continue;
                if (ExactTypesById(caller, node) is not { } ex) { ok = false; break; }
                foreach (var t in ex) if (_allIndex!.TryGetValue(t, out int i)) ids.Add(i);
            }
        if (ok) r = Pool.Of(ids);
        return _dlgTargets[d] = r;
    }
    Dictionary<TypeDesc, List<(MethodDesc Caller, int TargetNode, TypeDesc? TargetType)>>? _dlgSites;
    readonly Dictionary<TypeDesc, IdSet?> _dlgTargets = new();
    /// <summary>Every root of the reach phase (the entry, the exports, what generated code calls), whether or not the IR
    /// calls it too: Groups.cs counts only the IR's calls as a method's callers when it is none.</summary>
    internal HashSet<MethodDesc>? ExternalRoots;

    /// <summary>Solves the type sets over the held bodies (Solver.Solve, before the released types are taken).</summary>
    internal void SolveTypeSets(IReadOnlyCollection<MethodDesc> externalRoots)
    {
        if (s_noTypeSets) return;
        // (the constructed types' index, which the released types and the cones need anyway: not timed as the solve's)
        EnsureIndex();
        // (IL2WASM_TYPESETS_REPEAT=n: the solve n times over, for profiling it)
        if (int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_REPEAT"), out int repeat))
            for (int i = 1; i < repeat; i++) { SolveTypeSetsOnce(externalRoots); ResetTypeSets(); }
        SolveTypeSetsOnce(externalRoots);
    }

    /// <summary>The calling thread's CPU time (100 ns ticks; 0 off Windows), for the trace: wall time on a loaded
    /// machine says little.</summary>
    static long ThreadCpuTicks()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        return GetThreadTimes(GetCurrentThread(), out _, out _, out long k, out long u) ? k + u : 0;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    void ResetTypeSets()
    {
        _methodTypes.Clear(); _methodStates.Clear(); _aliasesOf.Clear(); _aliasesOfWrite.Clear(); _aliasById.Clear();
        _tBuild = _tValue = _tTargets = _tLoop = _tSinks = _tStore = _nValue = _nTargets = _nVisits = _nSinks = _nIds = 0;
        TypeSetsSolved = false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void SolveTypeSetsOnce(IReadOnlyCollection<MethodDesc> externalRoots)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long cpu0 = s_typeSetsTrace ? ThreadCpuTicks() : 0;
        EnsureIndex();
        long idxMs = clock.ElapsedMilliseconds;
        var st = _ts = new State();
        PseudoBegin();
        var bodies = new Dictionary<MethodDesc, Body>();
        foreach (var m in Methods.Items) if (HeldBody(m) is { } b) bodies[m] = b;
        long bodiesMs = clock.ElapsedMilliseconds;
        // the methods something outside the IR may call
        // (a root no IR edge reaches: the entry, an export, a seed only generated code calls. A seed the IR reaches too
        // is called by generated code only if it is one of the kinds below: lowering's own calls are to Il2Wasm.Runtime's
        // methods, finalizers, constructors (an allocation's this: seeded exact for every constructor below), attribute
        // constructors (from the metadata's thunks), Type.FromId (an int) and argument-less throw helpers)
        // (only the roots' membership is asked: the slot calls' targets are worked out only when a root is virtual, the
        // static constructors only when a root is one)
        var roots = externalRoots.ToHashSet();
        ExternalRoots = roots;
        bool virtualRoot = roots.Any(r => r.IsVirtual), cctorRoot = roots.Any(r => r.IsStaticConstructor);
        var irCallees = new HashSet<MethodDesc>();
        // (each slot and receiver type once: many call sites share them)
        var slotCalls = virtualRoot ? new HashSet<(MethodDesc, TypeDesc?)>() : null;
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
            {
                foreach (var c in su.Calls) if (roots.Contains(c)) irCallees.Add(c);
                if (slotCalls != null) foreach (var (slot, recv, _) in su.SlotCalls) slotCalls.Add((slot, recv));
                if (cctorRoot) foreach (var t in su.Initializes) if (t.GetStaticConstructor() is { } cc && roots.Contains(cc)) irCallees.Add(cc);
            }
        if (slotCalls != null) foreach (var (slot, recv) in slotCalls) foreach (var c in Targets(slot, recv)) if (roots.Contains(c)) irCallees.Add(c);
        var ext = _externalParams = [.. externalRoots.Where(r => !irCallees.Contains(r))];
        long irMs = clock.ElapsedMilliseconds;
        foreach (var m in Methods.Items)
            if (m.OwningType is MetadataType ot && (ot.GetNamespace() == "Il2Wasm.Runtime" || m.IsConstructor && DerivesFrom(ot, "System", "Attribute"))) ext.Add(m);
        foreach (var x in _all!) if (FinalizerOf(x) is { } fin) ext.Add(fin);
        _dlgMethods.Clear(); _dlgUnknown.Clear();
        _dlgDynamic = s_noDelegateModel || Methods.Items.Any(dm0 => dm0.OwningType is MetadataType dt0 && (dm0.GetName() is "CreateDelegate" or "CreateDelegateInternal" or "GetDelegateForFunctionPointer" or "CreateObjectArrayDelegate" or "ObjectArrayDelegate" && dt0.GetNamespace() is "System" or "System.Reflection" or "System.Runtime.InteropServices" or "Internal.Runtime.Augments" or "Il2Wasm.Runtime"));
        foreach (var b in bodies.Values)
            foreach (var bl in b.Blocks)
                foreach (var n in bl.Code)
                {
                    if (n.Op == Opc.NewObj && n.X is MethodDesc dctor && dctor.OwningType.IsDelegate)
                    {
                        var dtype = dctor.OwningType;
                        if (dctor.Signature.Length == 2 && n.A.Length == 2 && n.A[1].Op == Opc.LdFtn && n.A[1].X is MethodDesc dmeth)
                        {
                            if (!_dlgMethods.TryGetValue(dtype, out var dl)) _dlgMethods[dtype] = dl = [];
                            if (!dl.Contains(dmeth)) dl.Add(dmeth);
                        }
                        else _dlgUnknown.Add(dtype);
                    }
                    if (n.Op == Opc.LdFtn && n.X is MethodDesc fm) { ext.Add(fm); if (s_typeSetsTrace && Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_SHOW") is { } sh && fm.ToString()!.Contains(sh)) Console.Error.WriteLine("typesets: ldftn " + fm + " in " + b.Method); }
                    else if (n.Op == Opc.LdVirtFtn && n.X is MethodDesc vm) { ext.Add(vm); foreach (var t in Targets(vm)) ext.Add(t); }
                    else if (n.Op == Opc.StInd && n.A.Length > 1 && n.A[1].Kind == VK.Ref && AddressKeyOf(n.A[0]) == null && n.A[0].Type is not ByRefType) st.RawRefStore = true;
                }
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: delegates: {_dlgMethods.Count} types with creation sites ({_dlgMethods.Values.Sum(x => x.Count)} methods), {_dlgUnknown.Count} unknown types, dynamic {_dlgDynamic}" + (_dlgDynamic ? ": " + string.Join(", ", Methods.Items.Where(x => x.GetName() is "CreateDelegate" or "CreateDelegateInternal" or "GetDelegateForFunctionPointer" or "CreateObjectArrayDelegate" or "ObjectArrayDelegate").Take(6)) : ""));
        var work = new Queue<MethodDesc>();
        var queued = new HashSet<MethodDesc>();
        void Enqueue(MethodDesc m) { if (bodies.ContainsKey(m) && queued.Add(m)) work.Enqueue(m); }
        foreach (var m in Methods.Items) Enqueue(m);
        int evaluations = 0;
        long setupMs = clock.ElapsedMilliseconds, firstTicks = 0, laterTicks = 0;
        while (work.Count > 0)
        {
            var m = work.Dequeue();
            queued.Remove(m);
            evaluations++;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool firstEval = !_methodStates.ContainsKey(m);
            Evaluate(m, bodies[m], st, Enqueue);
            if (firstEval) firstTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; else laterTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        foreach (var (m, ms) in _methodStates) _methodTypes[m] = new MethodTypes { Dense = ms.Dense, Types = RealAll(ms.Local), Has = ms.Has, Targets = ms.Targets };
        _methodStates.Clear();
        static long Ms(long t) => t * 1000 / System.Diagnostics.Stopwatch.Frequency;
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: evaluate: build {Ms(_tBuild)}, loop {Ms(_tLoop - _tBuild)} ({_nVisits} visits, {_nValue} values, {_nTargets} targets), sinks {Ms(_tSinks)} ({_nSinks}) ms, ids {_nIds}");
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: phases: setup {setupMs} ms (index {idxMs}, bodies {bodiesMs}, callees {irMs}), first evaluations {firstTicks * 1000 / System.Diagnostics.Stopwatch.Frequency} ms, later {laterTicks * 1000 / System.Diagnostics.Stopwatch.Frequency} ms");
        TypeSetsSolved = true;
        if (s_freezeAtSolve && !_tokMode) FreezeReads();
        TypeSetsTime = (clock.ElapsedMilliseconds, bodies.Count, evaluations, st.Vars.Count, st.Sets.Count(x => x == null));
        if (s_typeSetsTrace)
        {
            var byKind = st.Vars.Select((v, i) => (v, i)).GroupBy(x => x.v.Kind == VarKind.Key ? "Key " + x.v.Key.Kind : x.v.Kind.ToString())
                .Select(g => $"{g.Key} {g.Count(x => st.Sets[x.i] == null)}/{g.Count()}");
            Console.Error.WriteLine("typesets: unknown by kind: " + string.Join(", ", byKind) + "; external methods " + ext.Count);
            Console.Error.WriteLine($"typesets: holder keys: {_splitField.Count(x => x.Value)} split fields of {_splitField.Count} asked, {st.Vars.Count(v => v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Field && v.Key.Index != 0)} holder key variables ({st.Vars.Select((v, i) => (v, i)).Count(x => x.v.Kind == VarKind.Key && x.v.Key.Kind == KeyKind.Field && x.v.Key.Index != 0 && st.Sets[x.i] == null)} unknown), {_paramStores.Count(x => x.Value.Length > 0)} methods with parameter stores ({_paramStores.Sum(x => x.Value.Length)} stores)");
            if (Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_SHOW") is { Length: > 0 } show)
                for (int i = 0; i < st.Vars.Count; i++)
                {
                    var v = st.Vars[i];
                    string name = v.Kind == VarKind.Key ? v.Key.ToString() : v.Kind + " " + v.Method + (v.Kind == VarKind.Param ? " #" + v.Index : "");
                    if (!name.Contains(show, StringComparison.Ordinal)) continue;
                    Console.Error.WriteLine("typesets: " + name + " = " + (st.Sets[i] is { } x ? "{" + string.Join(", ", x.Items.ToArray().Select(t => _all![t].ToString())) + "}" : "unknown") + (v.Kind == VarKind.Param && ext.Contains(v.Method!) ? " (external)" : ""));
                }
        }
        if (s_topRoots) TopRootsReport(st);
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: {bodies.Count} bodies, {evaluations} evaluations, {st.Vars.Count} variables ({TypeSetsTime.TopVars} unknown){(st.RawRefStore ? ", a reference stored through a raw pointer: every slot unknown" : "")}; {clock.ElapsedMilliseconds} ms, cpu {(ThreadCpuTicks() - cpu0) / 10000} ms");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] int VarId(State st, Var v)
    {
        if (st.Ids.TryGetValue(v, out int id)) return id;
        id = st.Vars.Count;
        st.Ids[v] = id;
        st.Vars.Add(v);
        var init = InitOf(st, v);
        st.Sets.Add(init);
        if (s_topRoots && init == null) _varTop[id] = NewCause("init", v.Kind + " " + (v.Method != null ? v.Method.ToString() : "") + (v.Kind == VarKind.Key ? v.Key.ToString() : "") + " " + (v.Kind == VarKind.Param ? (_externalParams!.Contains(v.Method!) ? "(external parameter)" : "") : v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Field && ((FieldDesc)v.Key.Target!).OwningType is MetadataType { } dft && IsDelegateBase(dft) ? "(a delegate field)" : v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Slot ? "(raw ref store)" : "(not covered)"));
        st.Readers.Add([]);
        if (v.Kind == VarKind.Key && v.Key.Kind is KeyKind.Slot or KeyKind.Elem) st.SlotLike.Add(id);
        return id;
    }

    /// <summary>A new variable's set before any write (VarId's rule, pure: the frozen reads use it for a key that is no variable).</summary>
    IdSet? InitOf(State st, Var v)
    {
        // (the parameters of an externally callable method, a delegate's fields, a raw store's slots: unknown)
        IdSet? init = IdSet.Empty;
        if (v.Kind is VarKind.Param or VarKind.AddrParam && _externalParams!.Contains(v.Method!)) init = null;
        if (v.Kind == VarKind.AddrRet && !Covers(v.Method!)) init = null;
        // (a constructor's this: the object an allocation made, of exactly its type, whoever allocated it; a base
        // constructor's comes from its subclasses' constructors in the IR)
        else if (v.Kind == VarKind.Param && v.Index == 0 && v.Method!.IsConstructor && !v.Method.Signature.IsStatic) init = _tokMode && s_siteHeap > 0 ? IdSet.Empty : Exact(v.Method.OwningType) ?? IdSet.Empty;
        if (v.Kind == VarKind.Ret && !Covers(v.Method!)) init = null;
        if (v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Field && ((FieldDesc)v.Key.Target!).OwningType is MetadataType { } ot && IsDelegateBase(ot)) init = null;
        if (v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Slot && st.RawRefStore) init = null;
        return init;
    }

    // ---- the frozen read view (docs/design/SHIFT-5.md 8: a request of shift 1's parallel lowering). After FreezeReads, the reads of
    // what a key holds (HoldsSet, ElementsHoldExactSet, and FieldHolds, ElementsHold, ElementsHoldExact, Holds through them) make no
    // variable, no alias list and no slot-like key: an existing variable is looked up, a key that is none gets InitOf, and the slot-like
    // keys that may alias it are those of the frozen state. Each answer is memoised per key; the first computation of a key is under a
    // lock (it reaches the cones' and the casts' lazy caches), every later read is lock-free. A new solve (a new State) ends the freeze.
    // IL2WASM_TYPESETS_FREEZE=1: freeze at the end of every main type-set solve (a check that the frozen reads give today's modules).
    static readonly bool s_freezeAtSolve = Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_FREEZE") == "1";
    State? _frozenState;
    readonly object _frozenLock = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<MemKey, IdSet?> _frozenHolds = new(), _frozenExact = new();

    /// <summary>Freezes the read side of the solved type sets (after the round's last solve, before lowering reads them from several
    /// threads): every alias list made so far is brought up to date once; from now on the reads write nothing the solve keeps.</summary>
    public void FreezeReads()
    {
        if (!TypeSetsSolved || _ts is not { } st || _tokMode) return;
        foreach (int id in _aliasesOf.Keys.ToArray()) AliasesOf(st, id);
        foreach (int id in _aliasesOfWrite.Keys.ToArray()) ReadersOfWrite(st, id);
        // (KeysMayAlias0's lazy answers, made now)
        _anyUnsafeAs ??= Methods.Items.Any(m => Summary(m) is { } su && su.Aliased.Count > 0);
        if (_anyUnsafeAs == true) Reinterpretations();
        _frozenHolds.Clear(); _frozenExact.Clear();
        _frozenState = st;
    }

    /// <summary>The number of the type-set solve's variables now (a check that a read made none).</summary>
    public int TypeSetVariables => _ts?.Vars.Count ?? 0;

    /// <summary>The reads are frozen on this state (and the site-token solve's store is not swapped in).</summary>
    bool IsFrozen(State st) => ReferenceEquals(_frozenState, st) && !_tokMode;

    IdSet? FrozenRead(System.Collections.Concurrent.ConcurrentDictionary<MemKey, IdSet?> memo, MemKey k, Func<IdSet?> compute)
    {
        if (memo.TryGetValue(k, out var r)) return r;
        lock (_frozenLock)
        {
            if (memo.TryGetValue(k, out r)) return r;
            r = compute();
            memo[k] = r;
            return r;
        }
    }

    /// <summary>The slot-like keys of the frozen state that may alias key k (its variable id, or -1 when it is none), other than itself.</summary>
    IEnumerable<int> FrozenAliases(State st, int id, MemKey k)
    {
        if (id >= 0 && _aliasesOf.TryGetValue(id, out var al) && al.Seen == st.SlotLike.Count) return al.Ids;
        var l = new List<int>();
        foreach (int sk in st.SlotLike)
        {
            if (sk == id) continue;
            if (id >= 0 ? KeysMayAlias(st, id, sk) : FrozenMayAlias(st, k, sk)) l.Add(sk);
        }
        return l;
    }

    /// <summary>KeysMayAlias(st, rid, wid) for a read key that is no variable (so it never escaped).</summary>
    bool FrozenMayAlias(State st, MemKey r, int wid)
    {
        MemKey w = st.Vars[wid].Key;
        if (w.Kind == KeyKind.Elem && r.Kind is KeyKind.Field or KeyKind.Static) return false;
        if (!s_noFieldEscapes)
        {
            bool rf = r.Kind is KeyKind.Field or KeyKind.Static, wf = w.Kind is KeyKind.Field or KeyKind.Static;
            if (rf && wf) return false;
            if (rf && w.Kind == KeyKind.Slot) return false;
            if (wf && r.Kind == KeyKind.Elem) return false;
        }
        return KeysMayAlias(r, w);
    }

    /// <summary>HoldsSet on the frozen state.</summary>
    IdSet? FrozenHolds(State st, MemKey k)
    {
        var v = new Var(VarKind.Key, null, 0, k);
        int id = st.Ids.TryGetValue(v, out int x) ? x : -1;
        IdSet? acc = id >= 0 ? st.Sets[id] : InitOf(st, v);
        foreach (int s in FrozenAliases(st, id, k))
        {
            if (acc == null) break;
            acc = Join(acc, st.Sets[s]);
        }
        return Real(acc);
    }

    /// <summary>ElementsHoldExactSet on the frozen state.</summary>
    IdSet? FrozenExactElements(State st, TypeDesc e)
    {
        var own = MemKey.Elem(e);
        var v = new Var(VarKind.Key, null, 0, own);
        int id = st.Ids.TryGetValue(v, out int x) ? x : -1;
        IdSet? acc = id >= 0 ? st.Sets[id] : InitOf(st, v);
        foreach (int a in FrozenAliases(st, id, own))
        {
            if (acc == null) break;
            var k = st.Vars[a].Key;
            if (!ViewOfExactElements(e, own, k)) continue;
            acc = Join(acc, k.Kind is KeyKind.Elem or KeyKind.Slot ? Filter(st.Sets[a], e) : st.Sets[a]);
        }
        return Real(acc);
    }

    /// <summary>A key's alias list and how far into the candidate list (SlotLike or ReadKeyList) it is made.</summary>
    sealed class AliasList { public readonly List<int> Ids = []; public int Seen; }

    Dictionary<int, AliasList> _aliasesOf = new();

    /// <summary>The slot-like keys that may alias a read key (other than itself): each list is brought up to date with
    /// the keys that appeared since it was last asked for.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] List<int> AliasesOf(State st, int id)
    {
        if (!_aliasesOf.TryGetValue(id, out var r)) _aliasesOf[id] = r = new AliasList();
        for (; r.Seen < st.SlotLike.Count; r.Seen++)
        {
            int sk = st.SlotLike[r.Seen];
            if (sk != id && KeysMayAlias(st, id, sk)) r.Ids.Add(sk);
        }
        return r.Ids;
    }

    Dictionary<int, AliasList> _aliasesOfWrite = new();

    /// <summary>The read keys a write to slot-like key id may reach (other than itself), brought up to date the same way.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] List<int> ReadersOfWrite(State st, int id)
    {
        if (!_aliasesOfWrite.TryGetValue(id, out var r)) _aliasesOfWrite[id] = r = new AliasList();
        for (; r.Seen < st.ReadKeyList.Count; r.Seen++)
        {
            int rk = st.ReadKeyList[r.Seen];
            if (rk != id && KeysMayAlias(st, rk, id)) r.Ids.Add(rk);
        }
        return r.Ids;
    }

    static bool IsDelegateBase(MetadataType t) => t.GetNamespace() == "System" && t.GetName() is "Delegate" or "MulticastDelegate";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? Join(IdSet? a, IdSet? b)
    {
        if (a is not { } x || b is not { } y) return null;
        var u = Pool.Join(x, y);
        if (CapCount(u) > (_tokMode ? s_tokCap : s_cap)) { _capped = true; return null; }
        return NormalizePseudo(u);
    }
    bool _capped;

    /// <summary>Grows a variable; its readers (and, for a slot-like key, the readers of the keys it aliases) run again.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Write(State st, Var v, IdSet? add, Action<MethodDesc> enqueue)
    {
        if (_tokMode && s_siteHeap > 0 && !_inSiteStore && v.Kind == VarKind.Key && v.Key.Kind is KeyKind.Field or KeyKind.Elem && SiteKeyWorthy(v.Key)) WriteSite(st, v.Key, -1, add, enqueue);
        int id = VarId(st, v);
        var old = st.Sets[id];
        if (old == null) return;
        if (s_topRoots) _capped = false;
        var nw = Join(old, add);
        if (nw is { } ns && old is { } os && ns.Equals(os)) return;
        if (nw == null && s_whyTop != null && v.Key.ToString() is { } kn && kn.Contains(s_whyTop)) Console.Error.WriteLine($"typesets: {v.Kind} {kn} became unknown in {_curMethod} at {_curNode?.Op} {_curNode?.X} ({(add == null ? "the value is unknown" : add.Value.Count + " types joined to " + ((IdSet)old).Count)})");
        if (s_topRoots && nw == null && !_varTop.ContainsKey(id))
        {
            var oc = OperandCauses(_curNode);
            bool capHit = _capped;
            _varTop[id] = oc.Count > 0 ? NewCause("propagation", st.Vars[id].ToString() + " from " + _curMethod, oc) : NewCause(capHit ? "write-cap" : "write", st.Vars[id].ToString() + " by " + _curNode?.Op + " " + _curNode?.X + " in " + _curMethod);
        }
        st.Sets[id] = nw;
        Notify(st, id, enqueue);
        if (v.Kind == VarKind.Key && (v.Key.Kind is KeyKind.Slot or KeyKind.Elem || st.Escaped.Contains(id)))
            foreach (int rk in ReadersOfWrite(st, id)) Notify(st, rk, enqueue);
    }

    void TopRootsReport(State st)
    {
        var roots = new Dictionary<int, (Cause C, int Vars)>();
        int[] RootsOf(Cause c)
        {
            if (c.Roots != null) return c.Roots;
            if (c.From == null) return c.Roots = [c.Id];
            c.Roots = [];   // (a cycle of causes: its roots come from the rest)
            var set = new HashSet<int>();
            foreach (var f in c.From) foreach (int r in RootsOf(f)) set.Add(r);
            return c.Roots = [.. set];
        }
        var byId = new Dictionary<int, Cause>();
        void Collect(Cause c) { if (c.From == null) byId[c.Id] = c; else foreach (var f in c.From) if (f.Roots == null || true) { if (byId.ContainsKey(f.Id + 1_000_000_000)) continue; byId[f.Id + 1_000_000_000] = f; Collect(f); } }
        int topVars = 0, noRoot = 0;
        foreach (var (id, c) in _varTop)
        {
            topVars++;
            var rs = RootsOf(c);
            if (rs.Length == 0) { noRoot++; continue; }
            foreach (int r in rs) { Collect(c); roots[r] = roots.TryGetValue(r, out var e) ? (e.C, e.Vars + 1) : (byId.GetValueOrDefault(r) ?? null!, 1); }
        }
        // (the root causes themselves: found by walking each cause's From)
        var rootCause = new Dictionary<int, Cause>();
        var seen = new HashSet<Cause>();
        void Walk(Cause c) { if (!seen.Add(c)) return; if (c.From == null) rootCause[c.Id] = c; else foreach (var f in c.From) Walk(f); }
        foreach (var c in _varTop.Values) Walk(c);
        var ranked = roots.OrderByDescending(kv => kv.Value.Vars).ToList();
        int total = st.Vars.Count;
        Console.Error.WriteLine($"toproots: {topVars} unknown variables of {total}; {rootCause.Count} roots ({rootCause.Values.GroupBy(c => c.Kind).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count()).Aggregate("", (a, b) => a + (a == "" ? "" : ", ") + b)}); {noRoot} in a cause cycle only");
        long cum = 0;
        int rank = 0;
        foreach (var (rid, (_, vars)) in ranked.Take(60))
        {
            cum += vars; rank++;
            var rc = rootCause.GetValueOrDefault(rid);
            Console.Error.WriteLine($"toproots: #{rank} {vars} vars (cumulative covered by union not computed; sum {cum}) [{rc?.Kind}] {rc?.Desc}");
        }
        // (how many unknown variables the top n roots reach together)
        foreach (int n in new[] { 1, 5, 10, 20, 50 })
        {
            var top = ranked.Take(n).Select(r => r.Key).ToHashSet();
            int reached = _varTop.Values.Count(c => RootsOf(c).Any(top.Contains));
            Console.Error.WriteLine($"toproots: the top {n} roots reach {reached} of {topVars} unknown variables");
        }
    }

    static readonly string? s_whyTop = Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_WHYTOP") is { Length: > 0 } w ? w : null;
    static readonly bool s_noFieldEscapes = Environment.GetEnvironmentVariable("IL2WASM_NO_FIELD_ESCAPES") == "1";
    static readonly bool s_noParamFilter = Environment.GetEnvironmentVariable("IL2WASM_NO_PARAM_FILTER") == "1";

    /// <summary>A field's or a static's address reached what the solve cannot follow (an intrinsic's arithmetic, a span
    /// made over it, a pointer, a method whose address parameter is unknown): its memory may be read and written
    /// through references the solve cannot place, the Slot keys. From now on its reads see the Slots' stores and the
    /// Slot reads see its stores. IL2WASM_NO_FIELD_ESCAPES=1: every field and static is taken as escaped (the rule
    /// before: a field's read saw every Slot's stores of a type it can hold).</summary>
    void EscapeKeys(State st, IdSet? keys, Action<MethodDesc> enqueue)
    {
        if (keys is not { } ks) return;
        foreach (int k in ks.Items)
        {
            if (k == LocalKey) continue;
            var key = Keys[k];
            if (key.Kind is not (KeyKind.Field or KeyKind.Static)) continue;
            int id = VarId(st, new Var(VarKind.Key, null, 0, key));
            if (!st.Escaped.Add(id)) continue;
            // (it aliases the Slots now: its own alias list is made again, the Slots' writers' lists too, and it joins
            // the slot-like keys the Slot reads see; its readers and theirs run again)
            if (_aliasesOf.TryGetValue(id, out var own)) { own.Ids.Clear(); own.Seen = 0; }
            _aliasesOfWrite.Clear();
            st.SlotLike.Add(id);
            Notify(st, id, enqueue);
            foreach (int rk in ReadersOfWrite(st, id)) Notify(st, rk, enqueue);
        }
    }

    /// <summary>A byref operand of a node the solve follows: a read or a write through it, a call's argument (its
    /// address parameter), a return, a phi, a forward (Unsafe.As, AsRef), the reference-slot methods, a field's address
    /// inside the struct it names, a comparison. Any other use lets the address go where the solve cannot follow.</summary>
    bool Follows(MethodDesc m, Node n, int k)
    {
        switch (n.Op)
        {
            case Opc.LdInd or Opc.LdObj or Opc.InitObj when k == 0: return true;
            case Opc.StInd when k == 0: return true;
            case Opc.Phi or Opc.Ret or Opc.Cmp: return true;
            case Opc.LdFldA or Opc.LdFld when k == 0: return true;
            case Opc.StFld when k == 0: return true;
            // (a reference stored into a ref field: the field's address set takes it)
            case Opc.StFld when k == 1 && !s_noRefFields && n.X is FieldDesc rf && rf.FieldType is ByRefType: return true;
            case Opc.NewObj: return true;
            case Opc.Call when n.X is MethodDesc cm:
            {
                if (RefSlotApi(cm) != null && k == 0) return true;
                if (!IsIntrinsic(m, cm)) return true;
                if (cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && cm.GetName() is "As" or "AsRef" or "AreSame" or "IsNullRef") return true;
                return IntrinsicSignatures.WritesThroughFirstRef(cm) && k == 0;
            }
        }
        return false;
    }


    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? ReadVar(State st, Var v, MethodDesc reader)
    {
        int id = VarId(st, v);
        st.Readers[id].Add(ReaderState(reader));
        NoteRead(id);
        if (s_topRoots && st.Sets[id] == null) _readTops.Add(VarCause(st, id));
        return st.Sets[id];
    }

    bool? _anyUnsafeAs;
    readonly Dictionary<(MemKey, MemKey), bool> _aliasCache = new();

    /// <summary>A write to slot-like key w may reach what a read of key r sees (RefStores' rule, by types).</summary>
    bool KeysMayAlias(MemKey r, MemKey w)
    {
        if (_aliasCache.TryGetValue((r, w), out var known)) return known;
        return _aliasCache[(r, w)] = KeysMayAlias0(r, w);
    }

    Dictionary<long, bool> _aliasById = new();

    /// <summary>KeysMayAlias of two key variables, by their ids (an element store reaches elements only: no lookup).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] bool KeysMayAlias(State st, int rid, int wid)
    {
        MemKey r = st.Vars[rid].Key, w = st.Vars[wid].Key;
        if (w.Kind == KeyKind.Elem && r.Kind is KeyKind.Field or KeyKind.Static) return false;
        // (a field or a static and a Slot: the same memory only once the field's address escaped; two fields never)
        if (!s_noFieldEscapes)
        {
            bool rf = r.Kind is KeyKind.Field or KeyKind.Static, wf = w.Kind is KeyKind.Field or KeyKind.Static;
            if (rf && wf) return false;
            if (rf && w.Kind == KeyKind.Slot && !st.Escaped.Contains(rid)) return false;
            if (wf && r.Kind == KeyKind.Elem) return false;
        }
        long k = (long)rid << 32 | (uint)wid;
        if (_aliasById.TryGetValue(k, out var known)) return known;
        return _aliasById[k] = KeysMayAlias(r, w);
    }

    static readonly bool s_noAliasPairs = Environment.GetEnvironmentVariable("IL2WASM_NO_ALIAS_PAIRS") == "1";
    static readonly bool s_noArrayModel = Environment.GetEnvironmentVariable("IL2WASM_NO_ARRAY_MODEL") == "1";
    List<(TypeDesc From, TypeDesc To)>? _reinterpretations;

    List<(TypeDesc From, TypeDesc To)> Reinterpretations()
    {
        if (_reinterpretations != null) return _reinterpretations;
        var list = new List<(TypeDesc, TypeDesc)>();
        var seen = new HashSet<(TypeDesc, TypeDesc)>();
        var constructed = Constructed;
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
                foreach (var (from, to) in su.AliasedPairs)
                {
                    if (from.IsValueType || to.IsValueType || from.IsPointer || to.IsPointer || from.IsByRef || to.IsByRef) continue;
                    if (!seen.Add((from, to))) continue;
                    bool related = from.CanCastTo(to) || to.CanCastTo(from);
                    if (!related || !constructed.Any(c => c.CanCastTo(to))) list.Add((from, to));
                }
        return _reinterpretations = list;
    }

    static TypeDesc? ContainerOf(MemKey k) => k.Kind switch
    {
        KeyKind.Field or KeyKind.Static => ((FieldDesc)k.Target!).OwningType,
        KeyKind.Elem => ((TypeDesc)k.Target!).Context.GetArrayType((TypeDesc)k.Target!),
        _ => null,
    };

    bool ReinterpretAliases(MemKey r, MemKey w)
    {
        var list = Reinterpretations();
        if (list.Count == 0) return false;
        var cr = ContainerOf(r); var cw = ContainerOf(w);
        var casts = _host.DispatchDefs;
        bool Rel(TypeDesc? a, TypeDesc b) => a == null || casts.CanCast(a, b) || casts.CanCast(b, a);
        foreach (var (from, to) in list)
            if (Rel(cr, from) && Rel(cw, to) || Rel(cr, to) && Rel(cw, from)) return true;
        return false;
    }

    bool KeysMayAlias0(MemKey r, MemKey w)
    {
        if (r == w) return true;
        // (an element store writes elements only: a field read never sees one, but a read through a reference the solve
        // cannot place, a Slot, may be of an element: a span over an array)
        if (w.Kind == KeyKind.Elem && r.Kind is KeyKind.Field or KeyKind.Static) return false;
        var rt = r.Kind switch { KeyKind.Field or KeyKind.Static => ((FieldDesc)r.Target!).FieldType, KeyKind.Elem or KeyKind.Slot => (TypeDesc)r.Target!, _ => null };
        var wt = w.Kind is KeyKind.Field or KeyKind.Static ? ((FieldDesc)w.Target!).FieldType : (TypeDesc)w.Target!;
        if (rt == null) return false;
        if (rt == wt) return true;
        if (rt.IsValueType || wt.IsValueType || rt.IsPointer || wt.IsPointer || rt.IsByRef || wt.IsByRef) return false;
        _anyUnsafeAs ??= Methods.Items.Any(m => Summary(m) is { } su && su.Aliased.Count > 0);
        // (Unsafe.As: before, every reference key aliased every other once the program had one. Now only the keys of
        // the objects a reinterpretation joins: a view of an object as a class that no object has or no object of the
        // operand's type is, Array as RawData. A downcast to a type with instances is a cast the code trusts, as the
        // sets' flow through Unsafe.As does. IL2WASM_NO_ALIAS_PAIRS=1: the old rule)
        if (_anyUnsafeAs == true && (s_noAliasPairs || ReinterpretAliases(r, w))) return true;
        if (rt.IsInterface || wt.IsInterface || rt.IsObject || wt.IsObject || rt.IsGenericParameter || wt.IsGenericParameter) return true;
        var casts = _host.DispatchDefs;
        return casts.CanCast(rt, wt) || casts.CanCast(wt, rt);
    }

    /// <summary>A read of a key: the key's set and those of the slot-like keys that may alias it, kept to the types the
    /// read's static type admits.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? ReadKey(State st, MemKey k, TypeDesc? staticType, MethodDesc reader)
    {
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        st.Readers[id].Add(ReaderState(reader));
        NoteRead(id);
        if (st.ReadKeys.Add(id)) st.ReadKeyList.Add(id);
        IdSet? acc = st.Sets[id];
        if (s_topRoots && acc == null) _readTops.Add(VarCause(st, id));
        foreach (int s in AliasesOf(st, id))
        {
            if (acc == null) break;
            acc = Join(acc, st.Sets[s]);
            if (s_topRoots && acc == null) _readTops.Add(VarCause(st, s));
        }
        return Filter(acc, staticType);
    }

    /// <summary>The types of a set that a static type admits (all of it for object or no type).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? Filter(IdSet? s, TypeDesc? t)
    {
        // (unknown: every constructed type the static type admits, when they are few: the cone the static type gives)
        if (s == null) return ConeSet(t);
        if (s is not { } set || t == null || t.IsObject || set.IsEmpty) return s;
        var cone = ConeIds(t);
        var items = set.Items;
        int kept = 0;
        foreach (int i in items) if (Array.BinarySearch(cone, PseudoD(i)) >= 0) kept++;
        if (kept == items.Length) return s;
        var keep = new int[kept];
        int k = 0;
        foreach (int i in items) if (Array.BinarySearch(cone, PseudoD(i)) >= 0) keep[k++] = i;
        return Pool.OfSorted(keep);
    }

    Dictionary<TypeDesc, IdSet?> _coneSets = new();

    /// <summary>A static type's cone as a set, or null (no type, or more than Cap types).</summary>
    IdSet? ConeSet(TypeDesc? t)
    {
        if (t == null || t.IsObject || t.IsPointer || t.IsByRef || t.IsGenericParameter) return null;
        if (t.IsValueType) t = t.IsNullable ? t.Instantiation[0] : t;
        if (_coneSets.TryGetValue(t, out var r)) return r;
        var cone = t.IsValueType ? (Exact(t) is { } e ? e.Items.ToArray() : []) : UnknownConeIds(t);
        r = cone.Length > (_tokMode ? s_tokCap : s_cap) ? null : Pool.Of(cone);
        _coneSets[t] = r;
        return r;
    }

    Dictionary<TypeDesc, int>? _allIndex;

    readonly Dictionary<TypeDesc, IdSet?> _exact = new();

    IdSet? Exact(TypeDesc? t)
    {
        if (t == null) return null;
        if (t.IsNullable) t = t.Instantiation[0];
        if (_allIndex == null) { _allIndex = new(); for (int i = 0; i < _all!.Length; i++) _allIndex[_all[i]] = i; }
        if (_exact.TryGetValue(t, out var known)) return known;
        return _exact[t] = _allIndex.TryGetValue(t, out int x) ? Pool.Of(x) : null;
    }

    /// <summary>A field's or a static's key for the type sets: the field as instantiated (List&lt;int&gt;._items apart
    /// from List&lt;string&gt;._items), not its typical definition.</summary>
    static MemKey FKey(FieldDesc f) => new(f.IsStatic ? KeyKind.Static : KeyKind.Field, f);

    /// <summary>The key a field's, a static's or an element's address names, or null.</summary>
    static MemKey? AddressKeyOf(Node addr) => addr.Op switch
    {
        Opc.LdFldA or Opc.LdSFldA when addr.X is FieldDesc f => FKey(f),
        Opc.LdElemA when addr.A.Length > 0 && addr.A[0].Type is ArrayType at => MemKey.Elem(at.ElementType),
        _ => null,
    };

    // ---- holder keys (docs/design/SHIFT-5.md 2.3, 3.3). A reference field of a class that more than one constructed type holds is
    // split by the holder's exact type: a store x.f = v writes the key (f, h) for each exact type h x may be (the wild key when x's set
    // is unknown), and a read x.f reads those of x's set joined with the wild key, so the groups' hub of (f, h) holds only what was
    // stored into the f of an h. A method's own-parameter stores (this.f = p: a constructor, a setter, an Init method) are applied at
    // each call instead, with that call's receiver and argument (ParamStores), not in the body, where `this` and p are the union over
    // every caller. The field's own key (FKey) still takes every store, so the readers that ask it (FieldHolds, the threads' sharing)
    // see what they saw. The keys are the field's typical definition and the holder's type index: the canonical code of a generic class
    // (Container<__Canon, __Canon>) writes the key of the instantiated holder its receiver is, which is the one the groups read.
    // IL2WASM_NO_HOLDER_KEYS=1 (or the old IL2WASM_NO_CTOR_INIT=1): no field is split.
    static readonly bool s_noHolderKeys = Environment.GetEnvironmentVariable("IL2WASM_NO_HOLDER_KEYS") == "1" || Environment.GetEnvironmentVariable("IL2WASM_NO_CTOR_INIT") == "1";
    static readonly string? s_holderTrace = Environment.GetEnvironmentVariable("IL2WASM_HOLDER_TRACE") is { Length: > 0 } ht ? ht : null;
    readonly Dictionary<MethodDesc, (FieldDesc F, int P)[]> _paramStores = new();
    readonly Dictionary<FieldDesc, bool> _splitField = new();
    Dictionary<TypeDesc, int>? _holderCount;
    readonly Dictionary<(int, TypeDesc), bool> _holds = new();

    /// <summary>A method's own-parameter stores into its own object: (field, parameter number, this is 0) for each `StFld f [Arg 0, Arg p]`
    /// of its body whose field is split (<see cref="InitPatternField"/>). Applied at the method's calls (WriteParamStores) instead of in
    /// its body.</summary>
    (FieldDesc F, int P)[] ParamStores(MethodDesc m)
    {
        if (_paramStores.TryGetValue(m, out var r)) return r;
        var l = new List<(FieldDesc, int)>();
        if (!m.Signature.IsStatic && !m.OwningType.IsValueType && Covers(m) && HeldBody(m) is { } body)
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (IsParamStore(n) is { } ps && InitPatternField(ps.F) && !l.Contains(ps)) l.Add(ps);
        return _paramStores[m] = [.. l];
    }

    /// <summary>`StFld f [Arg 0, Arg p]` of a reference parameter p &gt; 0 into an instance field: (f, p); else null.</summary>
    static (FieldDesc F, int P)? IsParamStore(Node n) =>
        n.Op == Opc.StFld && n.X is FieldDesc f && !f.IsStatic && n.A.Length > 1 && n.A[0].Op == Opc.Arg && n.A[0].I == 0 && n.A[0].Kind == VK.Ref
        && n.A[1].Op == Opc.Arg && n.A[1].Kind == VK.Ref && n.A[1].I > 0 ? (f, (int)n.A[1].I) : null;

    /// <summary>The key of the field for the objects of one exact type (a constructed type's index), or for any (the wild key,
    /// int.MaxValue): the field's typical definition, so that every instantiation's code, canonical or not, names the same key for
    /// the same holder.</summary>
    internal static MemKey HolderKey(FieldDesc f, int typeIndex) => new(KeyKind.Field, f.GetTypicalFieldDefinition(), typeIndex == int.MaxValue ? int.MaxValue : typeIndex + 1);

    /// <summary>The field's keys are split by the holder's exact type: a reference field (not a struct, not a pointer) of a class that
    /// more than one constructed type holds, whose address is never taken and that reflection cannot set. (The name is the old one,
    /// "constructor init pattern", which Groups.cs asks to build one hub per holder type.)</summary>
    internal bool InitPatternField(FieldDesc f)
    {
        if (s_noHolderKeys || _tokMode) return false;
        if (_splitField.TryGetValue(f, out bool known)) return known;
        bool ok = false;
        string why = "";
        try
        {
            var typical = MemKey.Field(f);
            var ft = f.FieldType;
            if (f.IsStatic || f.OwningType.IsValueType || ft.IsValueType || ft.IsPointer || ft.IsByRef || ft.IsFunctionPointer) why = "not a reference field of a class";
            else if (f.OwningType is MetadataType ot && IsDelegateBase(ot)) why = "a delegate's field";
            else if (ReflectionSettable(f)) why = "reflection can set it";
            else if (StoreIdx.AddrFields.Contains(typical)) why = "its address is taken";
            else if (HolderCount(f.OwningType) < 2) why = "one holder type";
            else ok = true;
        }
        catch (Exception e) { ok = false; why = e.Message; }
        if (s_holderTrace != null && f.ToString()!.Contains(s_holderTrace, StringComparison.Ordinal)) Console.Error.WriteLine("holder: " + f + (ok ? " split, " + HolderCount(f.OwningType) + " holder types" : " not split: " + why));
        return _splitField[f] = ok;
    }

    /// <summary>The constructed classes that hold the fields of a class (any instantiation of its definition is among their bases).</summary>
    int HolderCount(TypeDesc owner)
    {
        if (_holderCount == null)
        {
            _holderCount = new();
            foreach (var t in _all!)
            {
                if (t.IsValueType || t is ArrayType || t.IsInterface) continue;
                for (var b = (TypeDesc?)t; b != null; b = b.BaseType)
                {
                    var d = b.GetTypeDefinition();
                    _holderCount[d] = _holderCount.GetValueOrDefault(d) + 1;
                }
            }
        }
        return _holderCount.GetValueOrDefault(owner.GetTypeDefinition());
    }

    /// <summary>The constructed type of this index has the field (its definition's class is among its bases): a store through a
    /// reinterpretation (Unsafe.As) to a type without it writes the wild key.</summary>
    bool HoldsField(int typeIndex, FieldDesc f)
    {
        if (typeIndex >= _all!.Length) return false;
        var owner = f.OwningType.GetTypeDefinition();
        if (_holds.TryGetValue((typeIndex, owner), out bool known)) return known;
        bool r = false;
        for (var b = (TypeDesc?)_all[typeIndex]; b != null && !r; b = b.BaseType) r = b.GetTypeDefinition() == owner;
        return _holds[(typeIndex, owner)] = r;
    }

    /// <summary>A store of a value set into a split field of the objects of a holder set: the key of each exact holder type, the wild key
    /// for an unknown holder set or a holder without the field.</summary>
    void WriteHolders(State st, FieldDesc f, IdSet? holders, IdSet? val, Action<MethodDesc> enqueue)
    {
        if (Real(holders) is not { } hs) { Write(st, new Var(VarKind.Key, null, 0, HolderKey(f, int.MaxValue)), val, enqueue); return; }
        foreach (int h in hs.Items) Write(st, new Var(VarKind.Key, null, 0, HoldsField(h, f) ? HolderKey(f, h) : HolderKey(f, int.MaxValue)), val, enqueue);
    }

    /// <summary>A read of a split field through objects of a holder set: the wild key and the key of each exact holder type.</summary>
    IdSet? ReadHolders(State st, FieldDesc f, IdSet holders, TypeDesc? staticType, MethodDesc reader)
    {
        IdSet? acc = ReadKey(st, HolderKey(f, int.MaxValue), staticType, reader);
        foreach (int h in Real(holders).Items) { if (acc == null) break; if (HoldsField(h, f)) acc = Join(acc, ReadKey(st, HolderKey(f, h), staticType, reader)); }
        return acc;
    }

    /// <summary>A store in a body: `StFld f [x, v]` of a split field writes the holder keys of x's set, unless it is one of the method's own
    /// parameter stores, which its calls apply (a method something outside the IR may call applies them here too: its `this` is unknown,
    /// so the wild key).</summary>
    void WriteFieldHolders(State st, MethodDesc m, Node n, Func<Node, IdSet?> of, Action<MethodDesc> enqueue)
    {
        if (n.X is not FieldDesc f || n.A.Length < 2 || n.A[1].Kind != VK.Ref || !InitPatternField(f)) return;
        if (IsParamStore(n) is { } ps && !_externalParams!.Contains(m) && ParamStores(m).Contains(ps)) return;
        WriteHolders(st, f, n.A[0].Kind == VK.Ref ? of(n.A[0]) : null, of(n.A[1]), enqueue);
    }

    /// <summary>A call's parameter stores: each own-parameter store of the callee goes to the keys of the receiver's exact types (newobj:
    /// the allocated type; a virtual call: the receiver's types that dispatch to this target) with this call's argument.</summary>
    void WriteParamStores(State st, Node n, MethodDesc target, IdSet? holders, int argShift, Action<MethodDesc> enqueue, Func<Node, IdSet?> of)
    {
        if (s_noHolderKeys || _tokMode) return;
        var stores = ParamStores(target);
        if (stores.Length == 0) return;
        foreach (var (f, p) in stores)
        {
            int ai = p + argShift;
            if (ai < 0 || ai >= n.A.Length || n.A[ai].Kind != VK.Ref) continue;
            WriteHolders(st, f, holders, of(n.A[ai]), enqueue);
        }
    }

    /// <summary>The receiver types of a virtual call that dispatch to one of its targets (null: unknown, or no receiver set).</summary>
    IdSet? DispatchedTo(MethodDesc slot, MethodDesc target, IdSet? receivers)
    {
        if (Real(receivers) is not { } rs) return null;
        var keep = new List<int>();
        foreach (int i in rs.Items) if (_host.Resolve(TypeOfId(i), slot) == target) keep.Add(i);
        return keep.Count == rs.Count ? rs : Pool.Of(keep);
    }

    // IL2WASM_NO_REF_FIELDS=1: a ref field (Span<T>._reference) has no address set: what a load of it points at is unknown, as before.
    static readonly bool s_noRefFields = Environment.GetEnvironmentVariable("IL2WASM_NO_REF_FIELDS") == "1";
    static readonly bool s_noElementAddresses = Environment.GetEnvironmentVariable("IL2WASM_NO_ELEMENT_ADDRESSES") == "1";

    /// <summary>An array element's address the solve can place (IL2WASM_NO_ELEMENT_ADDRESSES=1: none, the rule before):
    /// MemoryMarshal.GetArrayDataReference&lt;T&gt;(T[]) is element 0 of the array, Elem(T). Its IL goes through
    /// Array.RawData's byte field, whose key no element read sees, so a write through it was missed by the element
    /// reads (seen only through the Slot keys that field's escape joins). Null: not one.</summary>
    IdSet? ElementAddress(MethodDesc m, Node a, MethodDesc cm, State st, Dictionary<int, IdSet?> addrs)
    {
        if (s_noElementAddresses) return null;
        if (IsArrayDataReference(cm) is { } et) return Pool.Of(Keys.Intern(MemKey.Elem(et)));
        if (!s_noElementArithmetic && ElementArithmetic(m, cm) && a.A.Length > 0 && IsRef(a.A[0]) && AddrOf(m, a.A[0], st, addrs) is { } inner)
        {
            // (the address of an [InlineArray] struct field moved on to one of its elements, which the compiler writes as
            // Unsafe.Add(ref Unsafe.As<TBuffer, TElement>(ref buffer), i): the struct's one declared field, whichever element)
            if (!s_noInlineArrays && InlineElements(inner) is { } ie) return ie;
        }
        return null;
    }

    static readonly bool s_noElementArithmetic = Environment.GetEnvironmentVariable("IL2WASM_NO_ELEMENT_ARITHMETIC") == "1";

    /// <summary>Unsafe.Add, Subtract, AddByteOffset and SubtractByteOffset on a ref T (intrinsics or calls): of an address that
    /// is only array elements, the same arrays' elements (an array is one block; a field's address moved on could be
    /// another field's, so only elements). IL2WASM_NO_ELEMENT_ARITHMETIC=1: unknown, as before.</summary>
    bool ElementArithmetic(MethodDesc m, MethodDesc cm) => cm.OwningType is MetadataType { } ut && ut.GetName() == "Unsafe" && ut.GetNamespace() == "System.Runtime.CompilerServices"
        && cm.GetName() is "Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset" && cm.Signature.Length == 2 && cm.Signature[0] is ByRefType;

    static readonly bool s_noInlineArrays = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_ARRAY_KEYS") == "1";

    /// <summary>Every key of the set is an array element or the field of a struct marked [InlineArray] (one declared field, repeated
    /// Length times): the keys of the elements they name (an element's own; the struct's declared field for the field), else null.</summary>
    IdSet? InlineElements(IdSet keys)
    {
        if (keys.IsEmpty) return null;
        var ids = new List<int>();
        foreach (int k in keys.Items)
        {
            if (k == LocalKey) return null;
            var key = Keys[k];
            if (key.Kind == KeyKind.Elem) { ids.Add(k); continue; }
            if (key.Kind != KeyKind.Field || key.Target is not FieldDesc f || f.IsStatic || f.FieldType is not MetadataType { IsValueType: true, IsInlineArray: true } st) return null;
            FieldDesc? only = null;
            foreach (var x in st.GetFields()) { if (x.IsStatic) continue; if (only != null) return null; only = x; }
            if (only == null || Kinds.Of(only.FieldType) != VK.Ref) return null;
            ids.Add(Keys.Intern(FKey(only)));
        }
        return Pool.Of(ids);
    }

    bool OnlyElements(IdSet s)
    {
        if (s.IsEmpty) return false;
        foreach (int k in s.Items) if (k == LocalKey || Keys[k].Kind != KeyKind.Elem && !(!s_noLocalKeys && IsLocalVarKey(Keys[k]))) return false;
        return true;
    }

    /// <summary>MemoryMarshal.GetArrayDataReference&lt;T&gt;(T[]): T; else null.</summary>
    static TypeDesc? IsArrayDataReference(MethodDesc cm) =>
        cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.GetName() == "GetArrayDataReference" && cm.Signature.Length == 1 && cm.Signature[0] is ArrayType
        && cm.OwningType is MetadataType { } t && t.GetName() == "MemoryMarshal" && t.GetNamespace() == "System.Runtime.InteropServices" ? cm.Instantiation[0] : null;

    // IL2WASM_LOCAL_KEYS=1 (off by default: it did not split the component, and is not gated): a frame variable whose address is taken is unknown (one key for every frame, reads of it Top), as before.
    static readonly bool s_noLocalKeys = Environment.GetEnvironmentVariable("IL2WASM_LOCAL_KEYS") != "1";
    readonly Dictionary<int, TypeDesc?> _localTypes = new();

    /// <summary>The key of a frame variable whose address is taken (Var, the method, the slot): what is stored through its address
    /// goes there, and a load of the variable, or a read through its address, reads it with the fields of its type and the slots of the
    /// type read (a store through an address the solve could not place goes to the slots).</summary>
    int LocalVarKey(MethodDesc m, int slot, TypeDesc? type)
    {
        int id = Keys.Intern(new MemKey(KeyKind.Var, m, slot));
        if (!_localTypes.ContainsKey(id)) _localTypes[id] = type;
        return id;
    }

    static bool IsLocalVarKey(MemKey k) => k.Kind == KeyKind.Var && k.Target != null;

    readonly Dictionary<TypeDesc, FieldDesc[]> _refFieldsOf = new();
    FieldDesc[] RefFieldsOf(TypeDesc t)
    {
        if (_refFieldsOf.TryGetValue(t, out var r)) return r;
        var l = new List<FieldDesc>();
        var seen = new HashSet<TypeDesc>();
        void Walk(TypeDesc x)
        {
            if (!x.IsValueType || x is not MetadataType mt || !seen.Add(x)) return;
            foreach (var fd in mt.GetFields())
            {
                if (fd.IsStatic) continue;
                if (fd.FieldType.IsValueType) Walk(fd.FieldType);
                else if (Il2Wasm.IL.Ir.Kinds.Counted(fd.FieldType)) l.Add(fd);
            }
        }
        Walk(t);
        return _refFieldsOf[t] = [.. l];
    }

    /// <summary>A read of a frame variable's key: the key, the reference fields of the variable's type (a field's address names the
    /// field's own key, not the variable's), and the slots of the type read.</summary>
    IdSet? ReadLocal(State st, int keyId, TypeDesc? readType, TypeDesc? staticType, MethodDesc reader)
    {
        IdSet? acc = ReadKey(st, Keys[keyId], staticType, reader);
        if (acc != null && _localTypes.TryGetValue(keyId, out var lt) && lt != null)
            foreach (var fd in RefFieldsOf(lt)) { acc = Join(acc, ReadKey(st, FKey(fd), staticType, reader)); if (acc == null) break; }
        if (acc != null)
        {
            if (readType == null) return null;
            acc = Join(acc, ReadKey(st, MemKey.Slot(readType), staticType, reader));
        }
        return acc;
    }

    int _localKey = -1;
    /// <summary>The key id that stands for the method's own frame variables (a LocA): writes through it are the
    /// variable's, whose reads are unknown already.</summary>
    int LocalKey => _localKey >= 0 ? _localKey : _localKey = Keys.Intern(MemKey.Var(-1));

    static bool IsRef(Node n) => n.Kind == VK.Ptr && n.Type is ByRefType;
    static bool HasByRef(Node n) { foreach (var a in n.A) if (IsRef(a)) return true; return false; }

    /// <summary>A reference's address set: the key ids it may point at, or null (unknown: a raw pointer, address
    /// arithmetic, an intrinsic it does not know).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? AddrOf(MethodDesc m, Node a, State st, Dictionary<int, IdSet?> addrs)
    {
        if (addrs.TryGetValue(a.Id, out var known))
        {
            // (a memoised address: the variables it read count as the asking node's reads too)
            if (_addrDeps.TryGetValue(a.Id, out var deps)) foreach (int d in deps) NoteRead(d);
            return known;
        }
        var mine = new List<int>();
        _addrCollect.Add(mine);
        IdSet? r;
        switch (a.Op)
        {
            case Opc.LdFldA or Opc.LdSFldA or Opc.LdElemA when AddressKeyOf(a) is { } k: r = Pool.Of(Keys.Intern(k)); break;
            case Opc.LocA: r = s_noLocalKeys ? Pool.Of(LocalKey) : Pool.Of(LocalVarKey(m, (int)a.I, (a.Type as ByRefType)?.ParameterType)); break;
            // (a ref field's value: the addresses stored into that field, whichever span or struct holds it)
            case Opc.LdFld when !s_noRefFields && IsRef(a) && a.X is FieldDesc rf && rf.FieldType is ByRefType: r = ReadVar(st, new Var(VarKind.Key, null, 0, FKey(rf)), m); break;
            case Opc.Arg when IsRef(a): r = ReadVar(st, new Var(VarKind.AddrParam, m, (int)a.I, default), m); break;
            case Opc.Call when a.X is MethodDesc cm && IsRef(a) && ElementAddress(m, a, cm, st, addrs) is { } ea: r = ea; break;
            case Opc.Call when a.X is MethodDesc cm && IsRef(a):
            {
                var su = Summary(m);
                if (IsIntrinsic(m, cm))
                    // (Unsafe.As<TFrom, TTo>(ref), Unsafe.AsRef: the same place, seen as another type)
                    r = cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && cm.GetName() is "As" or "AsRef" && a.A.Length == 1 && IsRef(a.A[0]) ? AddrOf(m, a.A[0], st, addrs) : null;
                else r = (CallKind)a.Sub == CallKind.Direct ? ReadVar(st, new Var(VarKind.AddrRet, cm, 0, default), m) : null;
                break;
            }
            case Opc.Phi when IsRef(a):
            {
                addrs[a.Id] = IdSet.Empty; // (a cycle through phis: what the others add)
                IdSet? acc = IdSet.Empty;
                foreach (var x in a.A) { acc = JoinAddr(acc, AddrOf(m, x, st, addrs)); if (acc == null) break; }
                r = acc;
                break;
            }
            default: r = null; break;
        }
        addrs[a.Id] = r;
        _addrCollect.RemoveAt(_addrCollect.Count - 1);
        _addrDeps[a.Id] = mine;
        if (_addrCollect.Count > 0) _addrCollect[^1].AddRange(mine);
        return r;
    }

    /// <summary>The join of address sets (no cap: keys are few).</summary>
    IdSet? JoinAddr(IdSet? a, IdSet? b) => a is { } x && b is { } y ? Pool.Join(x, y) : null;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void WriteAddr(State st, Var v, IdSet? add, Action<MethodDesc> enqueue)
    {
        int id = VarId(st, v);
        var old = st.Sets[id];
        // (into a parameter or a result whose addresses are unknown: what it gets goes where the solve cannot follow)
        if (old == null) { if (!s_noFieldEscapes) EscapeKeys(st, add, enqueue); return; }
        if (s_topRoots) _capped = false;
        var nw = Join(old, add);
        if (nw is { } ns && old is { } os && ns.Equals(os)) return;
        if (s_topRoots && nw == null && !_varTop.ContainsKey(id)) _varTop[id] = NewCause("addr-unknown", st.Vars[id].ToString() + " by " + _curNode?.Op + " " + _curNode?.X + " of " + (_curNode != null && _curNode.A.Length > 0 ? _curNode.A[0].Op + " " + _curNode.A[0].X + (_curNode.A[0].A.Length > 0 ? " <- " + _curNode.A[0].A[0].Op + " " + _curNode.A[0].A[0].X : "") : "") + " in " + _curMethod);
        st.Sets[id] = nw;
        Notify(st, id, enqueue);
    }

    /// <summary>A variable grew: its readers run again, from the nodes that read it.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Notify(State st, int id, Action<MethodDesc> enqueue)
    {
        // (a reader with a variable changed already is queued: a method's Changed is emptied only when it runs)
        foreach (var rs in st.Readers[id])
            if (rs.Changed.Add(id) && rs.Changed.Count == 1) enqueue(rs.Method);
    }

    /// <summary>A read through a reference: the keys it may point at (unknown for a frame variable), or the slots of
    /// its type when its address set is unknown.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? ReadThrough(MethodDesc m, Node addr, TypeDesc? staticType, State st, Dictionary<int, IdSet?> addrs)
    {
        if (AddrOf(m, addr, st, addrs) is { } keys)
        {
            IdSet? acc = IdSet.Empty;
            foreach (int k in keys.Items) { if (k == LocalKey) return null; acc = Join(acc, !s_noLocalKeys && IsLocalVarKey(Keys[k]) ? ReadLocal(st, k, (addr.Type as ByRefType)?.ParameterType, staticType, m) : ReadKey(st, Keys[k], staticType, m)); if (acc == null) break; }
            return acc;
        }
        return addr.Type is ByRefType br ? ReadKey(st, MemKey.Slot(br.ParameterType), staticType, m) : null;
    }

    /// <summary>A store through a reference.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void WriteThrough(MethodDesc m, Node addr, Node value, State st, Dictionary<int, IdSet?> addrs, Func<Node, IdSet?> of, Action<MethodDesc> enqueue)
    {
        if (value.Kind != VK.Ref) return;
        if (AddrOf(m, addr, st, addrs) is { } keys)
        {
            foreach (int k in keys.Items) if (k != LocalKey) { Write(st, new Var(VarKind.Key, null, 0, Keys[k]), of(value), enqueue); st.WrittenThrough.Add(VarId(st, new Var(VarKind.Key, null, 0, Keys[k]))); }
            return;
        }
        // (a method's [RawStores] contract, the trust boundary: "frame", a caller's frame variable whose address it was
        // handed, which the type sets read as unknown already; "elements", an array's element. IL2WASM_NO_RAW_STORES=1:
        // no contract, every such store into the slots of its type)
        var into = s_noRawStores ? null : RawStoresOf(m);
        if (into is "frame" or "modeled") return;
        if (s_slotsTrace && addr.Type is ByRefType sb && of(value) == null) Console.Error.WriteLine($"typesets: unknown into {(into == "elements" ? "Elem" : "Slot")} {sb.ParameterType} from {m} (address {addr.Op} {addr.X})");
        if (addr.Type is ByRefType br) { var wk = new Var(VarKind.Key, null, 0, into == "elements" ? MemKey.Elem(br.ParameterType) : MemKey.Slot(br.ParameterType)); Write(st, wk, of(value), enqueue); st.WrittenThrough.Add(VarId(st, wk)); }
        // (a raw pointer: RawRefStore made every slot unknown)
    }

    static readonly bool s_noRawStores = Environment.GetEnvironmentVariable("IL2WASM_NO_RAW_STORES") == "1";
    readonly Dictionary<MethodDesc, string?> _rawStores = new();

    /// <summary>A method's [Il2Wasm.Runtime.RawStores] contract ("elements", "frame"), or null (docs/TRUST-BOUNDARY.md: the
    /// methods that carry one).</summary>
    string? RawStoresOf(MethodDesc m)
    {
        if (_rawStores.TryGetValue(m, out var r)) return r;
        r = m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod em && Internal.TypeSystem.Ecma.MetadataExtensions.GetDecodedCustomAttribute(em, "Il2Wasm.Runtime", "RawStoresAttribute") is { } a
            && a.FixedArguments.Length == 1 && a.FixedArguments[0].Value is string into && into is "elements" or "frame" or "modeled" ? into : null;
        // (dotnet/runtime's MethodBaseInvoker.CheckArguments, not a file of this repository: its span copyOfParameters is
        // over a local, a stack-allocated struct or stackalloc memory in every caller, never a field)
        if (r == null && m.GetName() == "CheckArguments" && m.OwningType is MetadataType mbi && mbi.GetName() == "MethodBaseInvoker" && mbi.GetNamespace() == "System.Reflection") r = "elements";
        return _rawStores[m] = r;
    }

    /// <summary>A method's values between its evaluations, by Node.Id: they only grow, so a later evaluation
    /// recomputes only the nodes that read a variable that grew, and what uses them.</summary>
    sealed class MethodState
    {
        /// <summary>A reference value's slot (1-based, 0: none) in Local, Has and UserStart, by Node.Id.</summary>
        public int[] Dense = [];
        public IdSet?[] Local = [];
        public bool[] Has = [];
        public Dictionary<int, MethodDesc[]>? Targets;
        /// <summary>A value's users: its operands' users, and a stored variable's loads for the value stored.</summary>
        public Node[] Users = [];
        public int[] UserStart = [];
        /// <summary>The nodes (ids) that read each solve variable.</summary>
        public readonly Dictionary<int, List<Node>> Reads = new();
        public readonly Dictionary<int, List<Node>> SlotStores = new();
        public readonly HashSet<int> Taken = [];
        public List<Block> Blocks = [];
        public readonly HashSet<int> Changed = [];
        public MethodSummary? Summary;
        public HashSet<MethodDesc>? Intrinsics;
        public MethodDesc Method = null!;
    }

    readonly Dictionary<MethodDesc, MethodState> _methodStates = new();
    // (an evaluation's scratch, kept between them: the flags are cleared as they are used)
    readonly Dictionary<int, IdSet?> _addrs = new();
    readonly Queue<Node> _work = new();
    readonly List<Node> _sinks = [];
    bool[] _queued = [], _isSink = [];
    long _tBuild, _tValue, _tTargets, _tLoop, _tSinks, _tStore, _nValue, _nTargets, _nVisits, _nSinks, _nIds;
    MethodState? _curState;
    Node? _curNode;
    // (the variables each memoised address read, and the addresses being worked out)
    readonly Dictionary<int, List<int>> _addrDeps = new();
    readonly List<List<int>> _addrCollect = [];
    static readonly bool s_slotsTrace = s_typeSetsTrace && Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_SLOTS") == "1";
    static readonly string? s_bodyDump = s_typeSetsTrace && Environment.GetEnvironmentVariable("IL2WASM_TYPESETS_DUMP") is { Length: > 0 } d ? d : null;

    /// <summary>The call of cm in m is one of m's intrinsics (by the method state's set while m is evaluated).</summary>
    bool IsIntrinsic(MethodDesc m, MethodDesc cm)
    {
        if (_curState is { } cs && _curMethod == m) return cs.Intrinsics?.Contains(cm) ?? cs.Summary?.Intrinsics.Contains(cm) ?? false;
        return Summary(m)?.Intrinsics.Contains(cm) ?? false;
    }
    MethodDesc? _curMethod;

    /// <summary>The state of a method that reads a variable (the one being evaluated).</summary>
    MethodState ReaderState(MethodDesc reader) => _curState is { } cs && _curMethod == reader ? cs : _methodStates[reader];

    /// <summary>Notes that the node being computed read a variable (it runs again when the variable grows).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void NoteRead(int id)
    {
        if (_curState == null || _curNode == null) return;
        if (_addrCollect.Count > 0) _addrCollect[^1].Add(id);
        if (!_curState.Reads.TryGetValue(id, out var l)) _curState.Reads[id] = l = [];
        // (a node reading the variable again in a row is noted once; one run again later may be noted twice, which
        // costs a push the queue drops)
        if (l.Count == 0 || l[^1] != _curNode) l.Add(_curNode);
    }

    /// <summary>One method's values, to their local fixed point, and what they flow into: the whole body the first time,
    /// then only the nodes that read a variable that grew, what uses their values, and the sinks among them.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Evaluate(MethodDesc m, Body body, State st, Action<MethodDesc> enqueue)
    {
        bool first = !_methodStates.TryGetValue(m, out var ms);
        long tq0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int count = body.ValueCount + 1;
        _nIds += count;
        if (first)
        {
            ms = _methodStates[m] = new MethodState
            {
                Dense = new int[count], Summary = Summary(m), Method = m, Intrinsics = Summary(m) is { Intrinsics.Count: > 8 } isu ? [.. isu.Intrinsics] : null,
            };
            foreach (var bl in body.Blocks) foreach (var n in bl.Code) if (n.Op == Opc.LocA) ms.Taken.Add((int)n.I);
            ms.Blocks = Reachable(body);
            // the users of each reference value (only those change): its operands' users, and for a value stored into a
            // variable that variable's loads; counted, then laid out by value (UserStart[id] .. UserStart[id + 1])
            Dictionary<int, List<Node>>? varLds = null;
            var dense = ms.Dense;
            int nRef = 0;
            foreach (var bl in ms.Blocks)
            {
                foreach (var n in bl.Phis) if (n.Kind == VK.Ref) dense[n.Id] = ++nRef;
                foreach (var n in bl.Code) if (n.Kind == VK.Ref) dense[n.Id] = ++nRef;
            }
            ms.Local = new IdSet?[nRef];
            ms.Has = new bool[nRef];
            var start = ms.UserStart = new int[nRef + 1];
            // (a value of a block that cannot run never changes: its users are not kept)
            void Count(Node n)
            {
                foreach (var x in n.A) if (x.Kind == VK.Ref && dense[x.Id] > 0) start[dense[x.Id]]++;
                if (n.Op == Opc.VarSt && n.A.Length > 0 && n.A[0].Kind == VK.Ref) { if (!ms.SlotStores.TryGetValue((int)n.I, out var l)) ms.SlotStores[(int)n.I] = l = []; l.Add(n.A[0]); }
                if (n.Op == Opc.VarLd) { varLds ??= new(); if (!varLds.TryGetValue((int)n.I, out var l)) varLds[(int)n.I] = l = []; l.Add(n); }
            }
            foreach (var bl in ms.Blocks) { foreach (var n in bl.Phis) Count(n); foreach (var n in bl.Code) Count(n); }
            if (varLds != null)
                foreach (var (slot, stores) in ms.SlotStores)
                    if (varLds.TryGetValue(slot, out var lds))
                        foreach (var v in stores) if (dense[v.Id] > 0) start[dense[v.Id]] += lds.Count;
            for (int i = 1; i <= nRef; i++) start[i] += start[i - 1];
            var users = ms.Users = new Node[start[nRef]];
            var fill = new int[nRef];
            void Fill(Node n) { foreach (var x in n.A) if (x.Kind == VK.Ref && dense[x.Id] is > 0 and var d) users[start[d - 1] + fill[d - 1]++] = n; }
            foreach (var bl in ms.Blocks) { foreach (var n in bl.Phis) Fill(n); foreach (var n in bl.Code) Fill(n); }
            if (varLds != null)
                foreach (var (slot, stores) in ms.SlotStores)
                    if (varLds.TryGetValue(slot, out var lds))
                        foreach (var v in stores) if (dense[v.Id] is > 0 and var d) foreach (var ld in lds) users[start[d - 1] + fill[d - 1]++] = ld;
        }
        _tBuild += System.Diagnostics.Stopwatch.GetTimestamp() - tq0;
        var local = ms!.Local;
        var has = ms.Has;
        var dn = ms.Dense;
        var addrs = _addrs;
        addrs.Clear();
        _addrDeps.Clear();
        IdSet? Of(Node v) => v.Op == Opc.LdNull ? IdSet.Empty : v.Id < dn.Length && dn[v.Id] is > 0 and var d && has[d - 1] ? local[d - 1] : IdSet.Empty;
        Func<Node, IdSet?> of = Of;
        _curState = ms; _curMethod = m;
        var work = _work;
        if (_queued.Length < count) { _queued = new bool[count * 2]; _isSink = new bool[count * 2]; }
        var queued = _queued;
        var isSink = _isSink;
        var sinks = _sinks;
        sinks.Clear();
        // (only a reference value or a virtual call computes anything here, and only a store, a return, an allocation or a
        // call flows into a variable: the others are neither run nor sunk)
        void Push(Node n) { if (!queued[n.Id] && (n.Kind == VK.Ref || n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct)) { queued[n.Id] = true; work.Enqueue(n); } }
        void Sink(Node n) { if (!isSink[n.Id] && (n.Op is Opc.StFld or Opc.StSFld or Opc.StElem or Opc.StInd or Opc.Ret or Opc.NewObj or Opc.Call || !s_noFieldEscapes && HasByRef(n))) { isSink[n.Id] = true; sinks.Add(n); } }
        if (first)
            foreach (var bl in ms.Blocks)
            {
                foreach (var n in bl.Phis) { Push(n); Sink(n); }
                foreach (var n in bl.Code) { Push(n); Sink(n); }
            }
        else
        {
            foreach (int id in ms.Changed) if (ms.Reads.TryGetValue(id, out var ns)) foreach (var n in ns) { Push(n); Sink(n); }
        }
        ms.Changed.Clear();
        var su = ms.Summary;
        while (work.Count > 0)
        {
            var n = work.Dequeue();
            queued[n.Id] = false; _nVisits++;
            bool changed = false;
            if (n.Kind == VK.Ref)
            {
                _curNode = n;
                // (unknown: the static type's cone when it is small)
                _nValue++;
                if (s_topRoots) { _readTops.Clear(); _capped = false; }
                var v0 = Value(m, body, n, st, of, ms, addrs);
                var v = v0 ?? ConeSet(n.Type);
                if (s_topRoots)
                {
                    if (v == null)
                    {
                        var from = new List<Cause>(_readTops);
                        foreach (var a in n.A) if (a.Kind == VK.Ref && _nodeTop.TryGetValue((m, a.Id), out var ac)) from.Add(ac);
                        _nodeTop[(m, n.Id)] = NewCause(from.Count > 0 ? "node-propagation" : _capped ? "node-cap" : "node", m + ": " + n.Op + " " + n.X + (n.Type != null ? " : " + n.Type : ""), from);
                    }
                    else _nodeTop.Remove((m, n.Id));
                }
                int di = dn[n.Id] - 1;
                if (!has[di] || !Same(local[di], v)) { local[di] = v; has[di] = true; changed = true; }
            }
            if (n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct && n.X is MethodDesc vm && !IsIntrinsic(m, vm))
            {
                // (a virtual call's targets over its receiver's set: what reads their results and gets its arguments)
                _nTargets++;
                var t = TargetsOver(vm, n.A.Length > 0 ? n.A[0] : null, of).ToArray();
                var ot = ms.Targets != null && ms.Targets.TryGetValue(n.Id, out var otv) ? otv : null;
                if (ot == null || !ot.SequenceEqual(t)) { (ms.Targets ??= new())[n.Id] = t; Sink(n); if (!changed && n.Kind == VK.Ref && ot != null) { Push(n); } }
            }
            if (changed) for (int k = ms.UserStart[dn[n.Id] - 1], e = ms.UserStart[dn[n.Id]]; k < e; k++) { var u = ms.Users[k]; Push(u); Sink(u); }
            if (changed) Sink(n);
        }
        _curNode = null;
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        _tLoop += ts - tq0;
        _nSinks += sinks.Count;
        foreach (var n in sinks) { _curNode = n; isSink[n.Id] = false; Sinks(m, n, st, of, enqueue, addrs); }
        _curNode = null;
        _curState = null;
        _tSinks += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
        if (s_bodyDump is { } dm && m.ToString()!.Contains(dm, StringComparison.Ordinal))
        {
            Console.Error.WriteLine("typesets: body of " + m + ": " + body.Dump());
            for (int i = 0; i < count; i++)
                if (dn[i] > 0 && has[dn[i] - 1]) Console.Error.WriteLine("typesets:   v" + i + " = " + (local[dn[i] - 1] is { } x ? "{" + string.Join(", ", x.Items.ToArray().Select(t => _all![t].ToString())) + "}" : "unknown"));
        }
    }

    /// <summary>The blocks that can run: from the entry and the handlers of the tries reached, past the branches on
    /// Generics.Implements, IsNullable and IsEnum, which lowering decides from the instantiation (IlCompiler.cs) and
    /// the constant propagation does not.</summary>
    static List<Block> Reachable(Body body)
    {
        var seen = new HashSet<Block>();
        var work = new Stack<Block>();
        work.Push(body.Blocks[0]);
        while (work.Count > 0)
        {
            var b = work.Pop();
            if (!seen.Add(b)) continue;
            foreach (var h in Ownership.ExceptionSuccs(b)) work.Push(h);
            if (b.Term is { Op: Opc.BrIf } br && br.A.Length > 0 && ConstOf(br.A[0]) is long c && b.Succs.Count == 2) { work.Push(c != 0 ? b.Succs[0] : b.Succs[1]); continue; }
            foreach (var x in b.Succs) work.Push(x);
        }
        // (a handler's entry, finally and fault ones too, comes in through ExceptionSuccs of its try's blocks; a
        // finally's end goes on to its leave targets, which the try's own leaves reach already)
        // (in the body's own order: the passes are faster)
        return body.Blocks.Where(seen.Contains).ToList();
    }

    /// <summary>An i32 the instantiation decides: Generics.IsNullable, IsEnum, Implements, constants, == and != of
    /// them; else null.</summary>
    static long? ConstOf(Node n)
    {
        switch (n.Op)
        {
            case Opc.Const when n.Kind == VK.I32: return n.I;
            case Opc.Cmp when n.A.Length == 2 && ConstOf(n.A[0]) is long a && ConstOf(n.A[1]) is long b:
                return (CmpOp)n.Sub switch { CmpOp.Eq => a == b ? 1 : 0, CmpOp.Ne => a != b ? 1 : 0, _ => null };
            case Opc.Call when n.X is MethodDesc m && m.OwningType is MetadataType g && g.GetName() == "Generics" && g.GetNamespace() == "Il2Wasm.Runtime" && m.HasInstantiation:
            {
                var t = m.Instantiation[0];
                switch (m.GetName())
                {
                    case "IsNullable": return t.IsNullable ? 1 : 0;
                    case "IsEnum": return t.IsEnum ? 1 : 0;
                    case "Implements" when n.A.Length > 0 && n.A[0].Op == Opc.LdStr && n.A[0].X is string name && name.LastIndexOf('.') is > 0 and var dot:
                        if (m.Context.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(name[..dot]), System.Text.Encoding.UTF8.GetBytes(name[(dot + 1)..]), throwIfNotFound: false) is not MetadataType gi) return null;
                        try { return t.CanCastTo(gi.MakeInstantiatedType(t)) ? 1 : 0; } catch (Exception) { return null; }
                }
                return null;
            }
        }
        return null;
    }

    static readonly bool s_noStringCtorResult = Environment.GetEnvironmentVariable("IL2WASM_NO_STRING_CTOR_RESULT") == "1";
    // ---- the site heap (prototype, IL2WASM_SITE_HEAP=N): in the token solve, a field or element read and written through
    // objects that are all site tokens of types with at most N sites sees only those objects' own slots (and what was written
    // through an object it cannot place: the wild variable), not every object of the type. Soundness holes of the prototype: a
    // constructor's `this` starts empty (an object made without a site is not followed).
    static readonly int s_siteHeap = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_SITE_HEAP"), out int sh) ? sh : 0;
    bool _inSiteStore;
    MethodDesc? _siteReader;

    /// <summary>The set holds only site tokens of types with at most N sites.</summary>
    bool SitePrecise(IdSet? r)
    {
        if (r is not { } set || set.IsEmpty || _tokByType == null) return false;
        foreach (int i in set.Items)
        {
            if (i < _tokN) return false;
            int ti = _tokType[i - _tokN];
            if (_tokByType[ti] is not { } l || l.Count > s_siteHeap) return false;
        }
        return true;
    }

    /// <summary>The key's own slots are all the solve knows of it: not escaped (its reads see no Slot writes), not written by raw stores,
    /// not a delegate's field.</summary>
    bool SiteKeyOk(State st, MemKey k, int uid) =>
        !st.Escaped.Contains(uid) && !st.RawRefStore && !(k.Kind == KeyKind.Field && k.Target is FieldDesc fd && fd.OwningType is MetadataType ot && IsDelegateBase(ot));

    /// <summary>What an object's slot (a field, or the elements of an array) holds, by its site token: null result: the key's own set (the
    /// token has no slots of its own).</summary>
    internal bool TokSlotHolds(int tok, MemKey k, out IdSet? set)
    {
        if (CloneSlotHolds(tok, k, out set)) return true;
        if (s_siteHeap <= 0 || !SiteTokensSolved || !SiteKeyWorthy(k)) return false;
        using var _ = new TokScope(this);
        if (_ts is not { } st || tok < _tokN || !SitePrecise(Pool.Of(tok))) return false;
        int uid = VarId(st, new Var(VarKind.Key, null, 0, k));
        if (!SiteKeyOk(st, k, uid)) return false;
        set = Join(st.Sets[VarId(st, new Var(VarKind.Site, null, tok, k))], st.Sets[VarId(st, new Var(VarKind.Site, null, -1, k))]);
        return true;
    }

    internal static bool SiteHeapOn => s_siteHeap > 0;

    /// <summary>A key that gets slots of its own per site: an imprecise one, a field or an element declared object, an interface or an abstract
    /// class (what it holds is not told by its type). The others keep the one shared key (the prototype gave every key slots and ran out
    /// of memory on the self-compile). IL2WASM_SITE_ALL_KEYS=1: all, as the prototype did.</summary>
    static readonly bool s_siteAllKeys = Environment.GetEnvironmentVariable("IL2WASM_SITE_ALL_KEYS") == "1";
    static bool SiteKeyWorthy(MemKey k)
    {
        if (s_siteAllKeys) return true;
        TypeDesc? t = k.Kind == KeyKind.Field && k.Target is FieldDesc fd ? fd.FieldType : k.Kind == KeyKind.Elem ? k.Target as TypeDesc : null;
        return t != null && !t.IsValueType && (t.IsObject || t.IsInterface || t is MetadataType { IsAbstract: true });
    }

    void WriteSite(State st, MemKey k, int token, IdSet? add, Action<MethodDesc> enqueue)
    {
        bool was = _inSiteStore;
        _inSiteStore = true;
        try { Write(st, new Var(VarKind.Site, null, token, k), add, enqueue); }
        finally { _inSiteStore = was; }
    }

    /// <summary>A read through a receiver of site tokens: those tokens' slots and the wild writes; null: not precise (the key's set).</summary>
    sealed class SiteRead { public IdSet? Value; }
    readonly SiteRead _siteRead = new();

    SiteRead? ReadSite(State st, MemKey k, Node? recv, Func<Node, IdSet?> of, MethodDesc reader)
    {
        if (!_tokMode || s_siteHeap <= 0 || recv == null || recv.Kind != VK.Ref || !SiteKeyWorthy(k)) return null;
        var r = of(recv);
        if (!SitePrecise(r)) return null;
        int uid = VarId(st, new Var(VarKind.Key, null, 0, k));
        if (!SiteKeyOk(st, k, uid)) { st.Readers[uid].Add(ReaderState(reader)); return null; }
        st.Readers[uid].Add(ReaderState(reader));
        IdSet? acc = st.Sets[VarId(st, new Var(VarKind.Site, null, -1, k))];
        foreach (int t in r!.Value.Items)
        {
            int sid = VarId(st, new Var(VarKind.Site, null, t, k));
            st.Readers[sid].Add(ReaderState(reader));
            acc = Join(acc, st.Sets[sid]);
            if (acc == null) break;
        }
        st.Readers[VarId(st, new Var(VarKind.Site, null, -1, k))].Add(ReaderState(reader));
        _siteRead.Value = acc;
        return _siteRead;
    }

    static readonly bool s_noPassThrough = Environment.GetEnvironmentVariable("IL2WASM_NO_PASS_THROUGH") == "1";
    readonly Dictionary<MethodDesc, int[]?> _passThrough = new();

    /// <summary>The parameters a method may return as they came in (the leaves of its Ret operands that are Arg nodes, through phis),
    /// or null: none, or the method is not analyzed (a call's result is then the method's return set). The rest of what it returns is
    /// its RetOther variable (Ret, index 1). A call's result is the actual arguments' sets for these parameters (this call's, not every
    /// caller's) and what the method returns of its own: the one-call-site context of docs/MEMORY-IR.md 6.3 where the result is a
    /// parameter. IL2WASM_NO_PASS_THROUGH=1: off.</summary>
    int[]? PassThrough(MethodDesc m)
    {
        if (s_noPassThrough) return null;
        if (_passThrough.TryGetValue(m, out var r)) return r;
        r = null;
        if (Covers(m) && HeldBody(m) is { } body)
        {
            var ps = new SortedSet<int>();
            bool refs = false;
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.Ret && n.A.Length > 0 && n.A[0].Kind == VK.Ref)
                    {
                        refs = true;
                        CollectArgs(n.A[0], ps, new HashSet<Node>());
                    }
            if (refs && ps.Count > 0) r = [.. ps];
        }
        return _passThrough[m] = r;
    }

    static void CollectArgs(Node v, SortedSet<int> ps, HashSet<Node> seen)
    {
        if (!seen.Add(v)) return;
        if (v.Op == Opc.Arg && v.Kind == VK.Ref) ps.Add((int)v.I);
        else if (v.Op == Opc.Phi) foreach (var a in v.A) CollectArgs(a, ps, seen);
    }

    /// <summary>The leaves of a returned value that are not parameters (through phis): what the method returns of its own.</summary>
    static IEnumerable<Node> OtherLeaves(Node v)
    {
        var seen = new HashSet<Node>();
        var stack = new Stack<Node>();
        stack.Push(v);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!seen.Add(x)) continue;
            if (x.Op == Opc.Arg && x.Kind == VK.Ref) continue;
            if (x.Op == Opc.Phi) { foreach (var a in x.A) stack.Push(a); continue; }
            yield return x;
        }
    }

    /// <summary>What a call of `target` returns at this call node: the method's own returns (RetOther) and the arguments given for the
    /// parameters it passes through, where it has a pass-through summary; else its return set.</summary>
    IdSet? CallResult(State st, MethodDesc caller, MethodDesc target, Node call, Func<Node, IdSet?> of)
    {
        // (a direct call of a method with fresh results, in the token solve: this call's own tokens, not the method's)
        if (CallTokens(caller, call) is { } toks && (call.X == target || call.Op == Opc.NewObj))
        {
            var ps0 = PassThrough(target);
            if (ps0 == null || ps0.All(p => p < call.A.Length && call.A[p].Kind == VK.Ref))
            {
                var acc0 = Join(ReadVar(st, new Var(VarKind.Ret, target, 2, default), caller), Pool.Of(toks));
                if (ps0 != null) foreach (int p in ps0) { acc0 = Join(acc0, of(call.A[p])); if (acc0 == null) break; }
                return acc0;
            }
        }
        if (PassThrough(target) is { } ps && ps.All(p => p < call.A.Length && call.A[p].Kind == VK.Ref))
        {
            var acc = ReadVar(st, new Var(VarKind.Ret, target, 1, default), caller);
            foreach (int p in ps) { acc = Join(acc, of(call.A[p])); if (acc == null) break; }
            return acc;
        }
        return ReadVar(st, new Var(VarKind.Ret, target, 0, default), caller);
    }

    static bool Same(IdSet? a, IdSet? b) => a is { } x ? b is { } y && x.Equals(y) : b == null;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? Value(MethodDesc m, Body body, Node n, State st, Func<Node, IdSet?> of, MethodState ms, Dictionary<int, IdSet?> addrs)
    {
        switch (n.Op)
        {
            case Opc.LdNull: return IdSet.Empty;
            case Opc.LdStr: return _tokMode && LiteralToken(n) is int lt ? Pool.Of(lt) : Exact(n.Type);
            // (a type object is CoreLib's RuntimeType for the type)
            case Opc.TypeOf: return Exact(_all![0].Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false));
            case Opc.NewArr: return _tokMode && SiteToken(m, n) is int at0 ? Pool.Of(at0) : Exact(n.Type);
            case Opc.Box: return _tokMode && SiteToken(m, n) is int bt0 ? Pool.Of(bt0) : Exact(n.X as TypeDesc ?? n.Type);
            // (string's constructors are static factories that return the string: what they return, not any string)
            case Opc.NewObj when n.X is MethodDesc sctor && !s_noStringCtorResult && _host.ConstructorTarget(sctor) is { } stgt && stgt != sctor && !stgt.OwningType.IsValueType && stgt.Signature.ReturnType.IsString:
                return CallResult(st, m, stgt, n, of);
            case Opc.NewObj when n.X is MethodDesc ctor: return _tokMode && SiteToken(m, n) is int nt0 ? Pool.Of(nt0) : DelegateCreated(n, of) ?? Exact(ctor.OwningType);
            // (as its static type admits, as a key's read is: a parameter of type char[] holds no Array[] whatever the
            // callers' sets say, Unsafe.As's results among them; IL2WASM_NO_PARAM_FILTER=1: unfiltered)
            case Opc.Arg: return s_noParamFilter ? ReadVar(st, new Var(VarKind.Param, m, (int)n.I, default), m) : Filter(ReadVar(st, new Var(VarKind.Param, m, (int)n.I, default), m), n.Type);
            case Opc.Phi:
            {
                IdSet? acc = IdSet.Empty;
                foreach (var a in n.A) { acc = Join(acc, of(a)); if (acc == null) break; }
                return acc;
            }
            case Opc.VarLd:
            {
                int slot = (int)n.I;
                // (a variable whose address is taken, or a parameter's own storage: unknown)
                bool taken = ms.Taken.Contains(slot);
                if (taken && s_noLocalKeys || body.Vars[slot].ArgIndex >= 0) return null;
                IdSet? acc = IdSet.Empty;
                if (ms.SlotStores.TryGetValue(slot, out var stores)) foreach (var x in stores) { acc = Join(acc, of(x)); if (acc == null) break; }
                if (taken && acc != null) { var vt = body.Vars[slot].Type; acc = Join(acc, ReadLocal(st, LocalVarKey(m, slot, vt), vt, n.Type, m)); }
                return acc;
            }
            case Opc.CastClass or Opc.IsInst when n.X is TypeDesc ct: return Filter(of(n.A[0]), ct);
            case Opc.LdFld when n.X is FieldDesc f && !_tokMode && n.A.Length > 0 && n.A[0].Kind == VK.Ref && InitPatternField(f) && of(n.A[0]) is { } recvSet:
                return ReadHolders(st, f, recvSet, n.Type, m);
            case Opc.LdFld when n.X is FieldDesc f:
            {
                var fieldRead = ReadSite(st, FKey(f), n.A.Length > 0 ? n.A[0] : null, of, m) is { } sr ? Filter(sr.Value, n.Type) : ReadKey(st, FKey(f), n.Type, m);
                // (a field read through an address a reinterpreting call made, `Unsafe.As<T, VolatileObject>(ref location).Value`: the field named is the helper's, the memory
                // is the ref's, so what is read is also what the location it names holds, the stores' own provenance)
                if (fieldRead != null && n.A.Length > 0 && n.A[0].Kind != VK.Ref && n.Kind == VK.Ref && !Borrows.NoProvenance)
                    foreach (var pk in MethodSummary.Provenance(n.A[0]))
                    {
                        fieldRead = Join(fieldRead, ReadKey(st, pk, n.Type, m));
                        if (fieldRead == null) break;
                    }
                return fieldRead;
            }
            case Opc.LdSFld when n.X is FieldDesc sf: return ReadKey(st, FKey(sf), n.Type, m);
            // (a record's field-writing thunk reads the value it stores from args[0]: SetValueInternal's value, Memory/ReflectWrites.cs)
            case Opc.LdElem when n.A.Length > 1 && n.A[0].Op == Opc.Arg && n.A[0].I == 1 && ConstOf(n.A[1]) == 0 && FieldThunkValue(m) is { } tv: return Filter(ReadVar(st, new Var(VarKind.Param, tv.Method, tv.Param, default), m), n.Type);
            case Opc.LdElem when n.A.Length > 0 && n.A[0].Type is ArrayType at: return CloneRead(st, MemKey.Elem(at.ElementType), n.A[0], of, m) is { } cer ? Filter(cer.Value, n.Type) : ReadSite(st, MemKey.Elem(at.ElementType), n.A[0], of, m) is { } er ? Filter(er.Value, n.Type) : ReadKey(st, MemKey.Elem(at.ElementType), n.Type, m);
            case Opc.LdInd or Opc.LdObj when n.A.Length > 0: return ReadThrough(m, n.A[0], n.Type, st, addrs);
            // (a string.FastAllocateString call in the token solve: its site's token)
            case Opc.Call when _tokMode && SiteToken(m, n) is int st0 && n.X is MethodDesc sfa && IsTakeOfNewString(n): return Pool.Of(st0);
            case Opc.Call when n.X is MethodDesc cm:
            {
                // (Interlocked.Exchange/CompareExchange and Volatile.Read of a reference, whatever their IL does with
                // addresses: the slot's value)
                if (RefSlotApi(cm) is "exchange" or "read" && n.A.Length > 0 && IsRef(n.A[0])) return ReadThrough(m, n.A[0], n.Type, st, addrs);
                if (!s_noArrayModel && ArraysApi(cm) == "get" && n.A.Length > 0 && !InCopySlow(m)) return BoxedElements(st, of(n.A[0]), m);
                if (!s_noReflectRules && !_tokMode && IsBorrowObject(cm) && ReflectBorrow(st, m) is { } rb) return rb.Set;
                var su = Summary(m);
                if (IsIntrinsic(m, cm))
                {
                    if (MethodSummary.NewByName(cm, n) is { } made) return Exact(made.OwningType);
                    if (MethodSummary.NewTraps(cm, n)) return IdSet.Empty;
                    if (cm.GetName() == "As" && cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && n.A.Length == 1) return of(n.A[0]);
                    // (Interlocked.Exchange / CompareExchange of a reference: the slot's old value)
                    if (IntrinsicSignatures.WritesThroughFirstRef(cm) && n.A.Length > 0) return ReadThrough(m, n.A[0], n.Type, st, addrs);
                    return null;
                }
                // (a delegate's Invoke: what the methods its exact types were made over return; Top for a type made in a way the creation sites do not show)
                if (!_dlgDynamic && cm.OwningType.IsDelegate && Il2Wasm.IL.Lower.IlCompiler.IsDelegateInvoke(cm) && n.A.Length > 0 && n.A[0].Kind == VK.Ref && Real(of(n.A[0])) is { } drs)
                {
                    IdSet? dacc = IdSet.Empty;
                    foreach (int di in drs.Items)
                    {
                        var dtyp = TypeOfId(di);
                        if (_dlgUnknown.Contains(dtyp) || !_dlgMethods.TryGetValue(dtyp, out var dms)) { dacc = null; break; }
                        foreach (var dmm in dms) { dacc = Join(dacc, ReadVar(st, new Var(VarKind.Ret, dmm, 0, default), m)); if (dacc == null) break; }
                        if (dacc == null) break;
                    }
                    if (dacc != null) return Filter(dacc, n.Type);
                }
                if ((CallKind)n.Sub == CallKind.Direct) return DelegateCombined(cm, n, of, s_noParamFilter ? CallResult(st, m, cm, n, of) : Filter(CallResult(st, m, cm, n, of), n.Type));
                // (a virtual call: the results of the targets over the receiver's types)
                IdSet? acc = IdSet.Empty;
                foreach (var t in TargetsOver(cm, n.A.Length > 0 ? n.A[0] : null, of)) { acc = Join(acc, CallResult(st, m, t, n, of)); if (acc == null) break; }
                return acc;
            }
            default: return null;
        }
    }

    // IL2WASM_NO_REFLECT_RULES=1: Rt.Borrow<object> in the reflection argument unpacking and in ValueType's field-by-field walks is unknown, as before.
    static readonly bool s_noReflectRules = Environment.GetEnvironmentVariable("IL2WASM_NO_REFLECT_RULES") == "1";

    static readonly HashSet<string> s_dbg = new();
    static bool IsBorrowObject(MethodDesc cm) => cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.Instantiation[0].IsObject && cm.GetName() == "Borrow"
        && cm.OwningType is MetadataType { } rt && rt.GetName() == "Rt" && rt.GetNamespace() == "Il2Wasm.Runtime";

    IdSet? _valueBoxes;
    List<FieldDesc>? _structRefFields;

    /// <summary>The objects Rt.Borrow&lt;object&gt; makes of raw words where the runtime walks values it has no types for, by the walk:
    /// Meta.ArgsFrom (the arguments of a reflection call: a value as a box of any value type, a reference as the object[] it came
    /// from held it) and ValueType.DefaultEquals / GetHashCode (a reference field of a struct: what any struct's reference fields
    /// hold). Null: not one of these.</summary>
    sealed class Reflected { public IdSet? Set; }
    Reflected? ReflectBorrow(State st, MethodDesc m)
    {
        if (m.OwningType is not MetadataType { } ot) return null;
        string name = m.GetName();
        if (ot.GetName() == "Meta" && ot.GetNamespace() == "Il2Wasm.Runtime" && name == "ArgsFrom")
        {
            _valueBoxes ??= Pool.Of(Enumerable.Range(0, _all!.Length).Where(i => _all[i].IsValueType));
            return new Reflected { Set = Join(_valueBoxes, ReadKey(st, MemKey.Elem(_all![0].Context.GetWellKnownType(WellKnownType.Object)), null, m)) };
        }
        if (ot.GetName() == "ValueType" && ot.GetNamespace() == "System" && name is "DefaultEquals" or "GetHashCode")
        {
            if (_structRefFields == null)
            {
                var seen = new HashSet<TypeDesc>();
                var l = new List<FieldDesc>();
                void Walk(TypeDesc t)
                {
                    if (!t.IsValueType || t is not MetadataType mt || !seen.Add(t)) return;
                    foreach (var f in mt.GetFields())
                    {
                        if (f.IsStatic) continue;
                        if (f.FieldType.IsValueType) Walk(f.FieldType);
                        else if (Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType)) l.Add(f);
                    }
                }
                foreach (var t in _all!) Walk(t);
                _structRefFields = l;
            }
            IdSet? acc = IdSet.Empty;
            foreach (var f in _structRefFields) { acc = Join(acc, ReadKey(st, FKey(f), f.FieldType, m)); if (acc == null) break; }
            return new Reflected { Set = acc };
        }
        return null;
    }

    /// <summary>Il2WasmArrays.GetBoxed / SetBoxed (Array.GetValue, SetValue and Array.Copy's slow path), whose element
    /// accesses are raw: "get", "set" or null. The type sets model them by the array types they are given, element
    /// key to element key, instead of a store of an unknown value into every reference element (IL2WASM_NO_ARRAY_MODEL=1: the
    /// old way).</summary>
    readonly Dictionary<MethodDesc, string?> _arraysApi = new();
    string? ArraysApi(MethodDesc m)
    {
        if (_arraysApi.TryGetValue(m, out var r)) return r;
        r = m.OwningType is MetadataType t && t.GetName() == "Il2WasmArrays" && t.GetNamespace() == "Il2Wasm.Runtime" && m.Signature.IsStatic
            ? m.GetName() switch
            {
                "GetBoxed" when m.Signature.Length == 2 => "get",
                "SetBoxed" when m.Signature.Length == 3 => "set",
                // (the copy of elements between arrays that may be of different reference types: FastCopy, CopySlow)
                "FastCopy" when m.Signature.Length == 5 && m.Signature[0].ToString()!.Contains("ObjectHandleOnStack") => "copy",
                _ => null,
            }
            : null;
        return _arraysApi[m] = r;
    }

    /// <summary>The slow path of Array.Copy, whose GetBoxed and SetBoxed take the arrays of every call of Array.Copy: its
    /// flows are modeled at those calls instead (ArrayCopyOperands), so that a copy of Nodes to Nodes does not put Nodes
    /// into an object[] another call copies strings into.</summary>
    static bool InCopySlow(MethodDesc m) => m.GetName() == "CopySlow" && m.OwningType is MetadataType t && t.GetName() == "Array" && t.GetNamespace() == "System";

    /// <summary>The source and destination array operands of a call of Array.Copy, ConstrainedCopy or CopyTo from outside
    /// System.Array, or null.</summary>
    (Node Src, Node Dst)? ArrayCopyOperands(MethodDesc caller, MethodDesc cm, Node call)
    {
        string name = cm.GetName();
        static bool IsArrayType(TypeDesc x) => x is MetadataType pt && pt.GetName() == "Array" && pt.GetNamespace() == "System";
        (Node, Node)? ops = null;
        if (name is "Copy" or "ConstrainedCopy" && cm.Signature.IsStatic && cm.OwningType is MetadataType t && IsArrayType(t))
        {
            int first = -1, second = -1;
            for (int i = 0; i < cm.Signature.Length && i < call.A.Length; i++)
                if (IsArrayType(cm.Signature[i])) { if (first < 0) first = i; else if (second < 0) second = i; }
            if (first >= 0 && second >= 0) ops = (call.A[first], call.A[second]);
        }
        // (ICollection.CopyTo(Array, int) and Array.CopyTo: the receiver's elements into the argument)
        else if (name == "CopyTo" && !cm.Signature.IsStatic && cm.Signature.Length == 2 && IsArrayType(cm.Signature[0]) && call.A.Length >= 2) ops = (call.A[0], call.A[1]);
        // (a public overload that hands its own parameters on: modeled at its callers, whose operands are exact)
        if (ops is { } o && o.Item1.Op == Opc.Arg && o.Item2.Op == Opc.Arg && caller.OwningType is MetadataType ct && IsArrayType(ct)) return null;
        return ops;
    }

    /// <summary>What GetBoxed gives from arrays of these exact types: a reference element's key, a box of a value element's
    /// type. Unknown arrays: unknown.</summary>
    IdSet? BoxedElements(State st, IdSet? arrays, MethodDesc reader)
    {
        if (Real(arrays) is not { } set) return null;
        IdSet? acc = IdSet.Empty;
        foreach (int i in set.Items)
        {
            if (TypeOfId(i) is not ArrayType at) return null;
            var e = at.ElementType;
            if (e.IsPointer || e.IsByRef || e.IsFunctionPointer) return null;
            acc = Join(acc, e.IsValueType ? Exact(e) : ReadElemsExact(st, e, reader));
            if (acc == null) return null;
        }
        return acc;
    }

    /// <summary>SetBoxed(array, pos, value): the value goes into the element key of each array type the array can be, kept to
    /// what the element admits (the store is checked at run time).</summary>
    void ModelSetBoxed(State st, IdSet? arrays, IdSet? value, Action<MethodDesc> enqueue)
    {
        void Put(TypeDesc e, IdSet? v)
        {
            var k = new Var(VarKind.Key, null, 0, MemKey.Elem(e));
            Write(st, k, Filter(v, e), enqueue);
            st.WrittenThrough.Add(VarId(st, k));
        }
        if (Real(arrays) is not { } set) { Put(_all![0].Context.GetWellKnownType(WellKnownType.Object), value); return; }
        foreach (int i in set.Items)
        {
            if (TypeOfId(i) is not ArrayType at) { Put(_all[0].Context.GetWellKnownType(WellKnownType.Object), value); continue; }
            if (at.ElementType.IsValueType || at.ElementType.IsPointer || at.ElementType.IsByRef) continue;
            Put(at.ElementType, value);
        }
    }

    /// <summary>The memory keys a byref parameter of a method may point at, once the sets are solved (Var(-1): a frame
    /// variable of some caller). Null: not solved or unknown.</summary>
    internal IReadOnlyList<MemKey>? AddrParamKeys(MethodDesc m, int index)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (_externalParams!.Contains(m)) return null;
        if (!st.Ids.TryGetValue(new Var(VarKind.AddrParam, m, index, default), out int id)) return [];
        if (st.Sets[id] is not { } set) return null;
        return set.Items.ToArray().Select(k => Keys[k]).ToArray();
    }

    /// <summary>CopyElements(src, si, dst, di, n, size): the elements of the source arrays' types go into the destination arrays' element
    /// keys (kept to what each admits). Unknown arrays: any element may go into any reference array.</summary>
    void ModelCopyElements(State st, IdSet? from, IdSet? to, MethodDesc reader, Action<MethodDesc> enqueue)
    {
        var obj = _all![0].Context.GetWellKnownType(WellKnownType.Object);
        void Put(TypeDesc e, IdSet? v)
        {
            var k = new Var(VarKind.Key, null, 0, MemKey.Elem(e));
            Write(st, k, Filter(v, e), enqueue);
            st.WrittenThrough.Add(VarId(st, k));
        }
        if (Real(from) is not { } src || Real(to) is not { } dst) { Put(obj, null); return; }
        foreach (int j in dst.Items)
        {
            if (TypeOfId(j) is not ArrayType dt) { Put(obj, null); continue; }
            if (dt.ElementType.IsValueType || dt.ElementType.IsPointer || dt.ElementType.IsByRef) continue;
            foreach (int i in src.Items)
            {
                if (TypeOfId(i) is not ArrayType stt) continue;
                if (stt.ElementType.IsPointer || stt.ElementType.IsByRef) continue;
                // (a value element goes into a reference array as its box)
                if (stt.ElementType.IsValueType) { Put(dt.ElementType, Exact(stt.ElementType)); continue; }
                Put(dt.ElementType, ReadElemsExact(st, stt.ElementType, reader));
            }
        }
    }

    /// <summary>The memory keys the byref a method returns may point at (Var(-1): a frame variable). Null: not solved or unknown.</summary>
    internal IReadOnlyList<MemKey>? AddrRetKeys(MethodDesc m)
    {
        if (!TypeSetsSolved || _ts is not { } st || !Covers(m)) return null;
        if (!st.Ids.TryGetValue(new Var(VarKind.AddrRet, m, 0, default), out int id)) return [];
        if (st.Sets[id] is not { } set) return null;
        return set.Items.ToArray().Select(k => Keys[k]).ToArray();
    }

    /// <summary>The library's reference-slot methods: "exchange" (Interlocked.Exchange, CompareExchange: read the old
    /// value, maybe store the new one), "read" (Volatile.Read), "write" (Volatile.Write), or null.</summary>
    readonly Dictionary<MethodDesc, string?> _refSlot = new();
    string? RefSlotApi(MethodDesc m) { if (!_refSlot.TryGetValue(m, out var r)) _refSlot[m] = r = RefSlotApi0(m); return r; }

    static string? RefSlotApi0(MethodDesc m)
    {
        if (m.OwningType is not MetadataType t || t.GetNamespace() != "System.Threading" || m.Signature.Length == 0 || m.Signature[0] is not ByRefType br || Kinds.Of(br.ParameterType) != VK.Ref) return null;
        return (t.GetName(), m.GetName()) switch
        {
            ("Interlocked", "Exchange" or "CompareExchange") => "exchange",
            ("Volatile", "Read") => "read",
            ("Volatile", "Write") => "write",
            _ => null,
        };
    }

    /// <summary>A virtual call's targets over its receiver's set (the static type's when the set is unknown).</summary>
    IEnumerable<MethodDesc> TargetsOver(MethodDesc slot, Node? receiver, Func<Node, IdSet?> of)
    {
        var rs = receiver != null && receiver.Kind == VK.Ref ? Real(of(receiver)) : null;
        if (rs is not { } set) return Targets(slot, receiver?.Kind == VK.Ref ? receiver.Type : null);
        if (_targetsOver.TryGetValue((slot, set), out var known)) return known;
        var r = new HashSet<MethodDesc>();
        foreach (int i in set.Items) if (_host.Resolve(TypeOfId(i), slot) is { } impl) r.Add(impl);
        return _targetsOver[(slot, set)] = r.OrderBy(x => StableKey.Of(x), StringComparer.Ordinal).ToArray();
    }

    // (a slot's targets over a receiver set: the same for every call that asks)
    readonly Dictionary<(MethodDesc, IdSet), MethodDesc[]> _targetsOver = new();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Sinks(MethodDesc m, Node n, State st, Func<Node, IdSet?> of, Action<MethodDesc> enqueue, Dictionary<int, IdSet?> addrs)
    {
        void Key(MemKey k, Node v, Node? recv = null)
        {
            if (v.Kind != VK.Ref) return;
            if (_tokMode && s_siteHeap > 0 && recv != null && k.Kind is KeyKind.Field or KeyKind.Elem && SiteKeyWorthy(k))
            {
                var val = of(v);
                var r = of(recv);
                _inSiteStore = true;
                try { Write(st, new Var(VarKind.Key, null, 0, k), val, enqueue); } finally { _inSiteStore = false; }
                if (SitePrecise(r)) foreach (int t in r!.Value.Items) WriteSite(st, k, t, val, enqueue);
                else WriteSite(st, k, -1, val, enqueue);
                return;
            }
            if (CloneStore(st, m, n, k, v, recv, of, enqueue)) return;
            Write(st, new Var(VarKind.Key, null, 0, k), of(v), enqueue);
        }
        if (!s_noFieldEscapes)
            for (int k = 0; k < n.A.Length; k++)
                if (IsRef(n.A[k]) && !Follows(m, n, k)) EscapeKeys(st, AddrOf(m, n.A[k], st, addrs), enqueue);
        void Args(MethodDesc target, Node call, int skip, IdSet? self)
        {
            if (self != null || skip == 1 && call.Op == Opc.NewObj) Write(st, new Var(VarKind.Param, target, 0, default), self, enqueue);
            for (int i = 0; i < call.A.Length; i++)
            {
                if (call.A[i].Kind == VK.Ref) { Write(st, new Var(VarKind.Param, target, i + skip, default), of(call.A[i]), enqueue); }
                else if (IsRef(call.A[i])) WriteAddr(st, new Var(VarKind.AddrParam, target, i + skip, default), AddrOf(m, call.A[i], st, addrs), enqueue);
            }
        }
        switch (n.Op)
        {
            case Opc.StFld when !s_noRefFields && n.X is FieldDesc rf && rf.FieldType is ByRefType && n.A.Length > 1 && IsRef(n.A[1]): WriteAddr(st, new Var(VarKind.Key, null, 0, FKey(rf)), AddrOf(m, n.A[1], st, addrs), enqueue); break;
            case Opc.StFld when n.X is FieldDesc f && n.A.Length > 1: Key(FKey(f), n.A[1], n.A[0]); WriteFieldHolders(st, m, n, of, enqueue); break;
            case Opc.StSFld when n.X is FieldDesc sf && n.A.Length > 0: Key(FKey(sf), n.A[0]); break;
            case Opc.StElem when n.A.Length > 2:
                Key(n.A[0].Type is ArrayType at ? MemKey.Elem(at.ElementType) : MemKey.Slot(n.A[2].Type ?? _all![0].Context.GetWellKnownType(WellKnownType.Object)), n.A[2], n.A[0].Type is ArrayType ? n.A[0] : null);
                break;
            case Opc.StInd when n.A.Length > 1 && n.A[1].Kind == VK.Ref: WriteThrough(m, n.A[0], n.A[1], st, addrs, of, enqueue); break;
            case Opc.Ret when n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                Write(st, new Var(VarKind.Ret, m, 0, default), of(n.A[0]), enqueue);
                // (a method that returns some of its parameters: what else it returns, apart from them: PassThrough)
                if (PassThrough(m) is { } pt) foreach (var leaf in OtherLeaves(n.A[0])) Write(st, new Var(VarKind.Ret, m, 1, default), of(leaf), enqueue);
                // (in the token solve, apart from the fresh allocations, whose tokens are each call's own: FreshInfo)
                if (_tokMode && FreshInfo(m) is { } fi) foreach (var leaf in OtherLeaves(n.A[0])) if (!fi.Leaves.Contains(leaf)) Write(st, new Var(VarKind.Ret, m, 2, default), of(leaf), enqueue);
                break;
            case Opc.Ret when n.A.Length > 0 && IsRef(n.A[0]): WriteAddr(st, new Var(VarKind.AddrRet, m, 0, default), AddrOf(m, n.A[0], st, addrs), enqueue); break;
            case Opc.NewObj when n.X is MethodDesc ctor:
            {
                var target = _host.ConstructorTarget(ctor);
                // (string's constructors are static methods: the arguments shift down)
                if (target != ctor) { Args(target, n, 0, null); CloneCall(st, m, n, of, enqueue); }
                else { Args(target, n, 1, _tokMode && SiteToken(m, n) is int nt1 ? Pool.Of(nt1) : Exact(ctor.OwningType)); WriteParamStores(st, n, ctor, Exact(ctor.OwningType), -1, enqueue, of); }
                break;
            }
            case Opc.Call when n.X is MethodDesc cm:
            {
                CloneCall(st, m, n, of, enqueue);
                // (Interlocked.Exchange/CompareExchange, Volatile.Write of a reference: the value goes into the slot; the
                // callee's own IL works on raw addresses, and the slot's readers see the value from here)
                if (RefSlotApi(cm) is "exchange" or "write" && n.A.Length > 1 && IsRef(n.A[0])) { WriteThrough(m, n.A[0], n.A[1], st, addrs, of, enqueue); break; }
                if (!s_noArrayModel && ArraysApi(cm) == "set" && n.A.Length > 2 && n.A[2].Kind == VK.Ref && !InCopySlow(m)) ModelSetBoxed(st, of(n.A[0]), of(n.A[2]), enqueue);
                // (Array.Copy and CopyTo: the elements of the source arrays' types into the destination's, by what this call
                // is given. Not the calls inside System.Array itself, which pass their own parameters on, the union over all
                // callers: those the public calls model; CopyElements is raw and models nothing)
                if (!s_noArrayModel && ArrayCopyOperands(m, cm, n) is { } ops) ModelCopyElements(st, of(ops.Src), of(ops.Dst), m, enqueue);
                else if (!s_noArrayModel && ArraysApi(cm) == "copy") ModelCopyElements(st, null, null, m, enqueue);
                var su = Summary(m);
                if (IsIntrinsic(m, cm))
                {
                    if (MethodSummary.NewByName(cm, n) is { } made) Write(st, new Var(VarKind.Param, made, 0, default), Exact(made.OwningType), enqueue);
                    // (Interlocked.Exchange(ref slot, v), CompareExchange(ref slot, v, c): v may go into the slot)
                    if (IntrinsicSignatures.WritesThroughFirstRef(cm) && n.A.Length > 1) WriteThrough(m, n.A[0], n.A[1], st, addrs, of, enqueue);
                    break;
                }
                var recv = n.A.Length > 0 && n.A[0].Kind == VK.Ref ? of(n.A[0]) : null;
                if ((CallKind)n.Sub == CallKind.Direct) { Args(cm, n, 0, null); WriteParamStores(st, n, cm, recv, 0, enqueue, of); }
                else foreach (var t in TargetsOver(cm, n.A.Length > 0 ? n.A[0] : null, of)) { Args(t, n, 0, null); WriteParamStores(st, n, t, DispatchedTo(cm, t, recv), 0, enqueue, of); }
                break;
            }
        }
    }
}
