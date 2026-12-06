#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Cycle groups on the IR (docs/MEMORY-IR.md 5.1-5.3): the type graph over the solved per-key type sets, its
/// strongly connected components and their cycle capability, the owner-chain proofs that take edges out of it, and a
/// <see cref="StoreKind"/> for every store site that lowering reads. The old front end's Arenas.cs, ChainStores.cs,
/// FreshStores.cs and OwnedArrays.cs carried these rules over Roslyn's trees; here they are over SSA.
/// <para><b>The graph.</b> Its nodes are the constructed types, one hub per counted slot (an instance field key, an
/// array type's elements, a boxed struct's contents, a dependent handle's value), and pass-through nodes for the sets
/// a hub holds (a solved key set, a static type's cone, a struct's references). The edges go from a container type
/// through its hubs to the types its slots can hold. A component is cycle-capable when it has a hub that can close a
/// cycle: one with a store that no rule shows cannot (5.1).</para>
/// <para><b>Why a proven store cannot close a cycle</b> (ChainStores.cs's argument, kept): order the objects so that
/// every reference goes from a higher object to a lower one. A store into an object nothing refers to yet (a fresh
/// container, (d); <c>this</c> in a constructor that has not let it out, the construction-only edge) moves that object
/// to the top; a store of an object that refers to nothing (an isolated value, (d)) puts the value at the bottom; a
/// store of a value read out of the container by field or element reads (c) goes down already. While every store of a
/// component is one of these, no reference goes up, so no cycle forms among the component's objects, whatever other
/// components do (a path between two of its objects only passes types of the component). One unproven store makes
/// the whole component capable, and then every store of it is a group store (Fresh, Iso or Link by its own proof).</para>
/// <para><b>Soundness boundary.</b> Every store of a reference into the heap is seen: the IR's field, element and
/// address stores, the reference-slot APIs, counted block moves (Buffer.Memmove of references, Rt.MoveRefs), and the
/// stores through addresses that the type sets record (TypeSets' WrittenThrough). A raw store of a reference through
/// a pointer (TypeSets' RawRefStore) makes every slot unproven; reflection's FieldInfo.SetValue makes every field
/// unproven. Lowering's own stores are delegate creation (a fresh delegate) and MemberwiseClone (a fresh copy). A store
/// in a method the solution does not cover (a late import) is not seen: <see cref="GroupFacts.Late"/> counts the
/// queries for one, and their kind is the conservative Link or LinkAt.</para>
/// <para>Switches (SPEC 5: each rule has one and a test, IL tests' GroupChecks): IL2WASM_NO_GROUPS (no analysis:
/// lowering's default), IL2WASM_NO_CHAIN_PROOFS (all of (c) and (d) and the construction-only edges),
/// IL2WASM_NO_DOWN_STORES (c), IL2WASM_NO_FRESH_STORES and IL2WASM_NO_ISO_STORES (d),
/// IL2WASM_NO_CONSTRUCTION_EDGES (<c>this</c> in its constructor), IL2WASM_NO_OWNED_ARRAYS, IL2WASM_NO_TYPESET_HUBS
/// (a hub holds its declared type's cone, not the solved set). Each proof has a *_BREAK twin that breaks it on
/// purpose: IL2WASM_DOWN_BREAK, IL2WASM_FRESH_BREAK, IL2WASM_ISO_BREAK. IL2WASM_GROUPS_TRACE=1 reports sizes,
/// coverage and time; =2 also lists the components and why each is capable; IL2WASM_GROUPS_DUMP=file appends every
/// store site's kind and reason, sorted (two builds must give the same file).</para></summary>
public static class Groups
{
    static bool Flag(string n) => Environment.GetEnvironmentVariable(n) == "1";
    public static readonly bool Off = Flag("IL2WASM_NO_GROUPS");
    public static readonly string? Trace = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_TRACE") is { Length: > 0 } t ? t : null;
    public static readonly bool NoChainProofs = Flag("IL2WASM_NO_CHAIN_PROOFS");
    public static readonly bool NoDown = NoChainProofs || Flag("IL2WASM_NO_DOWN_STORES");
    public static readonly bool NoFresh = NoChainProofs || Flag("IL2WASM_NO_FRESH_STORES");
    public static readonly bool NoIso = NoChainProofs || Flag("IL2WASM_NO_ISO_STORES");
    public static readonly bool NoConstruction = NoChainProofs || Flag("IL2WASM_NO_CONSTRUCTION_EDGES");
    public static readonly bool NoOwnedArrays = Flag("IL2WASM_NO_OWNED_ARRAYS");
    public static readonly bool NoTypeSetHubs = Flag("IL2WASM_NO_TYPESET_HUBS");
    public static readonly bool NoPersistent = Flag("IL2WASM_NO_PERSISTENT");
    /// <summary>IL2WASM_NO_PARTS=1: no part pair (parent pointers are counted and close their cycles as any store).</summary>
    public static readonly bool NoParts = NoChainProofs || Flag("IL2WASM_NO_PARTS");
    /// <summary>IL2WASM_PARTS_BREAK=1 takes a pair whose parts stay on a cycle too (the part encoding of counts on an arena member).</summary>
    public static readonly bool PartsBreak = Flag("IL2WASM_PARTS_BREAK");
    /// <summary>IL2WASM_NO_PART_LISTS=1: no part list (a parent pointer whose children are held in a List stays a group's).</summary>
    public static readonly bool NoPartLists = NoParts || Flag("IL2WASM_NO_PART_LISTS");
    /// <summary>IL2WASM_PART_LISTS_BREAK=1 takes a list whose U store is not shown to come before the Add (the leak that
    /// follows is what GroupChecks and c207 see).</summary>
    public static readonly bool PartListsBreak = Flag("IL2WASM_PART_LISTS_BREAK");
    public static readonly bool NoReversal = NoChainProofs || Flag("IL2WASM_NO_REVERSAL");
    /// <summary>IL2WASM_REVERSAL_BREAK=1 takes every store of a loop-carried value into a loop-carried container as a reversal.</summary>
    public static readonly bool ReversalBreak = Flag("IL2WASM_REVERSAL_BREAK");
    public static readonly bool NoFreshReturns = Flag("IL2WASM_NO_FRESH_RETURNS");
    public static readonly bool NoFreshParams = Flag("IL2WASM_NO_FRESH_PARAMS");
    /// <summary>IL2WASM_NO_STATIC_KEEPS=1: a static method's first argument is let out by any call (KeepsArg0 only for instance methods).</summary>
    public static readonly bool NoStaticKeeps = Flag("IL2WASM_NO_STATIC_KEEPS");
    public static readonly bool DownBreak = Flag("IL2WASM_DOWN_BREAK");
    public static readonly bool FreshBreak = Flag("IL2WASM_FRESH_BREAK");
    public static readonly bool IsoBreak = Flag("IL2WASM_ISO_BREAK");

    /// <summary>The program's groups (null: not computed: the type sets were not solved this round, or switched off).</summary>
    public static GroupFacts? Of(ProgramSolution sol) => sol.GroupFacts;

    /// <summary>A store site's kind: Plain where the analysis shows no group is involved; null when no analysis ran
    /// (lowering's conservative default applies).</summary>
    public static StoreKind? KindOf(ProgramSolution sol, MethodDesc m, Node store) => sol.GroupFacts?.KindOf(m, store);
}

/// <summary>Why a store site has the kind it has (the coverage of 5.2 and section 9, per site).</summary>
public enum StoreReason : byte
{
    /// <summary>No hub of the site is in a cycle-capable component.</summary>
    Acyclic,
    /// <summary>No path leads from the value back to the container (docs/design/SHIFT-2.md 2.5): the container is
    /// detached (fresh, a constructor's own <c>this</c>, a parameter every caller passes fresh), or the value is (an
    /// object that refers to nothing, a builder's isolated result, or a detached value stored into a container reached
    /// from a root it cannot be above, by Unique steps), or the container is shallower than the value under one root.
    /// <see cref="OwnedBy"/> says which (Memory/OwnedStores.cs).</summary>
    Owned,
    /// <summary>(c) the value was read out of the container.</summary>
    Down,
    /// <summary>(c) the value is fresh and holds only what was read out of the container.</summary>
    FreshBelow,
    /// <summary>(c) a list reversed in place: `next = n.F; n.F = prev; prev = n; n = next` over the nodes of one chain.</summary>
    Reversal,
    /// <summary>A store of null: it closes no cycle.</summary>
    Null,
    /// <summary>The value is a persistent static's object (2.5): a cycle through it frees nothing .NET would free.</summary>
    Persistent,
    /// <summary>The run-time fallback: nothing proves the store.</summary>
    Fallback,
}

/// <summary>Which case proved an <see cref="StoreReason.Owned"/> store (docs/design/SHIFT-2.md 2.5; Memory/OwnedStores.cs).
/// Container, Construction and Parameter: the container is detached (no heap slot refers to it), so nothing the value
/// reaches is it (MEMORY-IR 5.2 (d): the old Fresh, Construction and FreshParameter). Isolated: the value is detached and
/// refers to nothing (the old Iso). Tree: the value is a call's detached result whose structure holds only what the call
/// made, used by this store alone (speed-tree's tree stores). Root: the value is detached and the container is reached
/// from a root that is not below it by Unique, owning steps (the detached-root rule). Depth: value and container have
/// paths from one root by Unique, owning steps, the container's shorter (the depth rule).</summary>
public enum OwnedBy : byte { None, Container, Construction, Parameter, Isolated, Tree, Root, Depth }

/// <summary>The List&lt;T&gt; methods whose calls a part list wraps (they add or remove an element where the owner is known).</summary>
internal static class PartListNames { public static readonly HashSet<string> Wrapped = ["Add", "Insert", "set_Item", "RemoveAt", "Remove", "Clear"]; }

/// <summary>The groups' result: per type its component, per store site its kind (5.3).</summary>
public sealed class GroupFacts
{
    readonly ProgramSolution _sol;
    internal readonly Dictionary<MethodDesc, Dictionary<int, (StoreKind Kind, Opc Op)>> Kinds = new();
    internal readonly HashSet<MethodDesc> Analyzed = new();
    /// <summary>Per analysed method, the node count of the body analysed: a node past it (the inliner's copy of a
    /// callee's, Canon's) is not one the analysis saw.</summary>
    internal readonly Dictionary<MethodDesc, int> NodeCounts = new();
    internal readonly Dictionary<TypeDesc, int> SccByType = new();
    internal readonly HashSet<FieldDesc> CyclicFieldSet = new();
    internal readonly HashSet<TypeDesc> CyclicElementSet = new();
    internal readonly HashSet<TypeDesc> CyclicBoxSet = new();
    internal bool AnyAddressCyclic;
    internal readonly HashSet<TypeDesc> CapableTypes = new();
    /// <summary>The part pairs (DetectParts): slot field to its Up field, and the part types with their Up fields.</summary>
    internal readonly Dictionary<FieldDesc, FieldDesc> PartUp = new();
    internal readonly Dictionary<FieldDesc, FieldDesc> UpPart = new();
    internal readonly List<(TypeDesc Type, FieldDesc Up)> PartTypes = [];
    /// <summary>The part lists: the owner's slot field to its Up field and list type; the Up fields; the list types.</summary>
    internal readonly Dictionary<FieldDesc, (FieldDesc Up, TypeDesc ListType)> PartLists = new();
    internal readonly HashSet<FieldDesc> ListUps = new();
    internal readonly HashSet<TypeDesc> PartListTypes = new();
    /// <summary>Each hub of a cycle-capable component that still closes a cycle after every proof: its group (as
    /// <see cref="SccOf"/> numbers it), its name as the trace prints it, why it closes, and its proven and total stores. Only
    /// recorded; shift 5's split check reads it (GroupSplit.cs, IL2WASM_GROUPS_SPLIT).</summary>
    public readonly List<(int Group, string Hub, string? Why, int Proven, int Stores)> ClosingHubs = new();
    /// <summary>Kind queries for a method the analysis did not see (a late import): answered conservatively.</summary>
    public int Late;
    public long Ms;
    public string Report = "";

    internal GroupFacts(ProgramSolution sol) { _sol = sol; }
    /// <summary>The part pairs found (DetectParts).</summary>
    public int PartPairs => PartUp.Count;

    /// <summary>Some type is cycle-capable (lowering emits the group support only then: A2.6).</summary>
    public bool AnyCycles => CapableTypes.Count > 0;

    /// <summary>The cycle-capable types, in the solution's stable type order.</summary>
    public IReadOnlyCollection<TypeDesc> CycleTypes => CapableTypes;

    /// <summary>A type's group number (1-based, stable: by the smallest type id of the component), 0 when it is on no
    /// cycle-capable component.</summary>
    public int SccOf(TypeDesc t) => SccByType.GetValueOrDefault(t);

    public CycleFact FactOf(TypeDesc t) => SccByType.TryGetValue(t, out int s) ? new CycleFact(s) : CycleFact.Acyclic;

    /// <summary>The field (as instantiated) is a slot of a cycle-capable component: its stores link, and the group's
    /// visitor must see it.</summary>
    public bool CyclicField(FieldDesc f) => CyclicFieldSet.Contains(f);

    /// <summary>The elements of arrays of this element type are slots of a cycle-capable component.</summary>
    public bool CyclicElements(TypeDesc elementType) => CyclicElementSet.Contains(elementType);

    /// <summary>A boxed struct of this type has slots of a cycle-capable component.</summary>
    public bool CyclicBox(TypeDesc valueType) => CyclicBoxSet.Contains(valueType);

    /// <summary>The method's store sites were analysed.</summary>
    public bool Covers(MethodDesc m) => Analyzed.Contains(m);

    /// <summary>The node is one of the body the analysis saw (not one an inlining or Canon added since).</summary>
    public bool Knows(MethodDesc m, Node n) => NodeCounts.TryGetValue(m, out int c) && n.Id < c;

    /// <summary>The kind of a store node (StFld, StElem, StInd, InitObj, a reference-slot API call, a counted block
    /// move). Plain for anything that is not a counted heap store or is one no group is involved in.</summary>
    public StoreKind KindOf(MethodDesc m, Node n)
    {
        if (Kinds.TryGetValue(m, out var ks) && ks.TryGetValue(n.Id, out var k) && k.Op == n.Op && Knows(m, n)) return k.Kind;
        if (Knows(m, n)) return StoreKind.Plain;
        // (a method the analysis did not see: a store into a slot that may be a group's links)
        if (!AnyCycles) return StoreKind.Plain;
        System.Threading.Interlocked.Increment(ref Late);
        return n.Op is Opc.StFld && n.A.Length > 0 && n.A[0].Kind == VK.Ref || n.Op == Opc.StElem ? StoreKind.Link
            : n.Op == Opc.Call ? StoreKind.Move : StoreKind.LinkAt;
    }
}

public sealed partial class ProgramSolution
{
    /// <summary>The cycle groups (Groups.cs), once computed for this solve.</summary>
    public GroupFacts? GroupFacts { get; private set; }
    static readonly bool s_simpleGroups = Environment.GetEnvironmentVariable("IL2WASM_SIMPLE_GROUPS") == "1";
    /// <summary>IL2WASM_NO_MOVE_ROLES=1: the runtime's item moves (Rt.MoveRange, MoveRotated, GrowInto) let a fresh array out, as before.</summary>
    static readonly bool s_noMoveRoles = Environment.GetEnvironmentVariable("IL2WASM_NO_MOVE_ROLES") == "1";
    /// <summary>IL2WASM_NO_HOLDS_CALLS=1: FreshBelow ignores the calls that fill its fresh value (unsound, as before: c230).</summary>
    static readonly bool s_noHoldsCalls = Environment.GetEnvironmentVariable("IL2WASM_NO_HOLDS_CALLS") == "1";

    // ------------------------------------------------------------------ the type sets' side (TypeSets.cs's state)

    /// <summary>The CoreLib has the group fallback's runtime (Il2Wasm.Runtime.Rt.ArenaLink).</summary>
    static bool HasGroupRuntime(IReadOnlyList<TypeDesc> constructed) =>
        constructed.Count > 0 && constructed[0].Context.SystemModule.GetType("Il2Wasm.Runtime"u8, "Rt"u8, throwIfNotFound: false) is MetadataType rt
        && rt.GetMethods().Any(m => m.GetName() == "ArenaLink");

    /// <summary>A key's solved set joined with the slot-like keys that may alias it (as a read sees it); null: Top.</summary>
    IdSet? HoldsIds(MemKey k)
    {
        if (_ts is not { } st) return null;
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        IdSet? acc = st.Sets[id];
        foreach (int s in AliasesOf(st, id)) { if (acc == null) break; acc = Join(acc, st.Sets[s]); }
        return acc;
    }

    /// <summary>(IL2WASM_GROUPS_TRACE=3) a key's set and each alias that adds to it.</summary>
    internal string DebugHolds(MemKey k)
    {
        if (_ts is not { } st) return "no sets";
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        string Set(IdSet? x) => x is { } y ? "{" + string.Join(",", y.Items.ToArray().Select(t => StableKey.Of(_all![t]))) + "}" : "?";
        var sb = new StringBuilder(Set(st.Sets[id]));
        foreach (int a in AliasesOf(st, id)) sb.Append(" | " + st.Vars[a].Key + " " + Set(st.Sets[a]));
        return sb.ToString();
    }

    List<int>? _writtenThroughSlots;

    /// <summary>A store of a reference through an address may have written the key (TypeSets' WrittenThrough: the key
    /// itself, or a Slot or Elem key it may alias), or a raw store of a reference made every slot unknown.</summary>
    bool KeyWrittenThrough(MemKey k)
    {
        if (_ts is not { } st) return true;
        if (st.RawRefStore) return true;
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        if (st.WrittenThrough.Contains(id)) return true;
        _writtenThroughSlots ??= st.WrittenThrough.Where(w => st.Vars[w].Key.Kind is KeyKind.Slot or KeyKind.Elem).OrderBy(w => w).ToList();
        foreach (int w in _writtenThroughSlots) if (w != id && KeysMayAlias(st, id, w)) return true;
        return false;
    }

    // ------------------------------------------------------------------ the analysis

    /// <summary>Computes the groups (Solver.Solve, after the type sets). Bounded: one pass to build the graph, one pass
    /// per body (its fresh-object analysis is a fixed point capped like InitStores'), one Tarjan.</summary>
    internal void SolveGroups()
    {
        // (lowering reads the groups through Memory/StoreKinds.cs: these facts for the solutions that have them)
        // (IL2WASM_SIMPLE_GROUPS=1: lowering keeps StoreKinds' default, to compare)
        // (a CoreLib without the group runtime, the IL tests' stub: no groups, the cycles leak as before slice S2)
        if (!s_simpleGroups) StoreKinds.Provider ??= (sol, constructed) => !HasGroupRuntime(constructed) ? NoGroups.Instance
            : sol?.GroupFacts is { } gf ? new GroupFactsAdapter(gf) : SimpleGroups.Build(sol, constructed);
        GroupFacts = null;
        // (the solution is frozen when the solve ends and lowering reads it on several threads: the whole-program
        // reflection flag is computed here, never on first read during lowering)
        _ = ReflectionSetsFields;
        if (Groups.Off || !TypeSetsSolved) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var g = new GroupBuilder(this);
        GroupFacts = g.Run();
        GroupFacts.Ms = clock.ElapsedMilliseconds;
        if (Groups.Trace != null) Console.Error.WriteLine(GroupFacts.Report + $"groups: {GroupFacts.Ms} ms");

        if (Environment.GetEnvironmentVariable("IL2WASM_GROUPS_DUMP") is { Length: > 0 } file) g.Dump(file);
    }

    /// <summary>The graph, the per-body proofs, the components and the kinds.</summary>
    sealed partial class GroupBuilder
    {
        readonly ProgramSolution S;
        readonly TypeDesc[] _all;
        readonly int N;
        readonly List<List<int>> _adj = [];
        readonly List<Hub?> _hubOfNode = [];

        public GroupBuilder(ProgramSolution s)
        {
            S = s;
            s.EnsureIndex();
            _all = s._all!;
            N = _all.Length;
            for (int i = 0; i < N; i++) { _adj.Add([]); _hubOfNode.Add(null); }
        }

        enum HubKind : byte { Field, Elem, MdElem, Box, Dependent }

        sealed class Hub
        {
            public int Node;
            public HubKind Kind;
            public string Name = "";
            /// <summary>The field (instantiated) of a field hub; the element type of an element hub; the struct of a box.</summary>
            public FieldDesc? Field;
            public TypeDesc? Type;
            /// <summary>The delegate type of a per-delegate-type target or list hub.</summary>
            public TypeDesc? DelegateType;
            /// <summary>Its slot type holds a struct (the struct's references are its targets).</summary>
            public bool Struct;
            /// <summary>Some store into it is not proven (or one the analysis cannot see): it can close a cycle.</summary>
            public bool Closing;
            public string? Why;
            /// <summary>An address of the slot went where a store through it cannot be placed.</summary>
            public bool AddressEscaped;
            public int Stores, Proven;
        }

        readonly Dictionary<FieldDesc, Hub> _fieldHubs = new();
        readonly Dictionary<TypeDesc, Hub> _elemHubs = new();   // by array type
        readonly Dictionary<TypeDesc, Hub> _boxHubs = new();    // by value type
        readonly List<Hub> _hubs = [];
        readonly Dictionary<IdSet, int> _setNodes = new();
        readonly Dictionary<TypeDesc, int> _coneNodes = new();
        readonly Dictionary<TypeDesc, int> _structNodes = new();
        int _edges;

        int NewNode() { _adj.Add([]); _hubOfNode.Add(null); return _adj.Count - 1; }
        void Edge(int from, int to) { _adj[from].Add(to); _edges++; }

        int SetNode(IdSet s)
        {
            if (_setNodes.TryGetValue(s, out int n)) return n;
            n = NewNode();
            _setNodes[s] = n;
            foreach (int t in s.Items) if (IdNode(t) is int tn && tn >= 0) Edge(n, tn);
            return n;
        }

        int ConeNode(TypeDesc t)
        {
            if (_coneNodes.TryGetValue(t, out int n)) return n;
            n = NewNode();
            _coneNodes[t] = n;
            foreach (int x in ConeIds(t)) Edge(n, x);
            return n;
        }

        readonly Dictionary<TypeDesc, int[]> _coneIds = new();

        /// <summary>The constructed types a static type admits (a reference slot of the type can hold any of them, a
        /// boxed struct too).</summary>
        int[] ConeIds(TypeDesc t)
        {
            if (_coneIds.TryGetValue(t, out var r)) return r;
            if (t.IsGenericParameter || t.IsPointer || t.IsByRef || t.IsFunctionPointer) r = [];
            else r = S.ConeOf(t);
            return _coneIds[t] = r;
        }

        /// <summary>What a reference slot of key k and declared type holds: its solved set, else (Top) the cone.</summary>
        static readonly bool s_noDeclaredFilter = Environment.GetEnvironmentVariable("IL2WASM_NO_DECLARED_FILTER") == "1";
        int TargetsNode(MemKey k, TypeDesc declared)
        {
            // (the set as the declared type admits it: a field's key is its typical definition's, shared by every
            // instantiation, so Entry<string, string>'s key held what every dictionary's keys hold. A slot holds only what
            // its type admits, as the reads' filter has it; IL2WASM_NO_DECLARED_FILTER=1: the set as it is)
            if (!Groups.NoTypeSetHubs && S.HoldsIds(k) is { } ids)
            {
                if (s_noDeclaredFilter) return SetNode(ids);
                var cone = new HashSet<int>(ConeIds(declared));
                return SetNode(S.Pool.Of(ids.Items.ToArray().Where(x => InCone(cone, x))));
            }
            return ConeNode(declared);
        }

        // ---- shift 5's hook E (docs/design/SHIFT-5.md 2.2a, Memory/DelegateSites.cs): a delegate value's set may hold
        // pseudo-type ids (a delegate type D with one target type), after the constructed types' ids. Each gets a node of its
        // own that has D's slots but its own target hub, whose edges go to that target type only; a set's pseudo id points
        // at that node. Off unless ProgramSolution.DelegatePseudoOn (and the delegate model) is on; with no pseudo-types
        // nothing changes.

        readonly Dictionary<int, int> _pseudoNode = new();     // pseudo id -> its node
        readonly Dictionary<int, int> _pseudoType = new();     // its node -> D's type index
        Dictionary<TypeDesc, int>? _typeIndex;

        int TypeIndex(TypeDesc t)
        {
            if (_typeIndex == null) { _typeIndex = new(); for (int i = 0; i < N; i++) _typeIndex.TryAdd(_all[i], i); }
            return _typeIndex.TryGetValue(t, out int r) ? r : -1;
        }

        /// <summary>The node a set's id stands for: a type's own, a pseudo-type's (its delegate type's when the delegate
        /// model has no node for it), -1 for none.</summary>
        int IdNode(int id) => id < N ? id : _pseudoNode.TryGetValue(id, out int n) ? n : S.DelegateOfPseudo(id) is { } d ? TypeIndex(d) : -1;

        /// <summary>A set's id is admitted by a declared type's cone (a pseudo-type id by its delegate type).</summary>
        bool InCone(HashSet<int> cone, int id) => cone.Contains(id) || id >= N && S.DelegateOfPseudo(id) is { } d && cone.Contains(TypeIndex(d));

        /// <summary>The pseudo-types' nodes, before the graph is built (so the sets' nodes can point at them).</summary>
        void PseudoNodes()
        {
            if (!ProgramSolution.DelegatePseudoOn || !S.DelegateModelOn) return;
            foreach (var (p, d, _) in S.DelegatePseudoTypes)
            {
                int di = TypeIndex(d);
                if (di < 0 || _pseudoNode.ContainsKey(p)) continue;
                int n = NewNode();
                _pseudoNode[p] = n;
                _pseudoType[n] = di;
            }
        }

        /// <summary>Each pseudo-type's node gets its delegate type's slots, but its own target hub, to its target type only.</summary>
        void FillPseudoNodes()
        {
            if (_pseudoNode.Count == 0) return;
            foreach (var (p, d, t) in S.DelegatePseudoTypes)
            {
                if (!_pseudoNode.TryGetValue(p, out int n) || _adj[n].Count > 0) continue;
                int di = _pseudoType[n];
                FieldDesc? target = null;
                foreach (int e in _adj[di].ToList())
                {
                    if (_hubOfNode[e] is { Kind: HubKind.Field, DelegateType: not null, Field: { } tf } dh && dh.DelegateType == d && tf.GetName() == "_target") { target = tf; continue; }
                    Edge(n, e);
                }
                if (target == null) continue;
                int ti = t == null ? -1 : TypeIndex(t);
                var th = NewHub(HubKind.Field, "delegate target of " + StableKey.Of(d) + " to " + (t == null ? "none" : StableKey.Of(t)), ti);
                th.Field = target; th.Type = target.FieldType; th.DelegateType = d;
                (_delegateFieldHubs.TryGetValue(target, out var l) ? l : _delegateFieldHubs[target] = []).Add(th);
                Edge(n, th.Node);
            }
        }

        /// <summary>A struct's references, as one pass-through node: its reference fields' targets, its struct fields'.</summary>
        int StructNode(TypeDesc st)
        {
            if (_structNodes.TryGetValue(st, out int n)) return n;
            n = NewNode();
            _structNodes[st] = n;
            foreach (var f in InstanceFields(st))
            {
                if (!Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType)) continue;
                Edge(n, Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType) ? StructNode(f.FieldType) : TargetsNode(MemKey.Field(f) with { Target = f }, f.FieldType));
            }
            return n;
        }

        /// <summary>Objects of the type hold no reference of their own (a string, an array of values, a class with none).</summary>
        internal bool RefersToNothing(TypeDesc t)
        {
            if (t.IsString) return true;
            if (t is ArrayType at) return !Counted(at.ElementType);
            if (t is not DefType { IsValueType: false }) return false;
            for (var b = t; b != null; b = b.BaseType) foreach (var f in InstanceFields(b)) if (Counted(f.FieldType)) return false;
            return true;
        }

        static IEnumerable<FieldDesc> InstanceFields(TypeDesc t)
        {
            foreach (var f in t.GetFields())
                if (!f.IsStatic && !f.IsLiteral) yield return f;
        }

        Hub NewHub(HubKind kind, string name, int target)
        {
            var h = new Hub { Kind = kind, Name = name, Node = NewNode() };
            _hubOfNode[h.Node] = h;
            _hubs.Add(h);
            if (target >= 0) Edge(h.Node, target);
            return h;
        }

        /// <summary>The field's key as the type sets keep it: the field as instantiated.</summary>
        static MemKey FKey(FieldDesc f) => new(KeyKind.Field, f);

        void BuildGraph()
        {
            for (int i = 0; i < N; i++)
            {
                var t = _all[i];
                // (an immortal root is never garbage: no cycle through it is one, Immortals.cs)
                if (S.IsImmortalType(t)) continue;
                if (t is ArrayType at)
                {
                    var e = at.ElementType;
                    if (!Counted(e)) continue;
                    bool md = !at.IsSzArray;
                    int target = Il2Wasm.IL.Ir.Kinds.IsStruct(e) ? StructNode(e) : md ? ConeNode(e) : TargetsNode(MemKey.Elem(e), e);
                    // (a delegate type's array: the invocation lists Delegate.NewList makes hold delegates of exactly that type, Combine and
                    // Remove throw for any other; a variant delegate stored in such an array by other code is a store the analysis misses,
                    // a cycle through it is not collected: IL2WASM_NO_EXACT_LISTS=1 keeps the type's whole cone)
                    if (!md && e.IsDelegate && S.DelegateModelOn && Environment.GetEnvironmentVariable("IL2WASM_NO_EXACT_LISTS") != "1")
                    {
                        int ei = Array.IndexOf(_all, e);
                        if (ei >= 0) target = SetNode(S.Pool.Of(ei));
                    }
                    var h = NewHub(md ? HubKind.MdElem : HubKind.Elem, "elements of " + StableKey.Of(at), target);
                    h.Type = at; h.Struct = Il2Wasm.IL.Ir.Kinds.IsStruct(e);
                    // (a multi-dimensional array's elements are stored by its accessor calls, which lowering expands)
                    if (md) { h.Closing = true; h.Why = "multi-dimensional array"; }
                    _elemHubs[at] = h;
                    Edge(i, h.Node);
                    continue;
                }
                if (t.IsValueType)
                {
                    if (!Counted(t)) continue;
                    var h = NewHub(HubKind.Box, "box of " + StableKey.Of(t), StructNode(t));
                    h.Type = t; h.Struct = true;
                    _boxHubs[t] = h;
                    Edge(i, h.Node);
                    continue;
                }
                for (var b = t; b != null; b = b.BaseType)
                    foreach (var f in InstanceFields(b))
                    {
                        if (!Counted(f.FieldType)) continue;
                        // (a delegate's target is its own type's hub: the targets its creation sites pass, not those of every delegate
                        // type; IL2WASM_NO_DELEGATE_MODEL=1: one hub for all, as before)
                        if (t.IsDelegate && f.GetName() == "_target" && f.OwningType is MetadataType { } dto && dto.GetNamespace() == "System" && dto.GetName() is "Delegate" or "MulticastDelegate" && Environment.GetEnvironmentVariable("IL2WASM_NO_DELEGATE_TARGET") != "1" && S.DelegateTargetSet(t) is { } dts)
                        {
                            var dh = NewHub(HubKind.Field, "delegate target of " + StableKey.Of(t), SetNode(dts));
                            dh.Field = f; dh.Type = f.FieldType; dh.DelegateType = t;
                            (_delegateFieldHubs.TryGetValue(f, out var dhl) ? dhl : _delegateFieldHubs[f] = []).Add(dh);
                            // (WithList stores a copy of another delegate's target, a store no rule shows cannot close a cycle)
                            // (the stores into a delegate's _target are the creation sites' and WithList's, all into a delegate just allocated, which
                            // nothing yet reaches: no such store closes a cycle. The cycle a delegate makes is closed where it is stored into its target's
                            // fields or an event field, hubs of their own. IL2WASM_CLOSE_DELEGATE_FIELDS=1: closing, as before)
                            if (Environment.GetEnvironmentVariable("IL2WASM_CLOSE_DELEGATE_FIELDS") == "1") Close(dh, "a delegate's target copied by WithList");
                            Edge(i, dh.Node);
                            continue;
                        }
                        // (a delegate's invocation list holds delegates of its own type: Combine and Remove take equal types. The array that
                        // holds them is a Delegate[] like any, whose elements the analysis cannot tell apart by the list's owner: so the list
                        // is the hub of its owner's type alone, and the array type is no node of the graph through it (a multicast list
                        // is a plain counted array: a cycle through one is not collected on its own, as it was not when every type was
                        // one group)
                        if (t.IsDelegate && f.GetName() == "_list" && f.OwningType is MetadataType { } dlo && dlo.GetNamespace() == "System" && dlo.GetName() is "Delegate" or "MulticastDelegate" && S.DelegateModelOn && Environment.GetEnvironmentVariable("IL2WASM_NO_DELEGATE_LIST") != "1" && ListArrayIndex(t) is int listIndex && listIndex >= 0)
                        {
                            var lh = NewHub(HubKind.Field, "delegate list of " + StableKey.Of(t), SetNode(S.Pool.Of(listIndex)));
                            lh.Field = f; lh.Type = f.FieldType; lh.DelegateType = t;
                            (_delegateFieldHubs.TryGetValue(f, out var lhl) ? lhl : _delegateFieldHubs[f] = []).Add(lh);
                            if (Environment.GetEnvironmentVariable("IL2WASM_CLOSE_DELEGATE_FIELDS") == "1") Close(lh, "a delegate's list set by WithList");
                            Edge(i, lh.Node);
                            continue;
                        }
                        // (a field only constructors store, one parameter each: a hub of its own for each exact type of the holder, TypeSets' CtorInits)
                        if (!_fieldHubs.ContainsKey(f) && !Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType) && S.InitPatternField(f))
                        {
                            var hk = TypeSets_HolderKey(f, i);
                            IdSet? hs = S.HoldsIds(hk);
                            if (hs is { } hsv && S.HoldsIds(TypeSets_HolderKey(f, int.MaxValue)) is { } wild) hs = S.Pool.Join(hsv, wild); else hs = null;
                            int ht;
                            if (hs is { } hsx) { var cone = new HashSet<int>(ConeIds(f.FieldType)); ht = SetNode(S.Pool.Of(hsx.Items.ToArray().Where(x => InCone(cone, x)))); }
                            else ht = ConeNode(f.FieldType);
                            var phub = NewHub(HubKind.Field, StableKey.Of(f) + "@" + StableKey.Of(t), ht);
                            phub.Field = f; phub.Type = f.FieldType; phub.DelegateType = t;
                            (_delegateFieldHubs.TryGetValue(f, out var phl) ? phl : _delegateFieldHubs[f] = []).Add(phub);
                            Edge(i, phub.Node);
                            continue;
                        }
                        if (!_fieldHubs.TryGetValue(f, out var h))
                        {
                            bool st = Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType);
                            int target = st ? StructNode(f.FieldType) : TargetsNode(FKey(f), f.FieldType);
                            // (an init-only delegate field set by constructor calls whose delegates are made in place: what it holds is the
                            // targets of those delegates, not those of every delegate of its type; DelegateFieldTargets)
                            int held = target;
                            bool shortcut = false;
                            if (!st && f.FieldType.IsDelegate && f.IsInitOnly && !f.IsStatic && DelegateFieldTargets(f) is { } dft) { target = SetNode(dft); shortcut = true; }
                            h = NewHub(HubKind.Field, StableKey.Of(f), target);
                            h.Field = f; h.Type = f.FieldType; h.Struct = st;
                            _fieldHubs[f] = h;
                            if (shortcut) _delegateShortcuts[f] = (h, held);
                        }
                        Edge(i, h.Node);
                    }
            }
        }

        /// <summary>The index of the array type D[] of a delegate type (its invocation lists, Delegate.NewList), or -1.</summary>
        int ListArrayIndex(TypeDesc d)
        {
            if (d is ArrayType) return -1;
            var at = d.MakeArrayType();
            for (int i = 0; i < N; i++) if (_all[i] == at) return i;
            return -1;
        }

        static bool Counted(TypeDesc t) => !t.IsGenericParameter && !t.ContainsSignatureVariables(true) && Il2Wasm.IL.Ir.Kinds.Counted(t);

        // ------------------------------------------------------------------ sites

        enum Shape : byte { Direct, Address, Move }

        sealed class Site
        {
            public MethodDesc M = null!;
            public Node N = null!;
            public Shape Shape;
            public Hub[] Hubs = [];
            /// <summary>Through an address nothing places: every escaped slot that may hold the type.</summary>
            public bool Unknown;
            public TypeDesc? ValueType;
            public StoreReason Reason = StoreReason.Fallback;
            /// <summary>The case of an Owned store (SHIFT-2.md 2.5).</summary>
            public OwnedBy Owned;
            public StoreKind Kind = StoreKind.Plain;
            /// <summary>The container object and the value (SSA), and whether the value was fresh at the store: what the
            /// part and up-reference proofs pair (5.2 a, b).</summary>
            public Node? Base, Value;
            public bool ValueFresh;
            /// <summary>The container (the object whose field is stored) was fresh at the store.</summary>
            public bool BaseFresh;
        }

        readonly List<Site> _sites = [];
        readonly Dictionary<TypeDesc, Hub[]> _elemHubsByStatic = new();
        bool _reflectionSets;
        int _bodies, _skippedBodies, _wildStructStores, _unknownAddressStores;
        readonly HashSet<TypeDesc> _wildStructTypes = new();

        Hub[] ElemHubsOf(TypeDesc? staticArray)
        {
            staticArray ??= _all[0].Context.GetWellKnownType(WellKnownType.Object);
            if (_elemHubsByStatic.TryGetValue(staticArray, out var r)) return r;
            if (staticArray is ArrayType at && at.IsSzArray && !at.ElementType.IsGenericParameter && _elemHubs.TryGetValue(at, out var exact) && !HasSubArrays(at))
                r = [exact];
            else
                r = [.. ConeIds(staticArray).Select(i => _all[i]).Where(x => x is ArrayType).Select(x => _elemHubs.GetValueOrDefault(x)).Where(h => h != null).Select(h => h!)];
            return _elemHubsByStatic[staticArray] = r;
        }

        /// <summary>An array type of a sealed or value element type has no other array type below it (covariance).</summary>
        static bool HasSubArrays(ArrayType at) => !(at.ElementType.IsValueType || at.ElementType is MetadataType { IsSealed: true } && !at.ElementType.IsInterface);

        Hub? FieldHub(FieldDesc f) => _fieldHubs.GetValueOrDefault(f);
        static MemKey TypeSets_HolderKey(FieldDesc f, int i) => ProgramSolution.HolderKey(f, i);

        /// <summary>The per-delegate-type hubs of Delegate._target and _list: a store into the field is a store into the hub of each delegate
        /// type the container can be (the whole list when its static type says none).</summary>
        readonly Dictionary<FieldDesc, List<Hub>> _delegateFieldHubs = new();
        Hub[] FieldHubs(FieldDesc f, TypeDesc? container)
        {
            if (FieldHub(f) is { } h) return [h];
            if (!_delegateFieldHubs.TryGetValue(f, out var l)) return [];
            return container is MetadataType { IsObject: false } c && !(c.GetNamespace() == "System" && c.GetName() is "Delegate" or "MulticastDelegate") ? [.. l.Where(x => x.DelegateType != null && x.DelegateType.CanCastTo(c))] : [.. l];
        }

        /// <summary>Where an address points: a heap slot (its hubs, and the object it is in when one node names it), a
        /// frame variable (no heap store), or nothing the analysis can place.</summary>
        readonly record struct Origin(int Kind, Hub[] Hubs, Node? Base)
        {
            public const int Heap = 0, Frame = 1, Unknown = 2;
            public static readonly Origin None = new(Unknown, [], null);
        }

        Origin OriginOf(Node a, int depth = 0)
        {
            if (depth > 8) return Origin.None;
            switch (a.Op)
            {
                case Opc.LocA: return new Origin(Origin.Frame, [], null);
                case Opc.LdFldA when a.X is FieldDesc f && !f.IsStatic && a.A.Length > 0:
                    if (a.A[0].Kind == VK.Ref) return new Origin(Origin.Heap, FieldHubs(f, a.A[0].Type), a.A[0]);
                    // (a field of a struct the address points at: the same slot as the struct's)
                    return OriginOf(a.A[0], depth + 1);
                case Opc.LdSFldA: return new Origin(Origin.Frame, [], null); // (a static: a root, not an object's slot)
                case Opc.LdElemA when a.A.Length > 0: return new Origin(Origin.Heap, ElemHubsOf(a.A[0].Type), a.A[0]);
                case Opc.Unbox when a.A.Length > 0 && a.X is TypeDesc ut: return new Origin(Origin.Heap, _boxHubs.TryGetValue(ut, out var bh) ? [bh] : [], a.A[0]);
                case Opc.Call when a.X is MethodDesc cm:
                    if (IsArrayDataReference(cm) is { } && a.A.Length == 1) return new Origin(Origin.Heap, ElemHubsOf(a.A[0].Type), a.A[0]);
                    if (cm.OwningType is MetadataType ut2 && ut2.GetName() == "Unsafe" && ut2.GetNamespace() == "System.Runtime.CompilerServices" && a.A.Length > 0 && IsRef(a.A[0]))
                    {
                        if (cm.GetName() is "As" or "AsRef" && a.A.Length == 1) return OriginOf(a.A[0], depth + 1);
                        // (moved along an array's elements: the same array's)
                        if (cm.GetName() is "Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset" && OriginOf(a.A[0], depth + 1) is { Kind: Origin.Heap } o && o.Hubs.All(h => h.Kind == HubKind.Elem))
                            return o with { Base = null };
                    }
                    return Origin.None;
                case Opc.CastClass or Opc.IsInst when a.A.Length > 0: return OriginOf(a.A[0], depth + 1);
                default: return Origin.None;
            }
        }

        /// <summary>A reference field inside the struct (its own fields, its struct fields' too) was stored through an address: the type sets
        /// record it under the field's own key (an [InlineArray] struct's element, whose address is the struct field's moved on:
        /// TypeSets.InlineElements), which no hub of the struct-typed slot names, so the slot's hub is closed by it.</summary>
        bool LeafWrittenThrough(TypeDesc st, int depth)
        {
            if (depth > 8 || !Il2Wasm.IL.Ir.Kinds.IsStruct(st)) return false;
            foreach (var f in InstanceFields(st))
            {
                if (!Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType)) continue;
                if (Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType) ? LeafWrittenThrough(f.FieldType, depth + 1) : S.KeyWrittenThrough(FKey(f))) return true;
            }
            return false;
        }

        void ScanBodies()
        {
            // (shift 5's hook A, Memory/ReflectWrites.cs: the fields reflection can set, when a setter is reached)
            _reflectionSets = S.ReflectionSetsFields;
            if (_reflectionSets)
                foreach (var h in _fieldHubs.Values) if (S.ReflectionSettable(h.Field!)) Close(h, "reflection can set fields (FieldInfo.SetValue reached)");
            foreach (var h in _fieldHubs.Values) if (S.KeyWrittenThrough(FKey(h.Field!)) || h.Struct && h.Type != null && LeafWrittenThrough(h.Type, 0)) Close(h, "a store through an address");
            foreach (var (at, h) in _elemHubs) if (S.KeyWrittenThrough(MemKey.Elem(((ArrayType)at).ElementType))) Close(h, "a store through an address");
            // (the delegates' fields: lowering stores them when it creates one, into the new delegate)
            var ctorCalls = CtorCallers();
            foreach (var m in S.Methods.Items)
            {
                if (S.HeldBody(m) is not { } body) continue;
                _bodies++;
                S_Analyzed.Add(m);
                _nodeCounts[m] = body.ValueCount;
                new BodyScan(this, m, body, ctorCalls).Run();
            }
            foreach (var t in _wildStructTypes)
                foreach (var h in _hubs)
                    if (h.AddressEscaped && h.Struct && h.Type != null && HoldsStruct(h, t)) Close(h, "a struct stored through an address nothing places: " + StableKey.Of(t));
        }

        internal readonly HashSet<MethodDesc> S_Analyzed = new();
        readonly Dictionary<MethodDesc, int> _nodeCounts = new();

        // ---- owned arrays (5.1): the array fields whose arrays are filled while only their maker knows them, then never
        // written. The evidence is gathered per body (BodyScan.OwnedArrays); the fields that lean on each other stand
        // or fall together (connected components of the dependencies: a greatest fixed point in one pass)

        readonly Dictionary<FieldDesc, string?> _ownedBad = new();
        readonly Dictionary<FieldDesc, List<FieldDesc>> _ownedDeps = new();
        readonly HashSet<FieldDesc> _ownedStored = new();
        internal readonly List<FieldDesc> Sealed = [];
        readonly Dictionary<FieldDesc, (Hub Hub, int Own, List<int> Edges)> _sealedEdges = new();

        /// <summary>A sealed field's arrays on a cycle-capable component after all: they are of the array type whose
        /// objects the run time makes members or not (no array of its own type exists), so the field is unsealed and
        /// the components made again (at most once per sealed field).</summary>
        void UnsealCapable()
        {
            for (int round = 0; round <= _sealedEdges.Count; round++)
            {
                var bad = _sealedEdges.Where(e => _comp[e.Value.Own] >= 0 && _capable[_comp[e.Value.Own]]).Select(e => e.Key).ToList();
                if (bad.Count == 0) return;
                foreach (var f in bad)
                {
                    var (h, _, edges) = _sealedEdges[f];
                    _edges -= _adj[h.Node].Count;
                    _adj[h.Node].Clear();
                    foreach (int e in edges) Edge(h.Node, e);
                    _sealedEdges.Remove(f);
                    Sealed.Remove(f);
                    _unsealed++;
                }
                _members.Clear(); _capable.Clear();
                Components();
            }
        }

        int _unsealed;

        /// <summary>The init-only delegate fields whose hub goes straight to the delegates' targets (DelegateFieldTargets), with the
        /// node of the delegates they hold.</summary>
        readonly Dictionary<FieldDesc, (Hub Hub, int Held)> _delegateShortcuts = new();

        /// <summary>A delegate field straight to its targets on a cycle-capable component after all: the cycle goes through the
        /// delegates it holds (an object keeping a delegate bound to itself), which must be members of the group with their targets
        /// slots of it, so the field's hub goes to the delegates again and the components are made again (at most once per field).
        /// IL2WASM_DELEGATE_SHORTCUT_CYCLES=1: kept, as before (the delegate and its target leak).</summary>
        void UnshortcutCapable()
        {
            if (Environment.GetEnvironmentVariable("IL2WASM_DELEGATE_SHORTCUT_CYCLES") == "1") return;
            for (int round = 0; round <= _delegateShortcuts.Count; round++)
            {
                var bad = _delegateShortcuts.Where(e => HubCapable(e.Value.Hub)).Select(e => e.Key).ToList();
                if (bad.Count == 0) return;
                foreach (var f in bad)
                {
                    var (h, held) = _delegateShortcuts[f];
                    _edges -= _adj[h.Node].Count;
                    _adj[h.Node].Clear();
                    if (held >= 0) Edge(h.Node, held);
                    _delegateShortcuts.Remove(f);
                }
                _members.Clear(); _capable.Clear();
                Components();
            }
        }

        /// <summary>An instance field of a single-dimensional array type of references, with a hub.</summary>
        internal bool IsOwnedCandidate(FieldDesc f) => !f.IsStatic && f.FieldType is ArrayType { IsSzArray: true } at && !at.ElementType.IsValueType && Counted(at.ElementType) && _fieldHubs.ContainsKey(f);

        internal void OwnedBad(FieldDesc f, string why) { if (!_ownedBad.ContainsKey(f) || _ownedBad[f] == null) _ownedBad[f] = why; }

        internal void OwnedDepends(FieldDesc a, FieldDesc b)
        {
            if (!_ownedDeps.TryGetValue(a, out var l)) _ownedDeps[a] = l = [];
            l.Add(b);
            if (!_ownedDeps.TryGetValue(b, out var m)) _ownedDeps[b] = m = [];
            m.Add(a);
        }

        /// <summary>Seals the candidates with no evidence against them: hub F then leads to arrays of its own, whose
        /// elements were all stored while fresh (no store into them closes a cycle), instead of the array type's node.</summary>
        void SealOwnedArrays()
        {
            if (Groups.NoOwnedArrays) return;
            foreach (var (f, h) in _fieldHubs)
            {
                if (!IsOwnedCandidate(f)) continue;
                if (h.Closing && h.Why != null && !h.Why.StartsWith("an unproven store")) OwnedBad(f, h.Why);
                if (h.AddressEscaped) OwnedBad(f, "its address escapes");
                if (S.ReflectionSettable(f)) OwnedBad(f, "reflection");
            }
            // (badness spreads over the dependencies)
            var work = new Queue<FieldDesc>(_ownedBad.Where(e => e.Value != null).Select(e => e.Key));
            while (work.Count > 0)
            {
                var f = work.Dequeue();
                foreach (var g in _ownedDeps.GetValueOrDefault(f) ?? [])
                    if (!_ownedBad.TryGetValue(g, out var w) || w == null) { _ownedBad[g] = "leans on " + StableKey.Of(f); work.Enqueue(g); }
            }
            foreach (var (f, h) in _fieldHubs.OrderBy(e => e.Value.Node))
            {
                if (!IsOwnedCandidate(f) || _ownedBad.TryGetValue(f, out var why) && why != null) continue;
                var at = (ArrayType)f.FieldType;
                // (hub F -> its own arrays -> their elements, through a hub no store closes)
                int own = NewNode();
                var eh = NewHub(HubKind.Elem, "owned arrays of " + StableKey.Of(f), TargetsNode(MemKey.Elem(at.ElementType), at.ElementType));
                eh.Type = at;
                Edge(own, eh.Node);
                _sealedEdges[f] = (h, own, _adj[h.Node].ToList());
                _edges -= _adj[h.Node].Count;
                _adj[h.Node].Clear();
                Edge(h.Node, own);
                // (the field's own stores stay as they are: a sealed array may hold the object it is stored into)
                Sealed.Add(f);
            }
        }

        readonly Dictionary<(TypeDesc, TypeDesc), bool> _contains = new();

        /// <summary>The hub's struct (its slot's, or its elements', or the box's) is or contains the struct type t.</summary>
        bool HoldsStruct(Hub h, TypeDesc t)
        {
            var st = h.Kind == HubKind.Field ? h.Type! : h.Kind == HubKind.Box ? h.Type! : ((ArrayType)h.Type!).ElementType;
            return Contains(st, t, 0);
        }

        bool Contains(TypeDesc outer, TypeDesc t, int depth)
        {
            if (outer == t) return true;
            if (depth > 8 || !Il2Wasm.IL.Ir.Kinds.IsStruct(outer)) return false;
            if (_contains.TryGetValue((outer, t), out bool r)) return r;
            r = false;
            foreach (var f in InstanceFields(outer))
                if (Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType) && Contains(f.FieldType, t, depth + 1)) { r = true; break; }
            return _contains[(outer, t)] = r;
        }

        static void Close(Hub h, string why)
        {
            if (h.Closing) return;
            h.Closing = true;
            h.Why = why;
        }

        /// <summary>Per class constructor, the calls that run it: (caller, the call) for each `call C` in the bodies (a
        /// newobj is a fresh object and needs no entry).</summary>
        Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> CtorCallers()
        {
            var r = new Dictionary<MethodDesc, List<(MethodDesc, Node)>>();
            foreach (var m in S.Methods.Items)
            {
                if (S.HeldBody(m) is not { } body) continue;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if ((n.Op == Opc.Call || n.Op == Opc.LdFtn || n.Op == Opc.LdVirtFtn) && n.X is MethodDesc c)
                        {
                            if (!r.TryGetValue(c, out var l)) r[c] = l = [];
                            l.Add((m, n));
                        }
            }
            return r;
        }

        readonly Dictionary<MethodDesc, bool> _entryFresh = new();

        /// <summary>At a class constructor's entry, nothing refers to <c>this</c>: every call that runs it is a newobj
        /// (a fresh object), or a constructor handing over to it on its own <c>this</c> while that is still fresh there
        /// (the caller's own flow at the call, the caller entered fresh in turn). The construction-only edge of 5.1
        /// (Arenas.ImmutableEdge and KeepsThis), as a fact of the constructor rather than of a readonly field: a field
        /// its constructors store into their own new object before letting it out closes no cycle.</summary>
        internal bool EntryFresh(MethodDesc c, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            if (Groups.NoConstruction || Groups.NoFresh) return false;
            if (_entryFresh.TryGetValue(c, out bool r)) return r;
            _entryFresh[c] = false;
            r = c.IsConstructor && !c.Signature.IsStatic && c.OwningType is DefType { IsValueType: false } dt && !dt.IsString && !dt.IsDelegate && c.OwningType is not ArrayType;
            if (r)
                foreach (var (caller, call) in calls.GetValueOrDefault(c) ?? [])
                {
                    if (call.Op != Opc.Call || !caller.IsConstructor || caller.Signature.IsStatic || S.HeldBody(caller) is not { } cb
                        || call.A.Length == 0 || cb.Args.FirstOrDefault(a => a.I == 0) is not { } self || call.A[0] != self
                        || call.A.Count(x => x == self) != 1 || !SelfFreshAt(caller, cb, call, self, calls)) { r = false; break; }
                }
            return _entryFresh[c] = r;
        }

        readonly Dictionary<MethodDesc, Dictionary<(Node, Node), (bool Fresh, bool Empty)>?> _selfFlows = new();

        /// <summary>The constructor's <c>this</c> is fresh at the call (its own flow, tracking only <c>this</c>).</summary>
        bool SelfFreshAt(MethodDesc d, Body body, Node call, Node self, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            if (!_selfFlows.TryGetValue(d, out var facts))
            {
                _selfFlows[d] = null;
                facts = EntryFresh(d, calls) ? new BodyScan(this, d, body, calls).SelfFlow(self) : null;
                _selfFlows[d] = facts;
            }
            return facts != null && facts.TryGetValue((call, self), out var f) && f.Fresh;
        }

        readonly Dictionary<MethodDesc, bool> _freshReturn = new();
        readonly Dictionary<MethodDesc, Dictionary<(Node, Node), (bool Fresh, bool Empty)>?> _fullFlows = new();

        Dictionary<(Node, Node), (bool Fresh, bool Empty)>? FullFlowOf(MethodDesc m, Body body, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            if (_fullFlows.TryGetValue(m, out var f)) return f;
            _fullFlows[m] = null;
            f = new BodyScan(this, m, body, calls).FullFlow();
            return _fullFlows[m] = f;
        }

        /// <summary>Every return of the method gives an object nothing else refers to (FreshReturn, 2.8): one it made, or
        /// one a fresh-returning call gave it, still fresh at the return; or null.</summary>
        internal bool FreshReturn(MethodDesc m, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            if (_freshReturn.TryGetValue(m, out bool r)) return r;
            _freshReturn[m] = false;
            r = false;
            if (S.HeldBody(m) is { } body && !m.Signature.ReturnType.IsValueType && FullFlowOf(m, body, calls) is { } facts)
            {
                r = true;
                bool any = false;
                foreach (var b in body.Blocks)
                    if (b.Term is { Op: Opc.Ret } ret && ret.A.Length == 1)
                    {
                        var v = ret.A[0];
                        if (v.Op == Opc.LdNull) continue;
                        any = true;
                        if (!facts.TryGetValue((ret, v), out var f) || !f.Fresh) { r = false; break; }
                    }
                r &= any;
            }
            return _freshReturn[m] = r;
        }

        readonly Dictionary<(MethodDesc, int), bool> _argFresh = new();

        /// <summary>Every call of the method passes, for parameter i, an object nothing else refers to at the call (the
        /// caller's own flow): the method is called only directly from the IR (not an external root, not address-taken,
        /// not virtual), so its callers are all known.</summary>
        internal bool ArgFresh(MethodDesc m, int i, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            if (_argFresh.TryGetValue((m, i), out bool r)) return r;
            _argFresh[(m, i)] = false;
            // (not a constructor: Activator and reflection run constructors with arguments the IR does not show)
            r = !m.IsVirtual && !m.IsConstructor && S._externalParams is { } ext && !ext.Contains(m) && S.ExternalRoots is { } roots && !roots.Contains(m);
            var sites = calls.GetValueOrDefault(m) ?? [];
            if (r && sites.Count == 0) r = false;
            if (r)
                foreach (var (caller, call) in sites)
                {
                    int k = i - (m.IsConstructor ? 1 : 0);
                    if (call.Op != Opc.Call || call.Sub != (byte)CallKind.Direct || k < 0 || k >= call.A.Length || S.HeldBody(caller) is not { } cb) { r = false; break; }
                    var a = call.A[k];
                    if (a.Op == Opc.LdNull) continue;
                    // (passed once: two parameters naming one object would be two names of it in the callee)
                    if (call.A.Count(x => x == a) != 1) { r = false; break; }
                    if (FullFlowOf(caller, cb, calls) is not { } facts || !facts.TryGetValue((call, a), out var f) || !f.Fresh) { r = false; break; }
                }
            return _argFresh[(m, i)] = r;
        }

        readonly Dictionary<MethodDesc, byte[]?> _ctorHolds = new(), _returnHolds = new();

        /// <summary>A class constructor that keeps <c>this</c> in: per parameter (this excluded), what of it the new
        /// object keeps (ChainStores' CtorHolds). Null: unknown.</summary>
        internal byte[]? CtorHolds(MethodDesc c, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            if (_ctorHolds.TryGetValue(c, out var r)) return r;
            _ctorHolds[c] = null;
            r = null;
            if (c.IsConstructor && !c.Signature.IsStatic && c.OwningType is DefType { IsValueType: false } && InitStores.KeepsThis(S, c) && S.HeldBody(c) is { } body)
                r = new BodyScan(this, c, body, calls).HoldsOf(ctor: true);
            return _ctorHolds[c] = r;
        }

        /// <summary>A fresh-returning call's holds over its arguments (all its targets', joined).</summary>
        internal byte[]? CallHolds(MethodDesc caller, Node call, MethodDesc m, Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>> calls)
        {
            var targets = call.Sub == (byte)CallKind.Direct ? [m] : S.CallTargetsOf(caller, call.Id) ?? S.CallTargets(call);
            byte[]? acc = null;
            foreach (var t in targets)
            {
                if (!FreshReturn(t, calls)) return null;
                if (!_returnHolds.TryGetValue(t, out var h))
                {
                    _returnHolds[t] = null;
                    h = S.HeldBody(t) is { } tb ? new BodyScan(this, t, tb, calls).HoldsOf(ctor: false) : null;
                    _returnHolds[t] = h;
                }
                if (h == null) return null;
                acc ??= new byte[h.Length];
                if (h.Length != acc.Length) return null;
                for (int k = 0; k < h.Length; k++) acc[k] = Math.Max(acc[k], h[k]);
            }
            return acc;
        }

        readonly Dictionary<MethodDesc, bool> _keepsArg0 = new();

        /// <summary>A method called directly that uses its first argument only as the object of its field accesses, in
        /// comparisons and as the first argument of such methods: it lets the object out to nothing (the old front end's
        /// FieldOnlyProperty, HResult's setter; a constructor handing over to its base). It may store into the object.</summary>
        internal bool KeepsArg0(MethodDesc m)
        {
            if (_keepsArg0.TryGetValue(m, out bool r)) return r;
            _keepsArg0[m] = false;
            r = false;
            if ((m.OwningType is DefType { IsValueType: false } && !m.Signature.IsStatic || !Groups.NoStaticKeeps && m.Signature.IsStatic && m.Signature.Length > 0 && m.Signature[0] is DefType { IsValueType: false }) && S.HeldBody(m) is { } body && body.Args.FirstOrDefault(a => a.I == 0) is { } self)
            {
                r = true;
                foreach (var b in body.Blocks)
                {
                    foreach (var p in b.Phis) if (p.A.Contains(self)) r = false;
                    foreach (var n in b.Code)
                    {
                        if (!r) break;
                        for (int j = 0; j < n.A.Length && r; j++)
                        {
                            if (n.A[j] != self) continue;
                            r = n.Op switch
                            {
                                Opc.LdFld or Opc.LdFldA => j == 0,
                                Opc.StFld => j == 0 && n.A[1] != self,
                                Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release => true,
                                Opc.Call => j == 0 && n.Sub == (byte)CallKind.Direct && n.X is MethodDesc c && KeepsArg0(c),
                                _ => false,
                            };
                        }
                    }
                    if (!r) break;
                }
            }
            return _keepsArg0[m] = r;
        }

        // ------------------------------------------------------------------ one body

        sealed partial class BodyScan
        {
            readonly GroupBuilder G;
            readonly MethodDesc M;
            readonly Body B;
            readonly Dictionary<MethodDesc, List<(MethodDesc, Node)>> _calls;
            readonly List<(Node User, int Index)>[] _users;
            readonly List<(Site Site, Node? Base, Node? Value)> _local = [];

            public BodyScan(GroupBuilder g, MethodDesc m, Body b, Dictionary<MethodDesc, List<(MethodDesc, Node)>> calls)
            {
                G = g; M = m; B = b; _calls = calls;
                _users = new List<(Node, int)>[b.ValueCount];
                foreach (var bl in b.Blocks)
                {
                    foreach (var n in bl.Phis) for (int j = 0; j < n.A.Length; j++) Use(n.A[j], n, j);
                    foreach (var n in bl.Code) for (int j = 0; j < n.A.Length; j++) Use(n.A[j], n, j);
                }
            }

            void Use(Node a, Node user, int j)
            {
                if (a.Id >= _users.Length) return;
                (_users[a.Id] ??= []).Add((user, j));
            }

            List<(Node User, int Index)> UsersOf(Node n) => n.Id < _users.Length && _users[n.Id] is { } l ? l : [];

            Site Add(Node n, Shape shape, Hub[] hubs, Node? baseObj, Node? value, TypeDesc? vt, bool unknown = false)
            {
                var s = new Site { M = M, N = n, Shape = shape, Hubs = hubs, Unknown = unknown, ValueType = vt };
                G._sites.Add(s);
                _local.Add((s, baseObj, value));
                return s;
            }

            public void Run()
            {
                foreach (var bl in B.Blocks)
                    foreach (var n in bl.Code)
                    {
                        switch (n.Op)
                        {
                            case Opc.StFld when n.X is FieldDesc f && !f.IsStatic && n.A.Length > 1 && Counted(f.FieldType):
                                if (n.A[0].Kind == VK.Ref) Add(n, Shape.Direct, G.FieldHubs(f, n.A[0].Type), n.A[0], n.A[1], f.FieldType);
                                else Through(n, n.A[0], n.A[1], f.FieldType, f.OwningType);
                                break;
                            case Opc.StElem when n.A.Length > 2 && n.X is TypeDesc et && Counted(et):
                                Add(n, Shape.Direct, G.ElemHubsOf(n.A[0].Type), n.A[0], n.A[2], et);
                                break;
                            case Opc.StInd when n.A.Length > 1 && n.Type is { } st0 && Counted(st0):
                            {
                                // (the slot's type is the address's, when it has one: stind.ref names none, object)
                                var st = n.A[0].Type is ByRefType sbr && Counted(sbr.ParameterType) ? sbr.ParameterType : st0;
                                Through(n, n.A[0], n.A[1], st, Il2Wasm.IL.Ir.Kinds.IsStruct(st) ? st : null);
                                break;
                            }
                            case Opc.InitObj when n.A.Length > 0 && n.X is TypeDesc it && Counted(it):
                                Through(n, n.A[0], null, it, it);
                                break;
                            case Opc.NewArr when n.Type is ArrayType nat:
                                G._newArrays.Add((M, nat));
                                break;
                            case Opc.Call when n.X is MethodDesc cm:
                                Call(n, cm);
                                break;
                        }
                        // (an address of a heap slot that goes where a store through it cannot be placed)
                        if (n.Op is Opc.LdFldA or Opc.LdElemA or Opc.Unbox || n.Op == Opc.Call && n.X is MethodDesc am && IsArrayDataReference(am) != null)
                            if (G.OriginOf(n) is { Kind: Origin.Heap } o && Escapes(n, 0))
                                foreach (var h in o.Hubs) h.AddressEscaped = true;
                    }
                Prove();
                if (!Groups.NoOwnedArrays) OwnedArrays();
            }

            Dictionary<(Node, Node), (bool Fresh, bool Empty)>? _atSite;

            /// <summary>Owned arrays (5.1; OwnedArrays.cs): the evidence against an array field being sealed, from this
            /// body. A store into the field must be of null, of an array this body made, filled while it was fresh and let
            /// out to nothing but this store, or of what another candidate field holds (then the two stand or fall
            /// together); every read of the field must only read the array (elements, the length, a copy's source) or
            /// store it into another candidate field (the same).</summary>
            void OwnedArrays()
            {
                foreach (var (s, bo, v) in _local)
                {
                    if (s.Shape != Shape.Direct || s.N.Op != Opc.StFld || s.N.X is not FieldDesc f || !G.IsOwnedCandidate(f) || v == null) continue;
                    if (v.Op == Opc.LdNull) continue;
                    if (v.Op == Opc.LdFld && v.A.Length > 0 && v.A[0].Kind == VK.Ref && v.X is FieldDesc g && G.IsOwnedCandidate(g)) { G.OwnedDepends(f, g); continue; }
                    if (v.Op == Opc.NewArr && _atSite != null && _atSite.TryGetValue((s.N, v), out var vf) && vf.Fresh && OnlyFilledThenStored(v, s.N)) continue;
                    G.OwnedBad(f, "a store of something else in " + StableKey.Of(M));
                }
                foreach (var bl in B.Blocks)
                    foreach (var n in bl.Code)
                        if (n.Op == Opc.LdFld && n.X is FieldDesc f && G.IsOwnedCandidate(f) && n.A.Length > 0 && n.A[0].Kind == VK.Ref && !OnlyRead(f, n, 0))
                            G.OwnedBad(f, "a read used otherwise in " + StableKey.Of(M));
            }

            /// <summary>The new array's uses are element stores while it is fresh, reads, a copy into it while fresh, and
            /// the one store into the field.</summary>
            bool OnlyFilledThenStored(Node arr, Node store)
            {
                foreach (var (u, j) in UsersOf(arr))
                {
                    if (u == store && j == 1) continue;
                    switch (u.Op)
                    {
                        case Opc.StElem when j == 0:
                            if (_atSite != null && _atSite.TryGetValue((u, arr), out var f) && f.Fresh) continue;
                            return false;
                        case Opc.LdElem or Opc.LdLen when j == 0: continue;
                        case Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release: continue;
                        case Opc.Call when u.X is MethodDesc c && ArrayCopyRole(c, j) == 2:
                            if (_atSite != null && _atSite.TryGetValue((u, arr), out var cf) && cf.Fresh) continue;
                            return false;
                        case Opc.Call when u.X is MethodDesc c2 && ArrayCopyRole(c2, j) == 1: continue;
                    }
                    return false;
                }
                return true;
            }

            /// <summary>A read of the field (or a cast of it) is only read, or stored into another candidate.</summary>
            bool OnlyRead(FieldDesc f, Node r, int depth)
            {
                if (depth > 6) return false;
                foreach (var (u, j) in UsersOf(r))
                {
                    switch (u.Op)
                    {
                        case Opc.LdElem or Opc.LdLen when j == 0: continue;
                        case Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release: continue;
                        case Opc.CastClass or Opc.IsInst when j == 0: if (!OnlyRead(f, u, depth + 1)) return false; continue;
                        case Opc.StFld when j == 1 && u.X is FieldDesc g && G.IsOwnedCandidate(g): G.OwnedDepends(f, g); continue;
                        case Opc.Call when u.X is MethodDesc c && ArrayCopyRole(c, j) == 1: continue;
                    }
                    return false;
                }
                return true;
            }

            /// <summary>An address's uses go beyond reads and writes the analysis places (a call's argument, a stored
            /// address, a span over it): every slot it may name has stores through addresses.</summary>
            bool Escapes(Node addr, int depth)
            {
                if (depth > 8) return true;
                foreach (var (u, j) in UsersOf(addr))
                {
                    switch (u.Op)
                    {
                        case Opc.LdInd or Opc.LdObj or Opc.InitObj or Opc.StInd when j == 0: continue;
                        case Opc.LdFld or Opc.StFld when j == 0: continue;
                        case Opc.Cmp: continue;
                        case Opc.LdFldA when j == 0: if (Escapes(u, depth + 1)) return true; continue;
                        case Opc.CastClass or Opc.IsInst: if (Escapes(u, depth + 1)) return true; continue;
                    }
                    return true;
                }
                return false;
            }

            /// <summary>A store through an address: of a reference, of a struct, or a clear (value null).</summary>
            void Through(Node n, Node addr, Node? value, TypeDesc vt, TypeDesc? structType)
            {
                var o = G.OriginOf(addr);
                if (o.Kind == Origin.Frame) return;
                if (o.Kind == Origin.Heap) { Add(n, Shape.Address, o.Hubs, o.Base, value, vt); return; }
                // (a store nothing places: the type sets record a reference's (KeyWrittenThrough); a struct's, here)
                G._unknownAddressStores++;
                if (structType != null && value != null) { G._wildStructStores++; G._wildStructTypes.Add(structType); }
                Add(n, Shape.Address, [], null, value, vt, unknown: true);
            }

            void Call(Node n, MethodDesc cm)
            {
                if (cm.OwningType is not MetadataType ot) return;
                // (the calls the part lists' proofs read: to a List<T>'s methods, and through the collection interfaces)
                if (ot.GetNamespace() == "System.Collections.Generic")
                {
                    if (ot.GetName() == "List`1") G._listCalls.Add((M, n, cm));
                    else if (ot.IsInterface && ot.GetName() is "ICollection`1" or "IList`1" && ot.Instantiation.Length == 1 && PartListNames.Wrapped.Contains(cm.GetName())) G._ifaceListElems.Add(ot.Instantiation[0]);
                }
                string ns = ot.GetNamespace(), name = ot.GetName(), mn = cm.GetName();
                // (the reference-slot APIs: a store of a reference through the address)
                if (ns == "System.Threading" && (name == "Interlocked" && mn is "Exchange" or "CompareExchange" || name == "Volatile" && mn == "Write")
                    && cm.Signature.Length > 1 && cm.Signature[0] is ByRefType br && Counted(br.ParameterType) && n.A.Length > 1)
                {
                    Through(n, n.A[0], n.A[1], br.ParameterType, Il2Wasm.IL.Ir.Kinds.IsStruct(br.ParameterType) ? br.ParameterType : null);
                    return;
                }
                // (a counted block move: Buffer.Memmove<T> of references, Rt.MoveRefs; Array.Copy and the collections'
                // copies come down to it)
                bool memmove = ns == "System" && name == "Buffer" && mn == "Memmove" && cm.HasInstantiation && Counted(cm.Instantiation[0]);
                bool moveRefs = ns == "Il2Wasm.Runtime" && name == "Rt" && mn == "MoveRefs";
                if (memmove && n.A.Length > 0 && IsRef(n.A[0]))
                {
                    var t = cm.Instantiation[0];
                    var o = G.OriginOf(n.A[0]);
                    if (o.Kind == Origin.Frame) return;
                    var s = Add(n, Shape.Move, o.Kind == Origin.Heap ? o.Hubs : [], o.Kind == Origin.Heap ? o.Base : null, null, t, unknown: o.Kind != Origin.Heap);
                    if (o.Kind != Origin.Heap && Il2Wasm.IL.Ir.Kinds.IsStruct(t)) { G._wildStructStores++; G._wildStructTypes.Add(t); }
                    return;
                }
                // (inside Buffer.Memmove<T> itself the move is its callers': their calls are the sites)
                if (moveRefs && !(M.GetName() == "Memmove" && M.OwningType is MetadataType { } mo && mo.GetName() == "Buffer" && mo.GetNamespace() == "System"))
                    Add(n, Shape.Move, [], null, null, null, unknown: true);
            }

            // ---- the proofs

            /// <summary>The fresh-object analysis (d): per block, the objects this body made (or <c>this</c> of a
            /// constructor entered fresh) that nothing else refers to yet, and whether each refers to nothing (empty).
            /// Must-facts, forward over normal and finally-end edges; a handler starts knowing nothing; any use other
            /// than as the container of a field or element access, a comparison or a count lets the object out.</summary>
            void Prove()
            {
                if (_local.Count == 0) return;
                var tracked = new HashSet<Node>();
                // (a phi's input is let out on its edge, at the end of the predecessor: Transfer; not this of a
                // constructor, which a phi would name again)
                var inPhi = new HashSet<Node>();
                foreach (var bl in B.Blocks) foreach (var p in bl.Phis) foreach (var a in p.A) if (a.Op == Opc.Arg) inPhi.Add(a);
                Node? self = null;
                if (!Groups.NoFresh && G.EntryFresh(M, _calls) && B.Args.FirstOrDefault(a => a.I == 0) is { } a0 && !inPhi.Contains(a0)) self = a0;
                var entry = EntrySet(inPhi, self);
                foreach (var (_, bo, v) in _local)
                {
                    if (bo != null && Trackable(bo) && !inPhi.Contains(bo)) tracked.Add(bo);
                    if (v != null && Trackable(v) && !inPhi.Contains(v)) tracked.Add(v);
                }
                tracked.UnionWith(entry);
                Dictionary<(Node, Node), (bool Fresh, bool Empty)>? atSite = null;
                if (tracked.Count > 0 && !(Groups.NoFresh && Groups.NoIso))
                {
                    if ((long)B.Blocks.Count * tracked.Count > 20_000) G._skippedBodies++;
                    else atSite = Flow(tracked, entry);
                }
                _atSite = atSite;
                foreach (var (s, bo, v) in _local)
                {
                    s.Base = bo; s.Value = v;
                    s.ValueFresh = v != null && atSite != null && atSite.TryGetValue((s.N, v), out var vff) && vff.Fresh;
                    s.BaseFresh = bo != null && atSite != null && atSite.TryGetValue((s.N, bo), out var bff) && bff.Fresh;
                    s.Reason = StoreReason.Fallback;
                    s.Owned = OwnedBy.None;
                    if (s.Shape != Shape.Move && (v == null || v.Op == Opc.LdNull)) { s.Reason = StoreReason.Null; continue; }
                    if (s.Unknown) continue;
                    // (the Owned store's detached cases, Memory/OwnedStores.cs: the container, then an isolated value)
                    if (OwnedDetached(s, bo, v, self, atSite) is var by and not OwnedBy.None) { s.Reason = StoreReason.Owned; s.Owned = by; continue; }
                    if (v == null) continue;
                    if (!Groups.NoPersistent && PersistentValue(v, 0)) { s.Reason = StoreReason.Persistent; continue; }
                    if (bo != null && s.N.Op == Opc.StFld && v.Kind == VK.Ref && !Groups.NoReversal && IsReversal(s, bo, v)) { s.Reason = StoreReason.Reversal; continue; }
                    if (bo != null && !Groups.NoDown && v.Kind == VK.Ref)
                    {
                        int budget = 64;
                        int d = Steps(v, bo, new HashSet<Node>(), ref budget);
                        if (d >= 1 && d < Inf || Groups.DownBreak) { s.Reason = StoreReason.Down; continue; }
                        // (a fresh value that holds only what was read out of the container: it goes just below it)
                        if (v != bo && atSite != null && atSite.TryGetValue((s.N, v), out var bf) && bf.Fresh && HoldsOnlyBelow(v, bo)) { s.Reason = StoreReason.FreshBelow; continue; }
                    }
                    // (the Owned store's cases that read the ownership facts, Memory/OwnedStores.cs: a builder's isolated result,
                    // the detached root, the depth)
                    if (OwnedSteps(s, bo, v, atSite) is var by2 and not OwnedBy.None) { s.Reason = StoreReason.Owned; s.Owned = by2; continue; }
                }
            }

            /// <summary>(c) A list reversed in place, `for (n = head; n != null;) { next = n.F; n.F = prev; prev = n; n = next; }` with
            /// prev starting as null: the store n.F = prev closes no cycle. The nodes visited so far point to earlier visited
            /// nodes or null, so what prev leads to is visited nodes only; the node n was not visited (it would repeat in the
            /// chain the loop follows, a cycle already). So the loop is exactly this shape: header phis for n and prev, one body
            /// block that is the header's only successor besides the exit and goes back to it, with nothing else in the loop that
            /// writes the heap or calls, and no other slot of the program holds objects of the field's type.</summary>
            bool Why(int i) { if (Groups.Trace == "2") Console.Error.WriteLine($"groups: reversal check of a store in {StableKey.Of(M)} fails at {i}"); return false; }
            bool IsReversal(Site s, Node n, Node prev)
            {
                var st = s.N;
                if (Groups.ReversalBreak && n.Op == Opc.Phi && prev.Op == Opc.Phi) return true;
                if (st.X is not FieldDesc f || s.Hubs.Length != 1 || n.Op != Opc.Phi || prev.Op != Opc.Phi || n.Block != prev.Block) return Why(1);
                var h = n.Block; var blk = st.Block;
                if (h.Preds.Count != 2 || n.A.Length != 2 || prev.A.Length != 2 || h.Phis.Count != 2 && h.Phis.Any(p => p != n && p != prev && p.Kind == VK.Ref)) return Why(2);
                if (blk == h || blk.Preds.Count != 1 || blk.Preds[0] != h || blk.Succs.Count != 1 || blk.Succs[0] != h) return Why(3);
                int kb = h.Preds.IndexOf(blk), ke = 1 - kb;
                if (kb < 0) return Why(4);
                var nx = n.A[kb];
                if (nx.Op != Opc.LdFld || nx.X is not FieldDesc lf || lf != f || nx.A.Length == 0 || nx.A[0] != n || nx.Block != blk) return Why(5);
                if (blk.Code.IndexOf(nx) > blk.Code.IndexOf(st)) return Why(6);
                if (prev.A[kb] != n || prev.A[ke].Op != Opc.LdNull) return Why(7);
                foreach (var b in new[] { h, blk })
                    foreach (var x in b.Code)
                        if (x != st && x.Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.StFld or Opc.StElem or Opc.StInd or Opc.InitObj or Opc.Intrinsic or Opc.StSFld) return Why(8);
                // (a path from prev to n goes along the out-edges of the objects of the class: through this field only, when every
                // other reference field of the class holds objects that refer to nothing, strings and the like)
                for (var b = f.OwningType; b != null; b = b.BaseType)
                    foreach (var g in GroupBuilder.InstanceFields(b))
                    {
                        if (g == f || !Counted(g.FieldType)) continue;
                        if (Il2Wasm.IL.Ir.Kinds.IsStruct(g.FieldType) || !G._fieldHubs.TryGetValue(g, out var hg) || hg.AddressEscaped) return Why(9);
                        if (G.TargetTypes(hg, 64) is not { } ts || ts.Any(t => !G.RefersToNothing(G._all[t]))) return Why(10);
                    }
                return true;
            }

            /// <summary>The values fresh at the body's entry: <c>this</c> of a constructor entered fresh, and the parameters
            /// every caller passes a fresh object for (GroupBuilder.ArgFresh).</summary>
            HashSet<Node> EntrySet(HashSet<Node> inPhi, Node? self)
            {
                var r = new HashSet<Node>();
                if (self != null) r.Add(self);
                if (Groups.NoFresh || Groups.NoFreshParams) return r;
                foreach (var a in B.Args)
                    if (a.Kind == VK.Ref && a != self && !inPhi.Contains(a) && !(a.I == 0 && M.IsConstructor) && G.ArgFresh(M, (int)a.I, _calls)) r.Add(a);
                return r;
            }

            /// <summary>The flow with every object this body makes, gets from a fresh-returning call or is given fresh
            /// (the callers' side of ArgFresh, the returns of FreshReturn). Memoised per body.</summary>
            public Dictionary<(Node, Node), (bool Fresh, bool Empty)>? FullFlow()
            {
                var inPhi = new HashSet<Node>();
                foreach (var bl in B.Blocks) foreach (var p in bl.Phis) foreach (var a in p.A) if (a.Op == Opc.Arg) inPhi.Add(a);
                Node? self = null;
                if (!Groups.NoFresh && G.EntryFresh(M, _calls) && B.Args.FirstOrDefault(a => a.I == 0) is { } a0 && !inPhi.Contains(a0)) self = a0;
                var entry = EntrySet(inPhi, self);
                var tracked = new HashSet<Node>(entry);
                foreach (var bl in B.Blocks) foreach (var n in bl.Code) if (Trackable(n)) tracked.Add(n);
                if (tracked.Count == 0 || (long)B.Blocks.Count * tracked.Count > 20_000) return null;
                return Flow(tracked, entry);
            }

            bool Trackable(Node n) => n.Op switch
            {
                Opc.Call => n.Kind == VK.Ref && n.X is MethodDesc fc && !Groups.NoFreshReturns && (n.Sub == (byte)CallKind.Direct ? G.FreshReturn(fc, _calls) : (G.S.CallTargetsOf(M, n.Id) ?? G.S.CallTargets(n)) is { Count: > 0 } ts && ts.All(t => G.FreshReturn(t, _calls))),
                Opc.NewObj => n.Kind == VK.Ref && n.X is MethodDesc c && n.Type is not ArrayType && c.OwningType is DefType { IsValueType: false } dt && !dt.IsDelegate && !dt.IsString && InitStores.KeepsThis(G.S, c),
                Opc.NewArr => true,
                Opc.Box => true,
                _ => false,
            };

            bool Empty(Node n) => n.Op switch
            {
                Opc.NewArr => true,
                Opc.NewObj => n.X is MethodDesc c && InitStores.MakesEmpty(G.S, c),
                Opc.Box => n.X is TypeDesc bt && !Counted(bt),
                _ => false,
            };

            /// <summary>Runs the flow to its fixed point, then once more recording each site's facts. Null: no fixed
            /// point within the passes (no proofs for the body).</summary>
            Dictionary<(Node, Node), (bool Fresh, bool Empty)>? Flow(HashSet<Node> tracked, HashSet<Node> self)
            {
                var ends = Ownership.FinallyEnds(B);
                var succs = new Dictionary<Block, List<Block>>();
                var preds = B.Blocks.ToDictionary(b => b, _ => new List<Block>());
                foreach (var b in B.Blocks)
                {
                    var s = b.Succs.Concat(ends.GetValueOrDefault(b) ?? []).Distinct().ToList();
                    succs[b] = s;
                    foreach (var t in s) preds[t].Add(b);
                }
                var order = ReversePostOrder(succs);
                var outs = new Dictionary<Block, Dictionary<Node, bool>>();
                var entry = B.Blocks[0];
                int passes = 0;
                for (bool changed = true; changed;)
                {
                    changed = false;
                    if (++passes > 40) { G._skippedBodies++; return null; }
                    foreach (var b in order)
                    {
                        var st = In(b, entry, preds[b], outs, self);
                        Transfer(b, st, tracked, null);
                        if (!outs.TryGetValue(b, out var old) || !Same(old, st)) { outs[b] = st; changed = true; }
                    }
                }
                var facts = new Dictionary<(Node, Node), (bool, bool)>();
                foreach (var b in order)
                {
                    var st = In(b, entry, preds[b], outs, self);
                    Transfer(b, st, tracked, facts);
                }
                return facts;
            }

            List<Block> ReversePostOrder(Dictionary<Block, List<Block>> succs)
            {
                var order = new List<Block>();
                var seen = new HashSet<Block>();
                void Visit(Block x)
                {
                    if (!seen.Add(x)) return;
                    var stack = new Stack<(Block, int)>();
                    stack.Push((x, 0));
                    var post = new List<Block>();
                    while (stack.Count > 0)
                    {
                        var (y, i) = stack.Pop();
                        if (i < succs[y].Count)
                        {
                            stack.Push((y, i + 1));
                            var t = succs[y][i];
                            if (seen.Add(t)) stack.Push((t, 0));
                        }
                        else post.Add(y);
                    }
                    post.Reverse();
                    order.AddRange(post);
                }
                Visit(B.Blocks[0]);
                foreach (var b in B.Blocks) Visit(b);
                return order;
            }

            // (a state: the fresh objects, each with whether it is still empty)
            static Dictionary<Node, bool> In(Block b, Block entry, List<Block> preds, Dictionary<Block, Dictionary<Node, bool>> outs, HashSet<Node> self)
            {
                var st = new Dictionary<Node, bool>();
                if (b == entry)
                {
                    if (preds.Count == 0) foreach (var x in self) st[x] = false;
                    return st;
                }
                bool first = true;
                foreach (var p in preds)
                {
                    if (!outs.TryGetValue(p, out var o)) continue;
                    if (first) { foreach (var (k, v) in o) st[k] = v; first = false; continue; }
                    foreach (var k in st.Keys.ToList())
                    {
                        if (!o.TryGetValue(k, out var w)) st.Remove(k);
                        else st[k] = st[k] && w;
                    }
                }
                return st;
            }

            static bool Same(Dictionary<Node, bool> a, Dictionary<Node, bool> b)
            {
                if (a.Count != b.Count) return false;
                foreach (var (k, v) in a) if (!b.TryGetValue(k, out var w) || v != w) return false;
                return true;
            }

            void Transfer(Block b, Dictionary<Node, bool> st, HashSet<Node> tracked, Dictionary<(Node, Node), (bool, bool)>? facts)
            {
                foreach (var n in b.Code)
                {
                    // (a site's facts are the state before the site: its container and its value as they were)
                    if (facts != null && IsSiteNode(n))
                        foreach (var a in n.A)
                            if (tracked.Contains(a)) facts[(n, a)] = st.TryGetValue(a, out var e) ? (true, e) : (false, false);
                    for (int j = 0; j < n.A.Length; j++)
                    {
                        var o = n.A[j];
                        if (!st.ContainsKey(o)) continue;
                        switch (n.Op)
                        {
                            case Opc.StFld when j == 0 && n.A.Length > 1:
                            case Opc.StElem when j == 0 && n.A.Length > 2:
                            {
                                var v = n.Op == Opc.StFld ? n.A[1] : n.A[2];
                                if (v.Op != Opc.LdNull && (v.Kind is VK.Ref or VK.Struct)) st[o] = false;
                                continue;
                            }
                            case Opc.LdFld or Opc.LdElem or Opc.LdLen when j == 0:
                            case Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release:
                                continue;
                            case Opc.Call when j == 0 && n.Sub == (byte)CallKind.Direct && n.X is MethodDesc c && G.KeepsArg0(c):
                                // (a method that keeps its object in: a constructor handing over, a field-only accessor; it
                                // may store into the object)
                                st[o] = false;
                                continue;
                            case Opc.Call when n.X is MethodDesc ac && ArrayCopyRole(ac, j) is int role && role > 0:
                                // (Array.Copy reads its source and stores into its destination: it keeps both in)
                                if (role == 2) st[o] = false;
                                continue;
                            case Opc.Call when !s_noMoveRoles && n.X is MethodDesc mc && MoveRole(mc, j) is int mrole && mrole > 0 && (mrole != 2 || !IsGrowInto(mc) || GrowIntoReturns(n)):
                                // (the runtime's moves of a list's items, Rt.MoveRange, MoveRotated and GrowInto: as Array.Copy, the
                                // destination filled; GrowInto also stores the destination into its container's slot, so its
                                // destination stays in only when a call that did so returns at once)
                                if (mrole >= 2) st[o] = false;
                                continue;
                        }
                        st.Remove(o);
                    }
                    if (tracked.Contains(n)) st[n] = Empty(n);
                }
                // (a value that is a phi's input on an edge out of the block goes into the phi: let out)
                if (st.Count > 0)
                    foreach (var succ in b.Succs)
                    {
                        for (int k = 0; k < succ.Preds.Count; k++)
                            if (succ.Preds[k] == b) foreach (var ph in succ.Phis) if (k < ph.A.Length) st.Remove(ph.A[k]);
                    }
            }

            /// <summary>The value is an object a persistent static holds (ProgramSolution.Persistent: only its type's static
            /// constructor stores it, once; nothing takes its address): it lives as long as the program, under .NET too, so
            /// a cycle through it frees nothing that .NET would free (2.5, 5.1's Persistent objects). Through casts and
            /// phis of such values.</summary>
            bool PersistentValue(Node v, int depth)
            {
                if (depth > 6) return false;
                switch (v.Op)
                {
                    case Opc.LdSFld when v.X is FieldDesc f && f.IsStatic && f.IsInitOnly && !f.IsThreadStatic:
                        return G.S.Persistent(f);
                    case Opc.CastClass or Opc.IsInst when v.A.Length > 0:
                        return PersistentValue(v.A[0], depth + 1);
                    case Opc.Phi:
                        foreach (var a in v.A) if (a.Op != Opc.LdNull && !PersistentValue(a, depth + 1)) return false;
                        return v.A.Length > 0;
                    default: return false;
                }
            }

            /// <summary>The runtime's item moves (Il2Wasm.Runtime.Rt): MoveRange(from, i, to, j, n), MoveRotated(from, head, to, n),
            /// GrowInto(container, old, fresh, n): 1 for the source, 2 for the destination, 3 for GrowInto's container, 0 else.</summary>
            internal static int MoveRole(MethodDesc m, int j)
            {
                if (m.OwningType is not MetadataType { } t || t.GetName() != "Rt" || t.GetNamespace() != "Il2Wasm.Runtime" || !m.Signature.IsStatic) return 0;
                return (m.GetName(), m.Signature.Length, j) switch
                {
                    ("MoveRange", 5, 0) or ("MoveRotated", 4, 0) or ("GrowInto", 4, 1) => 1,
                    ("MoveRange", 5, 2) or ("MoveRotated", 4, 2) or ("GrowInto", 4, 2) => 2,
                    ("GrowInto", 4, 0) => 3,
                    _ => 0,
                };
            }

            static bool IsGrowInto(MethodDesc m) => m.GetName() == "GrowInto" && MoveRole(m, 0) == 3;

            /// <summary>The call's result (GrowInto's: true when it moved the items and stored the new array) is only a
            /// branch's condition, and the way it takes on true is a block that only returns, with no value.</summary>
            bool GrowIntoReturns(Node call)
            {
                Node? cond = null; bool onTrue = true;
                foreach (var (u, j) in UsersOf(call))
                {
                    if (u.Op is Opc.Retain or Opc.Release) continue;
                    if (cond != null) return false;
                    if (u.Op == Opc.BrIf) { cond = u; continue; }
                    if (u.Op == Opc.Cmp && u.A.Length == 2 && u.A[1 - j].Op == Opc.Const && u.A[1 - j].I == 0 && (CmpOp)u.Sub is CmpOp.Eq or CmpOp.Ne)
                    {
                        var us = UsersOf(u).Where(x => x.Item1.Op is not (Opc.Retain or Opc.Release)).ToList();
                        if (us.Count != 1 || us[0].Item1.Op != Opc.BrIf) return false;
                        onTrue = (CmpOp)u.Sub == CmpOp.Ne;
                        cond = us[0].Item1;
                        continue;
                    }
                    return false;
                }
                if (cond == null || cond.Block.Succs.Count != 2 || cond.Block.Term != cond) return false;
                var to = cond.Block.Succs[onTrue ? 0 : 1];
                return to.Phis.Count == 0 && to.Code.Count == 1 && to.Code[0] is { Op: Opc.Ret, A.Length: 0 } && to.Preds.Count == 1;
            }

            /// <summary>Array.Copy and Array.ConstrainedCopy: 1 for the source array argument, 2 for the destination, 0 else.</summary>
            static int ArrayCopyRole(MethodDesc m, int j)
            {
                if (m.OwningType is not MetadataType { } t || t.GetName() != "Array" || t.GetNamespace() != "System" || m.GetName() is not ("Copy" or "ConstrainedCopy") || !m.Signature.IsStatic) return 0;
                int n = m.Signature.Length;
                if (n == 3) return j == 0 ? 1 : j == 1 ? 2 : 0;
                if (n == 5) return j == 0 ? 1 : j == 2 ? 2 : 0;
                return 0;
            }

            /// <summary>The flow of a constructor's <c>this</c> alone (EntryFresh's callers).</summary>
            public Dictionary<(Node, Node), (bool Fresh, bool Empty)>? SelfFlow(Node self)
            {
                if ((long)B.Blocks.Count > 20_000) return null;
                return Flow([self], [self]);
            }

            static bool IsSiteNode(Node n) => n.Op is Opc.StFld or Opc.StElem or Opc.StInd or Opc.InitObj or Opc.Call or Opc.Ret;

            const int Inf = int.MaxValue - 1, No = int.MaxValue;

            /// <summary>(c) the fewest field or element reads from x that give v on every path (ChainStores' Below on SSA
            /// def chains): 0 when v is x itself, No when some path gives something else. A phi in progress is Inf (a loop
            /// adds reads only); the budget bounds the walk.</summary>
            /// <summary>(c) on a fresh value (ChainStores' CtorHolds, ReturnsBelowReceiver): everything the value holds was
            /// read out of x (or is x itself where the value only holds what it read out of it). What it holds: what its
            /// constructor, or the fresh-returning call that made it, keeps of its arguments (GroupBuilder.Holds), and what
            /// this body stores into it, anywhere (flow-insensitive: a superset).</summary>
            bool HoldsOnlyBelow(Node v, Node x)
            {
                byte[]? holds = v.Op switch
                {
                    Opc.NewObj when v.X is MethodDesc c => G.CtorHolds(c, _calls),
                    Opc.NewArr => [],
                    Opc.Call when v.X is MethodDesc rm => G.CallHolds(M, v, rm, _calls),
                    _ => null,
                };
                if (holds == null) return false;
                for (int k = 0; k < holds.Length && k < v.A.Length; k++)
                {
                    if (holds[k] == 0) continue;
                    int budget = 64;
                    int d = Steps(v.A[k], x, new HashSet<Node>(), ref budget);
                    if (d >= Inf || d < (holds[k] == 2 ? 1 : 0)) return false;
                }
                foreach (var (u, j) in UsersOf(v))
                {
                    // (the uses that fill the object while the flow keeps it fresh: a call that keeps its object in may store
                    // anything into it; Array.Copy into it stores the source's elements, below x only when the source is x or
                    // read out of it. IL2WASM_NO_HOLDS_CALLS=1: as before, unsound, c230)
                    if (!s_noHoldsCalls && u.Op == Opc.Call && u.X is MethodDesc uc)
                    {
                        int mr = s_noMoveRoles ? 0 : MoveRole(uc, j);
                        if (mr == 3) return false;
                        if (mr == 2)
                        {
                            int sb2 = 64;
                            if (u.A.Length <= 1 || Steps(u.A[IsGrowInto(uc) ? 1 : 0], x, new HashSet<Node>(), ref sb2) >= Inf) return false;
                            continue;
                        }
                        if (ArrayCopyRole(uc, j) == 2)
                        {
                            int si = uc.Signature.Length == 3 || uc.Signature.Length == 5 ? 0 : -1;
                            if (si < 0 || u.A.Length <= si) return false;
                            int sb = 64;
                            if (Steps(u.A[si], x, new HashSet<Node>(), ref sb) >= Inf) return false;
                            continue;
                        }
                        if (j == 0 && u.Sub == (byte)CallKind.Direct && G.KeepsArg0(uc)) return false;
                    }
                    if (j != 0 || u.Op is not (Opc.StFld or Opc.StElem)) continue;
                    var w = u.Op == Opc.StFld ? u.A[1] : u.A[2];
                    if (w.Op == Opc.LdNull || w.Kind is not (VK.Ref or VK.Struct)) continue;
                    if (w.Kind == VK.Struct) return false;
                    int budget = 64;
                    int d = Steps(w, x, new HashSet<Node>(), ref budget);
                    if (d < 1 || d >= Inf) return false;
                }
                return true;
            }

            /// <summary>Per argument of a constructor or a method: what of it the object made keeps (0 nothing, 1 only what
            /// was read out of it, 2 the argument itself), from its stores into its own fresh object. Null: something else.</summary>
            internal byte[]? HoldsOf(bool ctor)
            {
                var self = ctor ? B.Args.FirstOrDefault(a => a.I == 0) : null;
                if (ctor && self == null) return null;
                var args = B.Args.Where(a => !(ctor && a.I == 0)).OrderBy(a => a.I).ToList();
                int n = M.Signature.Length + (ctor || M.Signature.IsStatic ? 0 : 1);
                var held = new byte[n];
                byte? Classify(Node w)
                {
                    if (w.Op == Opc.LdNull || w.Kind is not (VK.Ref or VK.Struct)) return 0;
                    if (w.Kind == VK.Struct) return null;
                    foreach (var a in B.Args)
                    {
                        if (ctor && a == self) continue;
                        int budget = 64;
                        int d = Steps(w, a, new HashSet<Node>(), ref budget);
                        if (d >= Inf) continue;
                        int idx = (int)a.I - (ctor ? 1 : 0);
                        if (idx < 0 || idx >= n) return null;
                        held[idx] = Math.Max(held[idx], (byte)(d == 0 ? 2 : 1));
                        return 0;
                    }
                    return null;
                }
                if (ctor)
                {
                    // (this: stores into it of what its arguments give, a constructor handing over with the same)
                    foreach (var b in B.Blocks)
                        foreach (var nd in b.Code)
                        {
                            if (nd.Op == Opc.StFld && nd.A.Length > 1 && nd.A[0] == self) { if (Classify(nd.A[1]) == null) return null; continue; }
                            if (nd.Op == Opc.Call && nd.A.Length > 0 && nd.A[0] == self && nd.X is MethodDesc bc && bc.IsConstructor)
                            {
                                if (bc.OwningType.IsObject) continue;
                                if (G.CtorHolds(bc, _calls) is not { } bh) return null;
                                for (int k = 0; k < bh.Length; k++) if (bh[k] != 0) { if (k + 1 >= nd.A.Length || Classify(nd.A[k + 1]) == null) return null; }
                            }
                        }
                    return held;
                }
                // (a method: each return is null, or a fresh object made here whose holds are its arguments')
                foreach (var b in B.Blocks)
                    if (b.Term is { Op: Opc.Ret } ret && ret.A.Length == 1)
                    {
                        var v = ret.A[0];
                        if (v.Op == Opc.LdNull) continue;
                        byte[]? h = v.Op switch
                        {
                            Opc.NewObj when v.X is MethodDesc c => G.CtorHolds(c, _calls),
                            Opc.NewArr => [],
                            _ => null,
                        };
                        if (h == null) return null;
                        for (int k = 0; k < h.Length; k++) if (h[k] != 0) { if (k >= v.A.Length || Classify(v.A[k]) == null) return null; }
                        foreach (var (u, j) in UsersOf(v))
                            if (j == 0 && u.Op is Opc.StFld or Opc.StElem && Classify(u.Op == Opc.StFld ? u.A[1] : u.A[2]) == null) return null;
                    }
                return held;
            }

            static int Steps(Node v, Node x, HashSet<Node> onPath, ref int budget)
            {
                if (v == x) return 0;
                if (--budget <= 0) return No;
                switch (v.Op)
                {
                    case Opc.LdFld when v.A.Length > 0:
                    {
                        int s = v.A[0].Kind == VK.Ref ? Steps(v.A[0], x, onPath, ref budget) : AddrSteps(v.A[0], x, onPath, ref budget);
                        return s >= Inf ? s : s + 1;
                    }
                    case Opc.LdElem when v.A.Length > 0:
                    {
                        int s = Steps(v.A[0], x, onPath, ref budget);
                        return s >= Inf ? s : s + 1;
                    }
                    case Opc.CastClass or Opc.IsInst when v.A.Length > 0:
                        return Steps(v.A[0], x, onPath, ref budget);
                    case Opc.Phi:
                    {
                        if (!onPath.Add(v)) return Inf;
                        int r = Inf;
                        foreach (var a in v.A)
                        {
                            int s = Steps(a, x, onPath, ref budget);
                            if (s == No) { r = No; break; }
                            r = Math.Min(r, s);
                        }
                        onPath.Remove(v);
                        return r;
                    }
                    default: return No;
                }
            }

            /// <summary>The reads from x to the struct an address names inside an object (x.S.T's address: x and one read).</summary>
            static int AddrSteps(Node a, Node x, HashSet<Node> onPath, ref int budget)
            {
                if (--budget <= 0) return No;
                switch (a.Op)
                {
                    case Opc.LdFldA when a.A.Length > 0:
                        return a.A[0].Kind == VK.Ref ? Steps(a.A[0], x, onPath, ref budget) : AddrSteps(a.A[0], x, onPath, ref budget);
                    case Opc.LdElemA when a.A.Length > 0:
                        return Steps(a.A[0], x, onPath, ref budget);
                    default: return No;
                }
            }
        }

        static bool IsRef(Node n) => n.Kind == VK.Ptr && n.Type is ByRefType;

        // ---- init-only delegate fields (IL2WASM_NO_DELEGATE_FIELD_TARGETS=1: the targets of every delegate of the field's type)
        Dictionary<FieldDesc, List<(MethodDesc M, Node V)>>? _delegateFieldStores;
        Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>>? _delegateCallers;
        Dictionary<TypeDesc, int>? _allIds;

        void EnsureDelegateFieldIndex()
        {
            if (_delegateFieldStores != null) return;
            _delegateFieldStores = new();
            _delegateCallers = new();
            _allIds = new();
            for (int i = 0; i < _all.Length; i++) _allIds.TryAdd(_all[i], i);
            foreach (var m in S.Methods.Items)
            {
                if (S.HeldBody(m) is not { } body) continue;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (n.Op == Opc.StFld && n.X is FieldDesc fd && !fd.IsStatic && fd.IsInitOnly && fd.FieldType.IsDelegate && n.A.Length > 1)
                            (_delegateFieldStores.TryGetValue(fd, out var l) ? l : _delegateFieldStores[fd] = []).Add((m, n.A[1]));
                        else if (n.Op is Opc.Call or Opc.NewObj && n.X is MethodDesc cm && !cm.IsVirtual && cm.Signature.Length > 0 && Enumerable.Range(0, cm.Signature.Length).Any(i => cm.Signature[i].IsDelegate))
                            (_delegateCallers.TryGetValue(cm, out var cl) ? cl : _delegateCallers[cm] = []).Add((m, n));
                    }
            }
        }

        /// <summary>The target types of the delegates an init-only delegate field can hold, when every store into it takes a delegate made in place
        /// (new D(target, ldftn): the delegate has no list, a delegate is immutable) directly or through the parameters of a non-virtual method or
        /// constructor and the calls that pass it (up to three hops); null when any store or call is not of that shape, the field's address is
        /// taken or reflection sets fields.</summary>
        IdSet? DelegateFieldTargets(FieldDesc f)
        {
            if (Environment.GetEnvironmentVariable("IL2WASM_NO_DELEGATE_FIELD_TARGETS") == "1") return null;
            EnsureDelegateFieldIndex();
            if (!_delegateFieldStores!.TryGetValue(f, out var stores) || stores.Count == 0) return null;
            if (S.KeyWrittenThrough(FKey(f)) || S.ReflectionSettable(f)) return null;
            IdSet acc = IdSet.Empty;
            foreach (var (m, v) in stores)
            {
                var r = ResolveDelegateTargets(m, v, 0);
                if (r == null) return null;
                acc = S.Pool.Join(acc, r.Value);
            }
            return acc;
        }

        IdSet? ResolveDelegateTargets(MethodDesc m, Node v, int hops)
        {
            switch (v.Op)
            {
                case Opc.NewObj when v.X is MethodDesc c && c.OwningType.IsDelegate && v.A.Length == 2 && v.A[1].Op is Opc.LdFtn or Opc.LdVirtFtn:
                    if (v.A[0].Op == Opc.LdNull) return IdSet.Empty;
                    if (S.ExactTypes(m, v.A[0]) is not { } ex) return null;
                    return S.Pool.Of(ex.Select(t => _allIds!.TryGetValue(t, out int i) ? i : -1).Where(i => i >= 0));
                case Opc.Phi:
                {
                    IdSet acc = IdSet.Empty;
                    foreach (var x in v.A)
                    {
                        if (x.Op == Opc.LdNull) continue;
                        var r = ResolveDelegateTargets(m, x, hops);
                        if (r == null) return null;
                        acc = S.Pool.Join(acc, r.Value);
                    }
                    return acc;
                }
                case Opc.CastClass when v.A.Length > 0:
                    return ResolveDelegateTargets(m, v.A[0], hops);
                case Opc.Arg when hops < 3 && !m.IsVirtual && _delegateCallers!.TryGetValue(m, out var callers) && callers.Count > 0:
                {
                    IdSet acc = IdSet.Empty;
                    int k = (int)v.I;
                    foreach (var (cm, call) in callers)
                    {
                        int idx = call.Op == Opc.NewObj ? k - 1 : k;
                        if (idx < 0 || idx >= call.A.Length) return null;
                        var r = ResolveDelegateTargets(cm, call.A[idx], hops + 1);
                        if (r == null) return null;
                        acc = S.Pool.Join(acc, r.Value);
                    }
                    return acc;
                }
                default: return null;
            }
        }

        static TypeDesc? IsArrayDataReference(MethodDesc cm) =>
            cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.GetName() == "GetArrayDataReference" && cm.Signature.Length == 1 && cm.Signature[0] is ArrayType
            && cm.OwningType is MetadataType { } t && t.GetName() == "MemoryMarshal" && t.GetNamespace() == "System.Runtime.InteropServices" ? cm.Instantiation[0] : null;

        /// <summary>The dependent handles' values (5.5's pseudo-hub): a dependent is held for its target, which can be
        /// any object; what it holds is what DependentHandle passes to WeakSlots.ExchangeDependent (Rt.AddressOf of
        /// the dependent), else anything.</summary>
        void AddDependents()
        {
            if (Groups.Trace != null && Environment.GetEnvironmentVariable("IL2WASM_GROUPS_KEYS") is { Length: > 0 } keyNames)
                foreach (var kv in _all.Where(t => t.IsValueType && t is MetadataType).SelectMany(t => ((MetadataType)t).GetFields().Where(f => !f.IsStatic && Counted(f.FieldType)).Select(f => new KeyValuePair<FieldDesc, int>(f, 0))).Where(h => keyNames.Split(';').Any(k => StableKey.Of(h.Key).Contains(k, StringComparison.Ordinal))))
                    Console.Error.WriteLine($"groups: key {StableKey.Of(kv.Key)}: " + (S.HoldsIds(FKey(kv.Key)) is { } ks ? ks.Items.Length + " types: " + string.Join(", ", ks.Items.ToArray().Take(8).Select(i => StableKey.Of(_all[i]))) : "Top"));
            if (Environment.GetEnvironmentVariable("IL2WASM_GROUPS_NO_DEPENDENT") == "1") return; // (measurement only: unsound)
            if (!ProgramState.Of(_all.Length > 0 ? _all[0].Context : null).DependentsSeen && !S.Methods.Items.Any(ProgramState.IsDependentSetter)) return;
            if (Environment.GetEnvironmentVariable("IL2WASM_NO_DEPENDENT_PAIRS") != "1" && AddDependentPairs()) return;
            IdSet? values = IdSet.Empty;
            // (the targets: the types DependentHandle's constructor is given as the target, Rt.LinkDependent's second argument there; the
            // setter reads the target back from the slot the constructor filled. Null when a constructor's target is unknown: every type)
            IdSet? targets = IdSet.Empty;
            foreach (var m in S.Methods.Items)
            {
                if (S.HeldBody(m) is not { } body) continue;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        // (WeakSlots.ExchangeDependent's second argument, Rt.LinkDependent's first: DependentHandle's
                        // constructor and setter)
                        if (n.Op is not (Opc.Call or Opc.NewObj) || n.X is not MethodDesc cm) continue;
                        if (Groups.Trace != null && n.Op is Opc.Call or Opc.NewObj && cm.OwningType is MetadataType dht && dht.GetName() == "DependentHandle" && dht.GetNamespace() == "System.Runtime" && cm.GetName() is ".ctor" or "UnsafeSetDependent" or "set_Dependent" or "SetDependent")
                            Console.Error.WriteLine($"groups: dependent caller {m} -> {cm}: args {string.Join(" | ", n.A.Select(a => a.Op + " " + a.Type + " " + (S.ExactTypes(m, a) is { } e ? e.Count().ToString() + " types" : "Top")))}");
                        if (Groups.Trace != null && n.Op is Opc.Call or Opc.NewObj && cm.OwningType is MetadataType cwt && cwt.GetName() == "ConditionalWeakTable`2" && cwt.Instantiation.Length == 2 && cwt.Instantiation[0].IsObject && cwt.Instantiation[1].IsObject && m.OwningType != cwt && !(m.OwningType is MetadataType mo && mo.ContainingType == cwt))
                            Console.Error.WriteLine($"groups: CWT<object,object> caller {m} -> {cm.GetName()}: args {string.Join(" | ", n.A.Select(a => a.Op + " " + a.Type + " " + (S.ExactTypes(m, a) is { } e ? e.Count().ToString() + " types" : "Top")))}");
                        int arg = cm.GetName() == "ExchangeDependent" && ProgramState.IsDependentSetter(cm) ? 1
                            : cm.GetName() == "LinkDependent" && cm.OwningType is MetadataType rt && rt.GetName() == "Rt" && rt.GetNamespace() == "Il2Wasm.Runtime" ? 0 : -1;
                        if (arg < 0) continue;
                        if (arg == 0 && m.IsConstructor && m.OwningType is MetadataType { } dhc && dhc.GetName() == "DependentHandle")
                        {
                            IdSet? tv = null;
                            if (n.A.Length > 1 && AddressOfArg(n.A[1]) is { } tobj && S.ExactTypes(m, tobj) is { } tex)
                                tv = S.Pool.Of(tex.Select(t => Array.IndexOf(_all, t)).Where(i => i >= 0));
                            targets = targets is { } ta && tv is { } tc ? S.Pool.Join(ta, tc) : null;
                            if (tv == null && Groups.Trace != null) Console.Error.WriteLine($"groups: dependent target unknown at {m}");
                        }
                        IdSet? v = null;
                        if (n.A.Length > arg && AddressOfArg(n.A[arg]) is { } obj && S.ExactTypes(m, obj) is { } ex)
                            v = S.Pool.Of(ex.Select(t => Array.IndexOf(_all, t)).Where(i => i >= 0));
                        if (v == null && Groups.Trace != null) Console.Error.WriteLine($"groups: dependent value unknown at {m}: {n.Op} {cm} arg {(n.A.Length > arg ? n.A[arg].Op + " " + n.A[arg].Type : "-")}");
                        values = values is { } a && v is { } c ? S.Pool.Join(a, c) : null;
                    }
            }
            var obj0 = _all[0].Context.GetWellKnownType(WellKnownType.Object);
            var h = NewHub(HubKind.Dependent, "dependent handles' values", values is { } vs ? SetNode(vs) : ConeNode(obj0));
            Close(h, "a dependent handle's value (held for its target)");
            // (each object can be a target: an edge from each type to the hub. An edge from the cone node, which points
            // to the types and from which no type points, left the hub unreached: a value that held its key, c200)
            if (targets is { } tgs && Environment.GetEnvironmentVariable("IL2WASM_NO_DEPENDENT_TARGETS") != "1") foreach (int x in tgs.Items) Edge(x, h.Node);
            else foreach (int x in ConeIds(obj0)) Edge(x, h.Node);
        }

        /// <summary>One dependent hub for each ConditionalWeakTable instantiation instead of one for the program: a key reaches the values
        /// of its own table, not every table's. Each DependentHandle is made and its dependent set only inside a Container of a
        /// ConditionalWeakTable (the sites' owners), the key types are the target argument of its constructor there and the values the
        /// dependent arguments of its constructor and setter; an unknown set is every type. False (the one hub as before) when a handle is
        /// made or set elsewhere, by a canonical (shared) instantiation, or when the runtime links a dependent anywhere but in
        /// DependentHandle itself. IL2WASM_NO_DEPENDENT_PAIRS=1: the one hub.</summary>
        bool AddDependentPairs()
        {
            static bool IsHandle(TypeDesc t) => t is MetadataType { } h && h.GetName() == "DependentHandle" && h.GetNamespace() == "System.Runtime";
            var groups = new Dictionary<TypeDesc, (IdSet? Keys, IdSet? Values)>();
            IdSet? Of(MethodDesc m, Node a)
            {
                if (S.ExactTypes(m, a) is not { } ex) return null;
                return S.Pool.Of(ex.Select(t => Array.IndexOf(_all, t)).Where(i => i >= 0));
            }
            foreach (var m in S.Methods.Items)
            {
                if (S.HeldBody(m) is not { } body) continue;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (n.Op is not (Opc.Call or Opc.NewObj) || n.X is not MethodDesc cm) continue;
                        // (the runtime's own dependents: only DependentHandle links and exchanges them)
                        if (cm.GetName() is "ExchangeDependent" or "LinkDependent" && !IsHandle(m.OwningType)) return false;
                        if (!IsHandle(cm.OwningType) || IsHandle(m.OwningType)) continue;
                        bool create = n.Op == Opc.NewObj && cm.IsConstructor;
                        bool setter = cm.GetName() is "UnsafeSetDependent" or "set_Dependent";
                        if (!create && !setter) continue;
                        var owner = m.OwningType;
                        if (owner is not MetadataType { Name: var _ } om || om.GetName() != "Container" || om.ContainingType is not MetadataType { } cwt || cwt.GetName() != "ConditionalWeakTable`2" || owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
                        var (k, v) = groups.TryGetValue(owner, out var g) ? g : (IdSet.Empty, IdSet.Empty);
                        int ai = create ? 1 : 1;
                        if (n.A.Length <= ai) return false;
                        var vals = Of(m, n.A[ai]);
                        v = v is { } v0 && vals is { } v1 ? S.Pool.Join(v0, v1) : null;
                        if (create)
                        {
                            var keys = Of(m, n.A[0]);
                            k = k is { } k0 && keys is { } k1 ? S.Pool.Join(k0, k1) : null;
                        }
                        groups[owner] = (k, v);
                    }
            }
            if (groups.Count == 0) return false;
            var obj0 = _all[0].Context.GetWellKnownType(WellKnownType.Object);
            foreach (var (owner, (keys, values)) in groups)
            {
                var h = NewHub(HubKind.Dependent, "dependent handles' values of " + StableKey.Of(owner), values is { } vs ? SetNode(vs) : ConeNode(obj0));
                Close(h, "a dependent handle's value (held for its target)");
                if (keys is { } ks) foreach (int x in ks.Items) Edge(x, h.Node);
                else foreach (int x in ConeIds(obj0)) Edge(x, h.Node);
            }
            return true;
        }

        /// <summary>The object of Rt.AddressOf(o), through a phi of it and a constant (dependent is null ? 0 : ...).</summary>
        static Node? AddressOfArg(Node a)
        {
            if (a.Op == Opc.Call && a.X is MethodDesc am && am.GetName() == "AddressOf" && a.A.Length == 1) return a.A[0];
            // (Rt.LinkDependent returns its first argument: the address it was given)
            if (a.Op == Opc.Call && a.X is MethodDesc lm && lm.GetName() == "LinkDependent" && lm.OwningType is MetadataType lt && lt.GetName() == "Rt" && a.A.Length > 0) return AddressOfArg(a.A[0]);
            if (a.Op == Opc.Phi)
            {
                Node? r = null;
                foreach (var x in a.A)
                {
                    if (x.Op == Opc.Const) continue;
                    var o = AddressOfArg(x);
                    if (o == null || r != null && r != o) return null;
                    r = o;
                }
                return r;
            }
            return null;
        }

        /// <summary>The slot type of a hub (a field's type, a box's struct, an array's element type), null for the
        /// dependents' pseudo-hub.</summary>
        static TypeDesc? SlotType(Hub h) => h.Kind switch
        {
            HubKind.Field or HubKind.Box => h.Type,
            HubKind.Elem or HubKind.MdElem => ((ArrayType)h.Type!).ElementType,
            _ => null,
        };

        /// <summary>A slot of the type may hold a value of type t (a struct: the slot's struct is or contains it).</summary>
        bool MayHold(Hub h, TypeDesc t)
        {
            var slot = SlotType(h);
            if (slot == null) return false;
            if (slot == t || h.Struct && HoldsStruct(h, t)) return true;
            if (slot.IsValueType || t.IsValueType) return false;
            return slot.IsObject || t.IsObject || slot.IsInterface || t.IsInterface || slot.CanCastTo(t) || t.CanCastTo(slot);
        }

        /// <summary>Each unproven store closes its hubs; a counted move nothing places closes every slot whose address
        /// escaped that may hold its type.</summary>
        void CloseFromSites()
        {
            var movedTypes = new HashSet<TypeDesc>();
            bool anyMove = false;
            foreach (var s in _sites)
            {
                foreach (var h in s.Hubs) { h.Stores++; if (s.Reason != StoreReason.Fallback) h.Proven++; }
                if (s.Reason != StoreReason.Fallback) continue;
                foreach (var h in s.Hubs) Close(h, "an unproven store in " + StableKey.Of(s.M));
                if (s.Unknown && s.Shape == Shape.Move) { if (s.ValueType != null) movedTypes.Add(s.ValueType); else anyMove = true; }
            }
            foreach (var h in _hubs)
            {
                if (h.Closing || !h.AddressEscaped || SlotType(h) == null) continue;
                if (anyMove) { Close(h, "a block move of references nothing places"); continue; }
                foreach (var t in movedTypes)
                    if (MayHold(h, t)) { Close(h, "a block move of " + StableKey.Of(t) + " nothing places"); break; }
            }
        }

        int[] _comp = [];
        readonly List<List<int>> _members = [];
        readonly List<bool> _capable = [];

        /// <summary>Tarjan's strongly connected components (iterative), over every node; a component of one node without
        /// an edge to itself is no component (a type's own cycle passes through a hub).</summary>
        void Components()
        {
            int total = _adj.Count;
            _comp = new int[total];
            Array.Fill(_comp, -1);
            var index = new int[total]; var low = new int[total]; var onStack = new bool[total];
            Array.Fill(index, -1);
            var stack = new Stack<int>();
            int next = 0;
            var work = new Stack<(int v, int i)>();
            for (int root = 0; root < total; root++)
            {
                if (index[root] >= 0 || _adj[root].Count == 0) continue;
                work.Push((root, 0));
                index[root] = low[root] = next++; stack.Push(root); onStack[root] = true;
                while (work.Count > 0)
                {
                    var (v, i) = work.Pop();
                    if (i < _adj[v].Count)
                    {
                        work.Push((v, i + 1));
                        int w = _adj[v][i];
                        if (index[w] < 0) { index[w] = low[w] = next++; stack.Push(w); onStack[w] = true; work.Push((w, 0)); }
                        else if (onStack[w]) low[v] = Math.Min(low[v], index[w]);
                        continue;
                    }
                    if (work.Count > 0) { var p = work.Peek().v; low[p] = Math.Min(low[p], low[v]); }
                    if (low[v] != index[v]) continue;
                    var comp = new List<int>();
                    int x;
                    do { x = stack.Pop(); onStack[x] = false; comp.Add(x); } while (x != v);
                    if (comp.Count < 2) continue;
                    int id = _members.Count;
                    _members.Add(comp);
                    _capable.Add(comp.Any(m => _hubOfNode[m] is { Closing: true }));
                    foreach (int m in comp) _comp[m] = id;
                }
            }
        }

        bool HubCapable(Hub h) => _comp[h.Node] >= 0 && _capable[_comp[h.Node]];

        // ---- the exclusive-part and up-reference proofs (5.2 a, b), measured: lowering has no part kinds yet (the
        // part protocol's calls are in Runtime.cs; PartAttach, PartDetach and UpStore are not lowered), so the proven
        // up edges are not taken out of the graph; the report says what taking them out would change

        internal string UpReport = "";

        /// <summary>The type nodes a hub's slots can hold (through the pass-through nodes), or null past the limit.</summary>
        HashSet<int>? TargetTypes(Hub h, int limit)
        {
            var r = new HashSet<int>();
            var seen = new HashSet<int>();
            var work = new Stack<int>(_adj[h.Node]);
            while (work.Count > 0)
            {
                int x = work.Pop();
                if (!seen.Add(x)) continue;
                if (x < N || _pseudoType.TryGetValue(x, out int pt) && (x = pt) >= 0) { r.Add(x); if (r.Count > limit) return null; continue; }
                if (_hubOfNode[x] != null) continue;
                foreach (int y in _adj[x]) work.Push(y);
            }
            return r;
        }

        List<int>[]? _rev;

        /// <summary>The hubs whose slots can hold type t (back through the pass-through nodes).</summary>
        IEnumerable<Hub> HoldersOf(int t)
        {
            if (_rev == null)
            {
                _rev = new List<int>[_adj.Count];
                for (int i = 0; i < _adj.Count; i++) foreach (int j in _adj[i]) (_rev[j] ??= []).Add(i);
            }
            var seen = new HashSet<int>();
            var work = new Stack<int>(_rev[t] ?? []);
            while (work.Count > 0)
            {
                int x = work.Pop();
                if (!seen.Add(x) || x < N) continue;
                if (_hubOfNode[x] is { } h) { yield return h; continue; }
                foreach (int y in _rev[x] ?? []) work.Push(y);
            }
        }

        // ---- part pairs (5.2 a, b), applied: a field that holds a part (the slot, D) and the part's back reference to its
        // owner (U). The run-time protocol (Runtime.cs Rt.PartAttach and its kin, Lower/Parts.cs) keeps U uncounted while
        // the part is in its owner's slot and nothing else holds it; it checks at each attach that U is the owner (so no
        // static pairing of the stores is needed) and falls back to a counted U where it is not. What this proves is only
        // that the pair is well formed (the slot's types all have U, U's all have the slot) and that, with U's edge out,
        // no part type is on a cycle-capable component: the object then has the part encoding of counts, not an arena's.

        /// <summary>The slot fields of the pairs, and their Up fields.</summary>
        internal readonly Dictionary<FieldDesc, FieldDesc> PartUp = new();
        internal readonly List<(TypeDesc Type, FieldDesc Up)> PartTypes = [];

        bool PartsThreadLocal(IEnumerable<int> types)
        {
            if (!S.Threaded) return true;
            var esc = S.ThreadEscape;
            if (esc.All) return false;
            foreach (int i in types) if (esc.MayShare(null, _all[i])) return false;
            return true;
        }

        static bool IsClassField(FieldDesc f) => f.FieldType is DefType { IsValueType: false, IsInterface: false } && !f.FieldType.IsString && !f.IsStatic;

        void DetectParts()
        {
            if (Groups.NoParts) return;
            var tried = new HashSet<Hub>();
            for (bool again = true; again;)
            {
                again = false;
                foreach (var u in _hubs.ToList())
                {
                    if (u.Kind != HubKind.Field || u.Field == null || u.Struct || u.AddressEscaped || !IsClassField(u.Field) || !HubCapable(u) || !tried.Add(u)) continue;
                    if (u.Field.OwningType is not DefType { IsValueType: false, IsInterface: false } pt) continue;
                    var tu = TargetTypes(u, 64);
                    if (tu is not { Count: > 0 }) continue;
                    // the slot: the one field over the Up field's targets (and their bases) that can hold the part
                    FieldDesc? slot = null; bool ok = true;
                    foreach (int ti in tu)
                    {
                        if (_all[ti] is not DefType { IsValueType: false } ct) { ok = false; break; }
                        for (var b = ct; b != null && ok; b = b.BaseType)
                            foreach (var f in InstanceFields(b))
                                if (IsClassField(f) && !f.FieldType.IsObject && pt.CanCastTo(f.FieldType))
                                { if (slot == null) slot = f; else if (slot != f) { ok = false; break; } }
                    }
                    if (!ok || slot == null || slot == u.Field || PartUp.ContainsKey(slot) || PartUp.ContainsValue(u.Field)) continue;
                    // reflection may set either field (a part's invariant spans both, so one settable field breaks it)
                    if (S.ReflectionSettable(slot) || S.ReflectionSettable(u.Field)) { if (Groups.Trace == "2") Console.Error.WriteLine($"groups: part rejected: reflection ({StableKey.Of(slot)} <- {StableKey.Of(u.Field)})"); continue; }
                    if (!_fieldHubs.TryGetValue(slot, out var d) || d.AddressEscaped || d.Struct) continue;
                    // every object the slot can hold is a part (has the Up field)
                    var td = TargetTypes(d, 64);
                    if (td is not { Count: > 0 } || td.Any(t => _all[t] is not DefType dt || !dt.CanCastTo(pt))) continue;
                    // the owner makes its parts: every store of the slot is of null or of a fresh object (the part is held by one
                    // owner, as an exclusive part is; a slot many owners store the same object into, a list's head the nodes'
                    // `list`, is the other direction of a pair that is none: LinkedList's, whose nodes all refer to the list)
                    if (!Groups.PartsBreak && _sites.Any(s => s.Hubs.Contains(d) && s.Reason != StoreReason.Null && !s.ValueFresh)) { if (Groups.Trace == "2") Console.Error.WriteLine($"groups: part rejected: {StableKey.Of(slot)} is stored a value that is not fresh"); continue; }
                    // the parts have no finalizer (a finalizer would read the Up field while its owner is being freed)
                    var parts = Enumerable.Range(0, N).Where(i => _all[i] is DefType { IsValueType: false } x && x.CanCastTo(pt)).ToList();
                    if (parts.Any(i => Il2Wasm.IL.Lower.IlCompiler.FinalizerOf(_all[i]) != null)) continue;
                    if (!PartsThreadLocal(parts.Concat(tu))) continue;
                    // (what if: the Up edge out; the parts must be on no cycle-capable component after it)
                    var savedAdj = _adj[u.Node].ToList();
                    var comp0 = _comp; var members0 = _members.ToList(); var capable0 = _capable.ToList();
                    _adj[u.Node].Clear();
                    _members.Clear(); _capable.Clear();
                    Components();
                    bool free = Groups.PartsBreak || parts.All(i => _comp[i] < 0);
                    if (Groups.Trace == "2") Console.Error.WriteLine($"groups: part trial {StableKey.Of(slot)} <- {StableKey.Of(u.Field)}: parts {string.Join(",", parts.Select(i => StableKey.Of(_all[i]) + (_comp[i] < 0 ? "(no comp)" : _capable[_comp[i]] ? "(capable)" : "(not capable)")))}: {(free ? "taken" : "no")}");
                    if (!free)
                    {
                        _adj[u.Node].AddRange(savedAdj);
                        _comp = comp0; _members.Clear(); _members.AddRange(members0); _capable.Clear(); _capable.AddRange(capable0);
                        continue;
                    }
                    PartUp[slot] = u.Field;
                    foreach (int i in parts) PartTypes.Add((_all[i], u.Field));
                    again = true;
                }
            }
        }

        // ---- part lists (5.2 b, the exclusive-part list): the part slot is a field of the owner holding a List<P> (P the
        // part's class), the Up field is the part's back reference to the owner. Static side, what makes the protocol
        // (Runtime.cs PartListAttach and its kin) sound and leak free:
        //  - the owner's field is the only slot of the program that holds a List<P>, and is stored only a new List<P> or null;
        //  - every call that adds or removes an element (Add, Insert, set_Item, RemoveAt, Remove, Clear) has the load of that
        //    field for its receiver (the owner is then at hand to wrap the call), and none goes through the collection
        //    interfaces; the methods that remove without a wrapper (RemoveAll, RemoveRange, InsertRange, AddRange) are not reached;
        //  - every store of a part's Up field of a part not new in its method is followed by the Add of that part to the same
        //    owner's list, in the same block with nothing in between that could change either (so the Up field is set first
        //    and the Add attaches: the other order would leave the part counted, a cycle that leaks);
        //  - the parts have no finalizer; and, with the Up edge out, the owner, the list, its array and the parts are on no
        //    cycle-capable component.
        // The run time takes care of the rest: a list held from outside when its owner dies (an enumerator) keeps the owner.
        internal static HashSet<string> WrappedListMethods => PartListNames.Wrapped;
        static readonly HashSet<string> UnwrappedListMutators = ["RemoveAll", "RemoveRange", "InsertRange", "AddRange"];
        internal readonly List<(MethodDesc M, Node N, MethodDesc Callee)> _listCalls = [];
        internal readonly List<(MethodDesc M, ArrayType Type)> _newArrays = [];
        internal readonly HashSet<TypeDesc> _ifaceListElems = new();
        internal readonly Dictionary<FieldDesc, (FieldDesc Up, TypeDesc ListType)> PartLists = new();

        void DetectPartLists()
        {
            if (Groups.NoPartLists) return;
            var tried = new HashSet<Hub>();
            foreach (var u in _hubs.ToList())
            {
                if (u.Kind != HubKind.Field || u.Field == null || u.Struct || u.AddressEscaped || !IsClassField(u.Field) || !HubCapable(u) || !tried.Add(u)) continue;
                if (u.Field.OwningType is not DefType { IsValueType: false, IsInterface: false } pt || PartUp.ContainsValue(u.Field)) continue;
                var tu = TargetTypes(u, 64);
                if (tu is not { Count: > 0 }) continue;
                // the slot: the one field over the Up field's targets that holds a List<P>
                FieldDesc? slot = null; bool ok = true;
                foreach (int ti in tu)
                {
                    if (_all[ti] is not DefType { IsValueType: false } ct) { ok = false; break; }
                    for (var b = ct; b != null && ok; b = b.BaseType)
                        foreach (var f in InstanceFields(b))
                            if (f.FieldType is MetadataType { IsInterface: false } lt && lt.GetName() == "List`1" && lt.GetNamespace() == "System.Collections.Generic" && lt.Instantiation.Length == 1 && lt.Instantiation[0] == pt)
                            { if (slot == null) slot = f; else if (slot != f) { ok = false; break; } }
                }
                if (!ok || slot == null || PartLists.ContainsKey(slot) || !_fieldHubs.TryGetValue(slot, out var d) || d.AddressEscaped || d.Struct) continue;
                var listType = (MetadataType)slot.FieldType;
                // reflection may set the slot, the Up field or the list's own fields (as part pairs: the part protocol is not atomic)
                if (S.ReflectionSettable(slot) || S.ReflectionSettable(u.Field) || ListFields(listType).Any(S.ReflectionSettable)) { Why("reflection"); continue; }
                int lti = Array.IndexOf(_all, listType);
                if (lti < 0) { Why("the list type is not constructed"); continue; }
                // the slot is stored only a new list or null
                bool listsOk = true;
                foreach (var s in _sites)
                    if (s.Hubs.Contains(d) && s.Reason != StoreReason.Null && !(s.Value is { Op: Opc.NewObj, X: MethodDesc lc } && lc.OwningType == listType)) { listsOk = false; break; }
                if (!listsOk) { Why("the slot is stored something else"); continue; }
                // the methods that remove without a wrapper are not reached
                if (S.Methods.Items.Any(m => m.OwningType == listType && UnwrappedListMutators.Contains(m.GetName()))) { Why("RemoveAll/RemoveRange/InsertRange/AddRange reached"); continue; }
                if (_ifaceListElems.Contains(pt)) { Why("a collection interface's mutator is called"); continue; }
                // every wrapped call has the owner's load of the slot for its receiver
                bool callsOk = true;
                foreach (var (cmM, n, cm) in _listCalls)
                    if (cm.OwningType == listType && cmM.OwningType != listType && WrappedListMethods.Contains(cm.GetName()) && !(n.A.Length > 0 && n.A[0].Op == Opc.LdFld && n.A[0].X == slot)) { callsOk = false; Why("a wrapped call whose receiver is not the load of the slot: " + cm.GetName() + " in " + StableKey.Of(cmM) + ", receiver " + (n.A.Length > 0 ? n.A[0].Op.ToString() : "none")); break; }
                if (!callsOk) continue;
                // the proofs of the exclusive part (5.2 a, b): every element that enters the list has the owner for its Up field, and
                // the Up field is stored only so (the run time attaches a part whose Up field is the owner and counts the slot's
                // reference of any other; this is what makes the second case none)
                var upField = u.Field;
                bool addsOk = true;
                foreach (var (m, n, cm) in _listCalls)
                {
                    if (cm.OwningType != listType || m.OwningType == listType || !WrappedListMethods.Contains(cm.GetName())) continue;
                    var el = ElementArg(n, cm.GetName(), out bool adds);
                    if (!adds) continue;
                    if (el == null || !EntersWithOwner(m, n, el, slot, upField)) { addsOk = false; Why("an element added whose Up field is not shown to be the owner in " + StableKey.Of(m)); break; }
                }
                if (!addsOk && !Groups.PartListsBreak) continue;
                bool storesOk = true;
                foreach (var s in _sites)
                {
                    if (!s.Hubs.Contains(u) || s.Reason == StoreReason.Null || Groups.PartListsBreak) continue;
                    if (AddFollows(s, slot, listType) || BuilderParam(s.M, upField, pt) >= 0 && IsBuilderStore(s.M, s.N, upField)) continue;
                    storesOk = false; Why("an Up store that is not followed by the Add and is no builder's in " + StableKey.Of(s.M)); break;
                }
                if (!storesOk) continue;
                // the arrays of the parts are the list's: none made elsewhere (their elements are counted references)
                var partArray = Array.Find(_all, t => t is ArrayType at && at.IsSzArray && at.ElementType == pt) as ArrayType;
                if (partArray != null && _newArrays.Any(x => x.Type == partArray && x.M.OwningType != listType)) { Why("an array of the parts made outside the list"); continue; }
                var parts = Enumerable.Range(0, N).Where(i => _all[i] is DefType { IsValueType: false } x && x.CanCastTo(pt)).ToList();
                if (parts.Any(i => Il2Wasm.IL.Lower.IlCompiler.FinalizerOf(_all[i]) != null)) { Why("a part has a finalizer"); continue; }
                if (!PartsThreadLocal(parts.Concat(tu).Append(lti).Concat(Array.FindIndex(_all, t => t is ArrayType at && at.IsSzArray && at.ElementType == pt) is var ai && ai >= 0 ? [ai] : []))) { Why("a type of the pair may be reached by two threads"); continue; }
                // (what if: the Up edge out; the owners, the list, its array and the parts must be on no cycle-capable component)
                var owners = tu.Select(t => t).ToList();
                var arrNode = Array.FindIndex(_all, t => t is ArrayType at && at.IsSzArray && at.ElementType == pt);
                var must = new List<int>(parts); must.AddRange(owners); must.Add(lti); if (arrNode >= 0) must.Add(arrNode);
                var cutHub = partArray != null && _elemHubs.TryGetValue(partArray, out var eh) ? eh : null;
                if (cutHub == null) { Why("the parts' array has no hub"); continue; }
                var savedAdj = _adj[cutHub.Node].ToList(); var savedUp = _adj[u.Node].ToList();
                var comp0 = _comp; var members0 = _members.ToList(); var capable0 = _capable.ToList();
                _adj[cutHub.Node].Clear(); _adj[u.Node].Clear();
                _members.Clear(); _capable.Clear();
                Components();
                bool free = Groups.PartListsBreak || must.All(i => _comp[i] < 0 || !_capable[_comp[i]]);
                if (Groups.Trace == "2") Console.Error.WriteLine($"groups: part list trial {StableKey.Of(slot)} <- {StableKey.Of(u.Field)}: {(free ? "taken" : "no: " + string.Join(",", must.Where(i => _comp[i] >= 0 && _capable[_comp[i]]).Select(i => StableKey.Of(_all[i]))))}");
                if (!free)
                {
                    _adj[cutHub.Node].AddRange(savedAdj); _adj[u.Node].AddRange(savedUp);
                    _comp = comp0; _members.Clear(); _members.AddRange(members0); _capable.Clear(); _capable.AddRange(capable0);
                    continue;
                }
                PartLists[slot] = (u.Field, listType);
                foreach (int i in parts) PartTypes.Add((_all[i], u.Field));
            }
        }

        IEnumerable<FieldDesc> ListFields(MetadataType listType)
        {
            for (DefType? b = listType; b != null; b = b.BaseType)
                foreach (var f in InstanceFields(b)) yield return f;
        }

        static void Why(string why) { if (Groups.Trace == "2") Console.Error.WriteLine("groups: part list rejected: " + why); }

        /// <summary>The element a call adds to the list (Add: the argument; Insert and set_Item: the last), and whether the call adds one.</summary>
        static Node? ElementArg(Node call, string name, out bool adds)
        {
            adds = name is "Add" or "Insert" or "set_Item";
            if (!adds) return null;
            int i = name == "Add" ? 1 : 2;
            return call.A.Length > i ? call.A[i] : null;
        }

        static bool CleanBetween(Block blk, Node from, Node to)
        {
            var code = blk.Code;
            int i = code.IndexOf(from), j = code.IndexOf(to);
            if (i < 0 || j <= i) return false;
            for (int k = i + 1; k < j; k++)
                if (code[k].Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.Throw or Opc.Intrinsic or Opc.StFld or Opc.StElem or Opc.StInd or Opc.InitObj or Opc.StSFld) return false;
            return true;
        }

        /// <summary>The element added by `call` has the owner (the base of the load that is the call's receiver) for its Up field: its
        /// Up field was stored the owner just before, in the same block (the part moved to a new owner), or it is the result of a
        /// builder that stores the owner passed as its argument into the new part it returns (Frames' `Build(e, ...)`).</summary>
        bool EntersWithOwner(MethodDesc m, Node call, Node el, FieldDesc slot, FieldDesc up)
        {
            var recv = call.A[0];
            if (recv.Op != Opc.LdFld || recv.X != slot || recv.A.Length == 0) return false;
            var owner = recv.A[0];
            // (the Up field stored just before)
            foreach (var s in _sites)
                if (s.M == m && s.N.Block == call.Block && s.Base == el && s.Value == owner && s.N.Op == Opc.StFld && CleanBetween(call.Block, s.N, call)) return true;
            // (a builder's result)
            if (el.Op == Opc.Call && el.X is MethodDesc b && (CallKind)el.Sub == CallKind.Direct && el.Block == call.Block)
            {
                int i = BuilderParam(b, up, (TypeDesc)up.OwningType);
                if (i >= 0 && i < el.A.Length && el.A[i] == owner && CleanBetween(call.Block, el, call)) return true;
            }
            return false;
        }

        readonly Dictionary<(MethodDesc, FieldDesc), (int Param, Node? Store)> _builders = new();

        /// <summary>A method whose one return is a new part, whose Up field the one store of that field in the method sets from the
        /// method's parameter i (the owner given at the call); i, or -1.</summary>
        int BuilderParam(MethodDesc b, FieldDesc up, TypeDesc part)
        {
            if (_builders.TryGetValue((b, up), out var r)) return r.Param;
            int param = -1; Node? store = null;
            if (S.HeldBody(b) is { } body)
            {
                var rets = body.Blocks.SelectMany(x => x.Code).Where(n => n.Op == Opc.Ret).ToList();
                var ups = body.Blocks.SelectMany(x => x.Code).Where(n => n.Op == Opc.StFld && n.X == up).ToList();
                if (rets.Count == 1 && rets[0].A.Length == 1 && rets[0].A[0] is { Op: Opc.NewObj } nr && nr.Type is { } nt && nt.CanCastTo(part) && ups.Count == 1
                    && ups[0].A[0] == nr && ups[0].A[1].Op == Opc.Arg && ups[0].A[1].I is long ai && ai >= 0 && ai < body.Args.Length)
                { param = (int)ai; store = ups[0]; }
            }
            _builders[(b, up)] = (param, store);
            return param;
        }

        bool IsBuilderStore(MethodDesc b, Node n, FieldDesc up) => _builders.TryGetValue((b, up), out var r) && r.Store == n;

        /// <summary>The store of an Up field (container the part p, value the owner q) is followed in its block by the Add of p to
        /// q's list: the call with the load of the slot from q for its receiver and p for its argument, with no call or heap
        /// write in between.</summary>
        bool AddFollows(Site s, FieldDesc slot, TypeDesc listType)
        {
            if (s.Base == null || s.Value == null) return false;
            foreach (var (m, n, cm) in _listCalls)
            {
                if (m != s.M || n.Block != s.N.Block || cm.OwningType != listType || cm.GetName() != "Add" || n.A.Length < 2) continue;
                if (n.A[0].Op != Opc.LdFld || n.A[0].X != slot || n.A[0].A.Length == 0 || n.A[0].A[0] != s.Value || n.A[1] != s.Base) continue;
                var code = s.N.Block.Code;
                int i = code.IndexOf(s.N), j = code.IndexOf(n);
                if (i < 0 || j <= i) continue;
                bool clean = true;
                for (int k = i + 1; k < j; k++)
                    if (code[k].Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.Throw or Opc.Intrinsic or Opc.StFld or Opc.StElem or Opc.StInd) { clean = false; break; }
                if (clean) return true;
            }
            return false;
        }

        /// <summary>The proofs, and what removing the up edges they prove would do to the components and the sites.</summary>
        void MeasureUp()
        {
            if (Groups.NoChainProofs) return;
            var byHub = new Dictionary<Hub, List<Site>>();
            foreach (var s in _sites) foreach (var h in s.Hubs) { if (!byHub.TryGetValue(h, out var l)) byHub[h] = l = []; l.Add(s); }
            // (a) part slots: a class's reference field every store into which is of null or of a fresh object, whose
            // targets no other slot of any object can hold, and whose address goes nowhere
            var parts = new Dictionary<Hub, HashSet<int>>();
            foreach (var h in _hubs)
            {
                if (h.Kind != HubKind.Field || h.Struct || h.AddressEscaped || h.Why is { } w && !w.StartsWith("an unproven store")) continue;
                if (!byHub.TryGetValue(h, out var ss) || ss.Any(s => s.Shape != Shape.Direct || s.Hubs.Length != 1 || !(s.Reason == StoreReason.Null || s.ValueFresh))) continue;
                if (TargetTypes(h, 64) is not { Count: > 0 } ts) continue;
                if (ts.Any(t => HoldersOf(t).Any(o => o != h))) continue;
                parts[h] = ts;
            }
            // (b) up slots: a field of the parts' types holding their containers, each store of which is of null or
            // paired with the part store of the same object into that container, in the same block with no call between
            var ups = new List<Hub>();
            var upSet = new HashSet<Hub>();
            var usedAsPart = new HashSet<Hub>();
            var containersOf = new Dictionary<Hub, HashSet<int>>();
            foreach (var d in parts.Keys)
                containersOf[d] = [.. (_rev![d.Node] ?? []).Where(x => x < N)];
            foreach (var u in _hubs)
            {
                if (u.Kind != HubKind.Field || u.Struct || u.AddressEscaped || usedAsPart.Contains(u) || u.Why is { } w && !w.StartsWith("an unproven store")) continue;
                if (!byHub.TryGetValue(u, out var ss) || ss.Count == 0) continue;
                var uTargets = TargetTypes(u, 64);
                var uContainers = (_rev![u.Node] ?? []).Where(x => x < N).ToHashSet();
                if (uTargets == null) continue;
                bool ok = true;
                var paired = new HashSet<Hub>();
                foreach (var s in ss)
                {
                    if (s.Reason == StoreReason.Null) continue;
                    if (s.Shape != Shape.Direct || s.Base == null || s.Value == null) { ok = false; break; }
                    var pair = _sites.FirstOrDefault(t => t.M == s.M && t.Hubs.Length == 1 && t.Hubs[0] != u && parts.ContainsKey(t.Hubs[0]) && !upSet.Contains(t.Hubs[0])
                        && t.Base == s.Value && t.Value == s.Base && t.N.Block == s.N.Block
                        && NoCallBetween(s.N, t.N) && uContainers.IsSubsetOf(parts[t.Hubs[0]]) && uTargets.IsSubsetOf(containersOf[t.Hubs[0]]));
                    if (pair == null) { ok = false; break; }
                    paired.Add(pair.Hubs[0]);
                }
                // (an up slot is not also a part slot another up slot pairs with: a ring of two picks one)
                if (ok) { ups.Add(u); upSet.Add(u); usedAsPart.UnionWith(paired); }
            }
            int typesBefore = Enumerable.Range(0, N).Count(t => _comp[t] >= 0 && _capable[_comp[t]]);
            int sitesBefore = _sites.Count(s => s.Hubs.Any(HubCapable));
            // (what if: the up hubs' edges out; components again, then back)
            var saved = ups.ToDictionary(u => u, u => _adj[u.Node].ToList());
            var comp0 = _comp; var members0 = _members.ToList(); var capable0 = _capable.ToList();
            foreach (var u in ups) _adj[u.Node].Clear();
            _members.Clear(); _capable.Clear();
            Components();
            int typesAfter = Enumerable.Range(0, N).Count(t => _comp[t] >= 0 && _capable[_comp[t]]);
            int sitesAfter = _sites.Count(s => s.Hubs.Any(HubCapable));
            foreach (var (u, e) in saved) _adj[u.Node].AddRange(e);
            _comp = comp0; _members.Clear(); _members.AddRange(members0); _capable.Clear(); _capable.AddRange(capable0);
            if (Groups.Trace == "2") foreach (var d in parts.Keys) UpReport += $"  part slot {d.Name}\n";
            UpReport += $"groups: up proof (measured, not applied): {parts.Count} part slots, {ups.Count} up slots ({string.Join(", ", ups.Take(6).Select(u => u.Name))}); removing them: cycle-capable types {typesBefore} -> {typesAfter}, sites in capable components {sitesBefore} -> {sitesAfter}\n";
        }

        static bool NoCallBetween(Node a, Node b)
        {
            var code = a.Block.Code;
            int i = code.IndexOf(a), j = code.IndexOf(b);
            if (i < 0 || j < 0) return false;
            for (int k = Math.Min(i, j) + 1; k < Math.Max(i, j); k++)
                if (code[k].Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.Throw or Opc.Intrinsic or Opc.StFld or Opc.StElem or Opc.StInd) return false;
            return true;
        }

        public GroupFacts Run()
        {
            var facts = new GroupFacts(S);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            PseudoNodes();
            BuildGraph();
            AddDependents();
            FillPseudoNodes();
            // (measurement only, unsound: IL2WASM_GROUPS_CUT="hubname;hubname": the edges out of the hubs whose names contain these are dropped)
            if (Environment.GetEnvironmentVariable("IL2WASM_GROUPS_CUT") is { Length: > 0 } cut)
                foreach (var h in _hubs) if (cut.Split(';').Any(c => h.Name.Contains(c, StringComparison.Ordinal))) { _edges -= _adj[h.Node].Count; _adj[h.Node].Clear(); }
            long graphMs = clock.ElapsedMilliseconds;
            ScanBodies();
            CloseFromSites();
            SealOwnedArrays();
            long scanMs = clock.ElapsedMilliseconds - graphMs;
            Components();
            UnsealCapable();
            UnshortcutCapable();
            DetectParts();
            DetectPartLists();
            if (Groups.Trace != null) MeasureUp();
            long sccMs = clock.ElapsedMilliseconds - graphMs - scanMs;
            // (the groups numbered by their smallest type id: the numbers do not depend on the order the search met them)
            var capableComps = Enumerable.Range(0, _members.Count).Where(c => _capable[c])
                .Select(c => (c, types: _members[c].Select(m => m < N ? m : _pseudoType.GetValueOrDefault(m, -1)).Where(m => m >= 0).Distinct().OrderBy(m => m).ToList())).Where(x => x.types.Count > 0)
                .OrderBy(x => x.types[0]).ToList();
            var number = new Dictionary<int, int>();
            foreach (var (c, types) in capableComps)
            {
                number[c] = number.Count + 1;
                foreach (int t in types) { facts.SccByType[_all[t]] = number[c]; facts.CapableTypes.Add(_all[t]); }
            }
            foreach (var h in _hubs)
            {
                if (!HubCapable(h)) continue;
                // (shift 5's split check reads the closing hubs, GroupSplit.cs)
                if (h.Closing && number.TryGetValue(_comp[h.Node], out int gn)) facts.ClosingHubs.Add((gn, h.Name, h.Why, h.Proven, h.Stores));
                if (h.Kind == HubKind.Field) facts.CyclicFieldSet.Add(h.Field!);
                else if (h.Kind is HubKind.Elem or HubKind.MdElem) facts.CyclicElementSet.Add(((ArrayType)h.Type!).ElementType);
                else if (h.Kind == HubKind.Box) facts.CyclicBoxSet.Add(h.Type!);
                if (h.AddressEscaped) facts.AnyAddressCyclic = true;
            }
            // the kinds (5.3)
            foreach (var s in _sites)
            {
                bool capable = s.Unknown ? UnknownCapable(s, facts) : s.Hubs.Any(HubCapable);
                // (IL2WASM_SITE_GROUPS=1: a store whose container and value are objects of sites that are not on one cycle of the allocation sites' graph
                // closes none: a counted reference, whatever their types' group)
                if (capable && SiteGroupsOn && !s.Unknown && SiteStoreAcyclic(s)) { capable = false; s.Reason = StoreReason.Acyclic; _siteSplit++; }
                if (!capable) { if (s.Reason == StoreReason.Fallback) s.Reason = StoreReason.Acyclic; s.Kind = StoreKind.Plain; continue; }
                s.Kind = s.Shape switch
                {
                    Shape.Move => StoreKind.Move,
                    // (the run-time fallback visits no reference inside a struct: a store into a struct's slot of a known
                    // object is a plain counted reference, as Memory/StoreKinds.cs's contract has it)
                    Shape.Address when !s.Unknown && s.Hubs.Length > 0 && s.Hubs.All(h => h.Struct) => StoreKind.Plain,
                    Shape.Address => StoreKind.LinkAt,
                    _ => s.Owned switch { OwnedBy.Container or OwnedBy.Construction => StoreKind.Fresh, OwnedBy.Isolated => StoreKind.Iso, _ => StoreKind.Link },
                };
                if (!facts.Kinds.TryGetValue(s.M, out var ks)) facts.Kinds[s.M] = ks = new();
                ks[s.N.Id] = (s.Kind, s.N.Op);
            }
            foreach (var (sl, up) in PartUp) { facts.PartUp[sl] = up; facts.UpPart[up] = sl; }
            facts.PartTypes.AddRange(PartTypes);
            foreach (var (sl, (up, lt)) in PartLists) { facts.PartLists[sl] = (up, lt); facts.ListUps.Add(up); facts.PartListTypes.Add(lt); }
            foreach (var m in S_Analyzed) facts.Analyzed.Add(m);
            foreach (var (m, c) in _nodeCounts) facts.NodeCounts[m] = c;
            if (Groups.Trace != null) facts.Report = Report(capableComps, graphMs, scanMs, sccMs) + $"groups: {PartUp.Count} part pairs ({string.Join(", ", PartUp.Select(kv => StableKey.Of(kv.Key) + " <- " + StableKey.Of(kv.Value)))})\n";
            // (shift 5's hook D: the split check, a no-op unless IL2WASM_GROUPS_SPLIT is set)
            GroupSplit.Check(S, facts);
            return facts;
        }

        /// <summary>A store through an address nothing places is a group's when some escaped slot of a cycle-capable
        /// component may hold its type.</summary>
        bool UnknownCapable(Site s, GroupFacts facts)
        {
            if (!facts.AnyCycles) return false;
            // (the slot holds values of the address's type, the old one as the new: none can be a member)
            if (s.ValueType != null && !MayBeMember(s.ValueType, facts, 0)) return false;
            foreach (var h in _hubs)
                if (h.AddressEscaped && HubCapable(h) && (s.ValueType == null || MayHold(h, s.ValueType))) return true;
            return false;
        }

        /// <summary>A value of the static type (a struct: one of its references) may be of a cycle-capable type.</summary>
        bool MayBeMember(TypeDesc t, GroupFacts facts, int depth)
        {
            if (depth > 8) return true;
            if (Il2Wasm.IL.Ir.Kinds.IsStruct(t))
            {
                foreach (var f in InstanceFields(t))
                    if (Counted(f.FieldType) && MayBeMember(f.FieldType, facts, depth + 1)) return true;
                return false;
            }
            foreach (int i in ConeIds(t)) if (facts.CapableTypes.Contains(_all[i])) return true;
            return false;
        }

        /// <summary>IL2WASM_GROUPS_PATH="A>B;C>D": the shortest path in the type graph (types, hubs and the sets between) from a type whose
        /// key contains A to one that contains B, for each pair: the edges that put them in one component.</summary>
        string PathReport()
        {
            if (Environment.GetEnvironmentVariable("IL2WASM_GROUPS_PATH") is not { Length: > 0 } spec) return "";
            var sb = new StringBuilder();
            string Label(int x) => x < N ? "type " + StableKey.Of(_all[x]) : _hubOfNode[x] is { } h ? "hub " + h.Name + (h.Closing ? " (closing: " + h.Why + ")" : "") : "set";
            foreach (var pair in spec.Split(';'))
            {
                var p = pair.Split('>');
                var src = Enumerable.Range(0, N).Where(i => StableKey.Of(_all[i]).Contains(p[0], StringComparison.Ordinal)).ToHashSet();
                var dst = Enumerable.Range(0, N).Where(i => StableKey.Of(_all[i]).Contains(p[1], StringComparison.Ordinal)).ToHashSet();
                var prev = new Dictionary<int, int>(); var q = new Queue<int>();
                foreach (int s0 in src) { prev[s0] = -1; q.Enqueue(s0); }
                int hit = -1;
                while (q.Count > 0)
                {
                    int x = q.Dequeue();
                    if (dst.Contains(x) && !src.Contains(x)) { hit = x; break; }
                    foreach (int y in _adj[x]) if (prev.TryAdd(y, x)) q.Enqueue(y);
                }
                sb.Append($"path {p[0]} > {p[1]}: {src.Count} source types, {dst.Count} target types, ");
                if (hit < 0) { sb.Append("no path\n"); continue; }
                var path = new List<int>();
                for (int x = hit; x >= 0; x = prev[x]) path.Add(x);
                path.Reverse();
                sb.Append($"{path.Count} nodes\n");
                foreach (int x in path) if (x < N || _hubOfNode[x] != null) sb.Append("  " + Label(x) + "\n");
            }
            return sb.ToString();
        }

        /// <summary>IL2WASM_GROUPS_MINCUT=1 (a diagnosis): the fewest edges of the type graph whose removal leaves no path from one side to
        /// the other (max flow, one unit per edge), both directions, between the type-system types (IL2WASM_GROUPS_MINCUT_SIDES, default
        /// "]Internal.TypeSystem.Ecma.EcmaType,]Internal.TypeSystem.Ecma.EcmaMethod,]Internal.TypeSystem.Ecma.EcmaModule,]Internal.TypeSystem.FieldDesc,]Internal.TypeSystem.Ecma.EcmaField;]Il2Wasm.IL.Lower.IlCompiler,]Il2Wasm.IL.Ir.Body,]Il2Wasm.IL.Memory.Analyzer,]Il2Wasm.IL.Memory.ProgramSolution": names a type's key contains)
        /// and the round's. A cycle through both sides needs a path each way, so the smaller cut is what splits them. Prints the size
        /// first, then each cut edge with the hub at its end, and why that hub can close a cycle.</summary>
        string MinCutReport()
        {
            if (Environment.GetEnvironmentVariable("IL2WASM_GROUPS_MINCUT") != "1") return "";
            string spec = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_MINCUT_SIDES") is { Length: > 0 } e ? e : "]Internal.TypeSystem.Ecma.EcmaType,]Internal.TypeSystem.Ecma.EcmaMethod,]Internal.TypeSystem.Ecma.EcmaModule,]Internal.TypeSystem.FieldDesc,]Internal.TypeSystem.Ecma.EcmaField;]Il2Wasm.IL.Lower.IlCompiler,]Il2Wasm.IL.Ir.Body,]Il2Wasm.IL.Memory.Analyzer,]Il2Wasm.IL.Memory.ProgramSolution";
            var parts = spec.Split(';');
            HashSet<int> Side(string names) { var ns = names.Split(','); return Enumerable.Range(0, N).Where(i => { var k = StableKey.Of(_all[i]); return ns.Any(x => k.Contains(x, StringComparison.Ordinal)); }).ToHashSet(); }
            var a = Side(parts[0]); var b = Side(parts[1]);
            var both = a.Intersect(b).ToList();
            foreach (int x in both) { a.Remove(x); b.Remove(x); }
            var preds = Enumerable.Range(0, _adj.Count).Select(_ => new List<int>()).ToArray();
            for (int u0 = 0; u0 < _adj.Count; u0++) foreach (int v0 in _adj[u0]) preds[v0].Add(u0);
            string Lbl(int x) => x < N ? "type " + StableKey.Of(_all[x]) : _hubOfNode[x] is { } h ? "hub " + h.Name + (h.Closing ? " [closing: " + h.Why + "; " + h.Proven + "/" + h.Stores + " stores proven]" : " [not closing]") : "set#" + x + " (from " + string.Join(" | ", preds[x].Take(3).Select(p => p < N ? "type " + StableKey.Of(_all[p]) : _hubOfNode[p] is { } ph ? "hub " + ph.Name : "set#" + p)) + (preds[x].Count > 3 ? " +" + (preds[x].Count - 3) : "") + "; to " + string.Join(", ", _adj[x].Take(4).Select(y => y < N ? StableKey.Of(_all[y]) : "node" + y)) + (_adj[x].Count > 4 ? ", +" + (_adj[x].Count - 4) : "") + ")";
            var sb = new StringBuilder();
            int total = _adj.Count;
            var best = (flow: int.MaxValue, dir: "", cut: new List<(int u, int v)>());
            foreach (var (from, to, name) in new[] { (a, b, "type-system to round"), (b, a, "round to type-system") })
            {
                int sN = total, tN = total + 1, n = total + 2;
                var head = new int[n]; Array.Fill(head, -1);
                var nxt = new List<int>(); var dst = new List<int>(); var cap = new List<int>();
                void Add(int u, int v, int c) { dst.Add(v); cap.Add(c); nxt.Add(head[u]); head[u] = dst.Count - 1; dst.Add(u); cap.Add(0); nxt.Add(head[v]); head[v] = dst.Count - 1; }
                const int Inf = 1 << 28;
                for (int u = 0; u < total; u++) foreach (int v in _adj[u].Distinct()) if (u != v) Add(u, v, 1);
                foreach (int x in from) Add(sN, x, Inf);
                foreach (int x in to) Add(x, tN, Inf);
                var level = new int[n]; var it = new int[n];
                bool Bfs()
                {
                    Array.Fill(level, -1); level[sN] = 0; var q = new Queue<int>(); q.Enqueue(sN);
                    while (q.Count > 0) { int u = q.Dequeue(); for (int ed = head[u]; ed != -1; ed = nxt[ed]) if (cap[ed] > 0 && level[dst[ed]] < 0) { level[dst[ed]] = level[u] + 1; q.Enqueue(dst[ed]); } }
                    return level[tN] >= 0;
                }
                int Augment()
                {
                    var path = new List<int>(); int u = sN;
                    while (true)
                    {
                        if (u == tN) { foreach (int ed in path) { cap[ed]--; cap[ed ^ 1]++; } return 1; }
                        bool adv = false;
                        for (; it[u] != -1; it[u] = nxt[it[u]]) { int ed = it[u]; if (cap[ed] > 0 && level[dst[ed]] == level[u] + 1) { path.Add(ed); u = dst[ed]; adv = true; break; } }
                        if (!adv)
                        {
                            if (u == sN) return 0;
                            level[u] = -1;
                            int ed = path[^1]; path.RemoveAt(path.Count - 1); u = dst[ed ^ 1]; it[u] = nxt[it[u]];
                        }
                    }
                }
                int flow = 0;
                while (Bfs()) { Array.Copy(head, it, n); int g; while ((g = Augment()) > 0) flow += g; }
                // (the cut: edges from what the source still reaches to what it does not)
                var seen = new bool[n]; var st = new Stack<int>(); st.Push(sN); seen[sN] = true;
                while (st.Count > 0) { int u = st.Pop(); for (int ed = head[u]; ed != -1; ed = nxt[ed]) if (cap[ed] > 0 && !seen[dst[ed]]) { seen[dst[ed]] = true; st.Push(dst[ed]); } }
                var cut = new List<(int, int)>();
                for (int u = 0; u < total; u++) if (seen[u]) for (int ed = head[u]; ed != -1; ed = nxt[ed]) if ((ed & 1) == 0 && dst[ed] < total && !seen[dst[ed]] && cap[ed] == 0) cut.Add((u, dst[ed]));
                sb.Append($"mincut: {name}: {flow} edges ({from.Count} source types, {to.Count} sink types{(both.Count > 0 ? ", " + both.Count + " in both sides left out" : "")})\n");
                if (flow < best.flow) best = (flow, name, cut);
            }
            sb.Append($"mincut: the smaller cut is {best.flow} edges ({best.dir})\n");
            foreach (var (u, v) in best.cut.Take(120)) sb.Append("  cut " + Lbl(u) + "  ->  " + Lbl(v) + "\n");
            var byHub = best.cut.GroupBy(c => _hubOfNode[c.u] is { } hu ? hu : _hubOfNode[c.v]).OrderByDescending(g => g.Count()).Select(g => (g.Key == null ? "(type to type or set)" : g.Key.Name + (g.Key.Closing ? " closing: " + g.Key.Why : " not closing")) + " x" + g.Count());
            // (each closing hub of the cut: its stores no proof covers, where they are and what they store)
            foreach (var ch in best.cut.Select(c => _hubOfNode[c.u] ?? _hubOfNode[c.v]).Where(h => h is { Closing: true }).Distinct())
            {
                var bad = _sites.Where(x => x.Reason == StoreReason.Fallback && x.Hubs.Contains(ch!)).ToList();
                sb.Append($"mincut: unproven stores of {ch!.Name}: {bad.Count}\n");
                foreach (var x in bad.Take(8)) sb.Append($"    in {StableKey.Of(x.M)}: {x.N.Op} {x.N.X} of {(x.Value != null ? x.Value.Op + " " + x.Value.X + " : " + x.Value.Type : "?")}{(x.BaseFresh ? " [container fresh]" : "")}{(x.ValueFresh ? " [value fresh]" : "")}\n");
            }
            sb.Append("mincut: by hub: " + string.Join("; ", byHub.Take(60)) + "\n");
            return sb.ToString();
        }

        // ---- the allocation sites' graph (IL2WASM_SITE_GROUPS=1; needs the token solve, IL2WASM_SITE_HEAP=N for per-site slots)
        static readonly bool SiteGroupsOn = Environment.GetEnvironmentVariable("IL2WASM_SITE_GROUPS") == "1";
        int _siteSplit;
        readonly Dictionary<string, int> _siteNo = new();
        int[]? _tokComp;
        bool _tokCompTried;

        /// <summary>The store's container and value are told by their allocation sites: every site token the container can be is in another
        /// strongly connected component of the sites' graph than every token the value can be. The graph has an edge from a token to each token
        /// its slots can hold (the site's own slots for the imprecise keys of types with few sites, the type's shared slots otherwise), this
        /// store's own edge included: a store closes a cycle only when its value reaches its container, so the two are on one component.</summary>
        bool SiteStoreAcyclic(Site s)
        {
            bool No(string why) { _siteNo[why] = _siteNo.GetValueOrDefault(why) + 1; if (Environment.GetEnvironmentVariable("IL2WASM_SITE_GROUPS_TRACE") == "1" && s.M.ToString()!.Contains("c2")) Console.Error.WriteLine("site: " + why + " in " + s.M + " " + s.N.Op); return false; }
            if (s.Base == null || s.Value == null) return No("no base or value");
            if (s.Shape != Shape.Direct) return No("not direct");
            if (!S.TryTokensOfNode(s.M, s.Base.Id, out var cs)) return No("no tokens of the container");
            if (cs is not { } c || c.IsEmpty) return No("container unknown");
            if (!S.TryTokensOfNode(s.M, s.Value.Id, out var vs)) return No("no tokens of the value");
            if (vs is not { } v || v.IsEmpty) return No("value unknown");
            EnsureTokenComponents();
            if (_tokComp == null) return No("no components");
            foreach (int ci in c.Items)
            {
                if (ci >= _tokComp.Length || _tokComp[ci] < 0) return No("container token out of range");
                foreach (int vi in v.Items)
                    if (vi >= _tokComp.Length || _tokComp[vi] < 0) return No("value token out of range");
                    else if (_tokComp[vi] == _tokComp[ci]) return No("same component");
            }
            return true;
        }

        void EnsureTokenComponents()
        {
            if (_tokCompTried) return;
            _tokCompTried = true;
            if (!S.SiteTokensSolved) return;
            int nTok = S.TokenIdCount;
            var adj = new List<int>?[nTok];
            var keyNode = new Dictionary<MemKey, int>();
            var keyAdj = new List<List<int>>();
            int KeyNode(MemKey k, FieldDesc? f, TypeDesc? elem)
            {
                if (keyNode.TryGetValue(k, out int kn)) return nTok + kn;
                var l = new List<int>();
                IdSet? set = f != null ? S.TokFieldHolds(f) : elem != null ? S.TokElementsHoldExact(elem) : null;
                if (set is { } ss) l.AddRange(ss.Items.ToArray());
                else l.AddRange(S.TokenCone(f != null ? f.FieldType : elem!));
                keyNode[k] = keyAdj.Count;
                keyAdj.Add(l);
                return nTok + keyAdj.Count - 1;
            }
            // (the keys of a type: its reference fields, a struct field's fields among them, or its array's elements)
            List<(MemKey Key, FieldDesc? Field, TypeDesc? Elem)> KeysOf(TypeDesc t)
            {
                var r = new List<(MemKey, FieldDesc?, TypeDesc?)>();
                if (t is ArrayType at)
                {
                    var e = at.ElementType;
                    if (!Il2Wasm.IL.Ir.Kinds.IsStruct(e)) { if (Counted(e)) r.Add((MemKey.Elem(e), null, e)); }
                    else foreach (var x in StructFields(e, 0)) r.Add((FKey(x), x, null));
                }
                else
                    for (var b = t; b != null; b = b.BaseType)
                        foreach (var f in InstanceFields(b))
                        {
                            if (!Counted(f.FieldType)) continue;
                            if (Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType)) foreach (var x in StructFields(f.FieldType, 1)) r.Add((FKey(x), x, null));
                            else r.Add((FKey(f), f, null));
                        }
                return r;
            }
            IEnumerable<FieldDesc> StructFields(TypeDesc st, int depth)
            {
                if (depth > 6) yield break;
                foreach (var f in InstanceFields(st))
                {
                    if (!Counted(f.FieldType)) continue;
                    if (Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType)) { foreach (var x in StructFields(f.FieldType, depth + 1)) yield return x; }
                    else yield return f;
                }
            }
            var kindCache = new Dictionary<int, List<byte>>();
            var keyNameCache = new Dictionary<int, List<string>>();
            var keyNodeName = new Dictionary<int, string>();
            var keyNodeKey = new Dictionary<int, MemKey>();
            List<int> Succ(int id)
            {
                var t = _all[S.TokenTypeIndex(id)];
                var l = new List<int>();
                var kd = new List<byte>();
                var kn = new List<string>();
                if (id < S.TokenTypeCount)
                    foreach (int x in S.TokensOfType(id)) if (x != id) { l.Add(x); kd.Add(2); kn.Add("(the sites of the type)"); }   // (any object of the type: its sites too)
                foreach (var (k, f, e) in KeysOf(t))
                {
                    if (id >= S.TokenTypeCount && S.TokSlotHolds(id, k, out var set) && set is { } ss) { foreach (int x in ss.Items.ToArray()) { l.Add(x); kd.Add(1); kn.Add(k.ToString()); } }
                    else { int node = KeyNode(k, f, e); l.Add(node); kd.Add(0); kn.Add(k.ToString()); keyNodeName[node] = k.ToString(); keyNodeKey[node] = k; }
                }
                kindCache[id] = kd;
                keyNameCache[id] = kn;
                return l;
            }
            // (Tarjan, iterative, over the tokens and the shared slot nodes)
            int total = nTok;
            var index = new List<int>(); var low = new List<int>(); var onStack = new List<bool>(); var comp = new List<int>();
            void Grow(int n) { while (index.Count < n) { index.Add(-1); low.Add(0); onStack.Add(false); comp.Add(-1); } }
            var succCache = new Dictionary<int, List<int>>();
            List<int> SuccOf(int n) => succCache.TryGetValue(n, out var l) ? l : succCache[n] = n < nTok ? Succ(n) : keyAdj[n - nTok];
            int counter = 0, comps = 0;
            var stack = new Stack<int>();
            var work = new Stack<(int Node, int Next)>();
            for (int root = 0; root < nTok; root++)
            {
                Grow(nTok + keyAdj.Count + 1);
                if (index[root] >= 0) continue;
                work.Push((root, 0));
                while (work.Count > 0)
                {
                    var (n, i) = work.Pop();
                    Grow(nTok + keyAdj.Count + 1);
                    if (i == 0) { index[n] = low[n] = counter++; stack.Push(n); onStack[n] = true; }
                    var succ = SuccOf(n);
                    bool pushed = false;
                    for (; i < succ.Count; i++)
                    {
                        int w = succ[i];
                        Grow(Math.Max(w + 1, nTok + keyAdj.Count + 1));
                        if (index[w] < 0) { work.Push((n, i + 1)); work.Push((w, 0)); pushed = true; break; }
                        if (onStack[w]) low[n] = Math.Min(low[n], index[w]);
                    }
                    if (pushed) continue;
                    if (low[n] == index[n])
                    {
                        int w;
                        do { w = stack.Pop(); onStack[w] = false; comp[w] = comps; } while (w != n);
                        comps++;
                    }
                    if (work.Count > 0) { var (p, _) = work.Peek(); low[p] = Math.Min(low[p], low[n]); }
                }
            }
            _tokComp = new int[nTok];
            for (int i = 0; i < nTok; i++) _tokComp[i] = i < comp.Count ? comp[i] : -1;
            if (Groups.Trace != null) Console.Error.WriteLine($"groups: site graph {nTok} tokens, {keyAdj.Count} shared slots, {comps} components");
            if (Environment.GetEnvironmentVariable("IL2WASM_SITE_GROUPS_REPORT") == "1")
            {
                // (the type system's tokens in the largest component and how each is entered from inside it: by a site's own slot, by a type's
                // shared slot node, or as one of the sites of an object of its type)
                var size = new Dictionary<int, int>();
                for (int i = 0; i < nTok; i++) if (comp[i] >= 0) size[comp[i]] = size.GetValueOrDefault(comp[i]) + 1;
                int giant = size.OrderByDescending(kv => kv.Value).First().Key;
                int giantTokens = size[giant];
                bool IsSystem(int id) { var k = StableKey.Of(_all[S.TokenTypeIndex(id)]); return k.Contains("]Internal.TypeSystem.") || k.Contains("]Il2Wasm.IL.Types.IlContext") || k.Contains("System.Reflection.Metadata]"); }
                var viaSite = new Dictionary<int, int>(); var viaShared = new Dictionary<int, int>(); var viaType = new Dictionary<int, int>();
                var sampleSite = new Dictionary<int, int>();
                for (int u = 0; u < nTok; u++)
                {
                    if (comp[u] != giant) continue;
                    var succ = SuccOf(u);
                    for (int i = 0; i < succ.Count; i++)
                    {
                        int w = succ[i];
                        if (w < nTok && comp[w] == giant && w != u && kindCache.TryGetValue(u, out var kd) && i < kd.Count)
                        {
                            var d = kd[i] == 1 ? viaSite : kd[i] == 2 ? viaType : viaShared;
                            d[w] = d.GetValueOrDefault(w) + 1;
                            if (kd[i] == 1) sampleSite.TryAdd(w, u);
                        }
                        else if (w >= nTok && comp[w] == giant)
                            foreach (int m in keyAdj[w - nTok]) if (m < nTok && comp[m] == giant) viaShared[m] = viaShared.GetValueOrDefault(m) + 1;
                    }
                }
                // (the edges back: from a type-system token's slots to a round-side token, both in the largest component, grouped by the slot)
                bool IsRound(int id) { var k = StableKey.Of(_all[S.TokenTypeIndex(id)]); return k.Contains("]Il2Wasm.IL.Lower.") || k.Contains("]Il2Wasm.IL.Ir.") || k.Contains("]Il2Wasm.IL.Memory.") || k.Contains("]Il2Wasm.IL.Reach.") || k.Contains("]Il2Wasm.Wasm."); }
                var back = new Dictionary<string, (int Site, int Shared, string Sample)>();
                var seenBack = new HashSet<(int, int)>();
                for (int u = 0; u < nTok; u++)
                {
                    if (comp[u] != giant || !IsSystem(u) || IsRound(u)) continue;
                    var succ = SuccOf(u);
                    var kd = kindCache.GetValueOrDefault(u); var kn = keyNameCache.GetValueOrDefault(u);
                    for (int i = 0; i < succ.Count && kd != null && kn != null && i < kd.Count; i++)
                    {
                        int w = succ[i];
                        IEnumerable<int> targets = w < nTok ? [w] : keyAdj[w - nTok];
                        foreach (int m in targets)
                        {
                            if (m >= nTok || comp[m] != giant || !IsRound(m) || !seenBack.Add((u, m))) continue;
                            string key = kn[i] + (kd[i] == 1 ? "  [site slot]" : kd[i] == 0 ? "  [shared slot]" : "  [type ids]");
                            var cur = back.GetValueOrDefault(key);
                            back[key] = (cur.Site + (kd[i] == 1 ? 1 : 0), cur.Shared + (kd[i] == 1 ? 0 : 1), cur.Sample ?? (S.TokenName(u) + " -> " + S.TokenName(m)));
                        }
                    }
                }
                Console.Error.WriteLine($"groups: {seenBack.Count} edges from a type-system token to a round-side token inside the largest component, over {back.Count} slots:");
                foreach (var kv in back.OrderByDescending(x => x.Value.Site + x.Value.Shared).Take(60))
                    Console.Error.WriteLine($"  back {kv.Value.Site + kv.Value.Shared,6} (site {kv.Value.Site}, shared {kv.Value.Shared}) {kv.Key}   e.g. {kv.Value.Sample}");
                int sys = 0, sysSiteEntered = 0, sysSites = 0, sysSitesSite = 0;
                var lines = new List<string>();
                for (int t = 0; t < nTok; t++)
                {
                    if (comp[t] != giant || !IsSystem(t)) continue;
                    sys++;
                    bool site = viaSite.ContainsKey(t);
                    if (site) sysSiteEntered++;
                    if (t >= S.TokenTypeCount) { sysSites++; if (site) sysSitesSite++; if (lines.Count < 60) lines.Add($"  REAL {(site ? "SITE  " : "shared")} {S.TokenName(t)}"); continue; }
                    if (lines.Count < 20) lines.Add($"  {(site ? "SITE  " : "shared")} {S.TokenName(t)}{(site && sampleSite.TryGetValue(t, out var su) ? "   <- " + S.TokenName(su) : "")}");
                }
                Console.Error.WriteLine($"groups: the largest component has {giantTokens} tokens, {sys} of the type system's, {sysSiteEntered} entered through a site's own slot, {sys - sysSiteEntered} only through shared slots or the type's own id; real site tokens among them {sysSites} ({sysSitesSite} entered through a site slot), the other {sys - sysSites} are 'unknown object of the type' ids");
                foreach (var ln in lines) Console.Error.WriteLine(ln);
            }
        }

        /// <summary>IL2WASM_GROUPS_LASTHOPS=1 (a diagnosis): the distinct ways from the type-system side to the round side, one for each last hub:
        /// the shortest path is found, the last field, element or box hub on it is taken out of the graph (a scratch copy: the node is skipped),
        /// and the search goes on, until none is left. Each line: the hub (its slot type and why it can close a cycle), the type before it,
        /// the number of nodes of the path. The same sides as IL2WASM_GROUPS_MINCUT_SIDES.</summary>
        string LastHopReport()
        {
            if (Environment.GetEnvironmentVariable("IL2WASM_GROUPS_LASTHOPS") != "1") return "";
            string spec = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_MINCUT_SIDES") is { Length: > 0 } e ? e : "]Internal.TypeSystem.Ecma.EcmaType,]Internal.TypeSystem.Ecma.EcmaMethod,]Internal.TypeSystem.Ecma.EcmaModule,]Internal.TypeSystem.FieldDesc,]Internal.TypeSystem.Ecma.EcmaField;]Il2Wasm.IL.Lower.IlCompiler,]Il2Wasm.IL.Ir.Body,]Il2Wasm.IL.Memory.Analyzer,]Il2Wasm.IL.Memory.ProgramSolution";
            var parts = spec.Split(';');
            HashSet<int> Side(string names) { var ns = names.Split(','); return Enumerable.Range(0, N).Where(i => { var k = StableKey.Of(_all[i]); return ns.Any(x => k.Contains(x, StringComparison.Ordinal)); }).ToHashSet(); }
            var a = Side(parts[0]); var b = Side(parts[1]);
            foreach (int x in a.Intersect(b).ToList()) { a.Remove(x); b.Remove(x); }
            var removed = new HashSet<int>();
            var sb = new StringBuilder();
            string TypeLabel(int x) => x < N ? StableKey.Of(_all[x]) : "node" + x;
            var kinds = new Dictionary<string, int>();
            for (int it = 0; it < 400; it++)
            {
                var prev = new Dictionary<int, int>(); var q = new Queue<int>();
                foreach (int s0 in a) { prev[s0] = -1; q.Enqueue(s0); }
                int hit = -1;
                while (q.Count > 0)
                {
                    int x = q.Dequeue();
                    if (b.Contains(x)) { hit = x; break; }
                    foreach (int y in _adj[x]) if (!removed.Contains(y) && prev.TryAdd(y, x)) q.Enqueue(y);
                }
                if (hit < 0) break;
                var path = new List<int>();
                for (int x = hit; x >= 0; x = prev[x]) path.Add(x);
                path.Reverse();
                int lastHub = -1;
                for (int i = path.Count - 1; i >= 0; i--) if (path[i] >= N && _hubOfNode[path[i]] is { } hh && hh.Kind != HubKind.Dependent) { lastHub = i; break; }
                if (lastHub < 0) { sb.Append("lasthop: a path of " + path.Count + " nodes with no hub: " + string.Join(" > ", path.Where(x => x < N).Select(TypeLabel)) + "\n"); break; }
                var h = _hubOfNode[path[lastHub]]!;
                var slot = SlotType(h);
                string cls = h.Kind + " of " + (slot == null ? "?" : slot.IsObject ? "object" : slot.IsInterface ? "an interface" : slot.IsDelegate ? "a delegate" : slot is ArrayType ? "an array" : slot.IsValueType ? "a struct" : "a class");
                kinds[cls] = kinds.GetValueOrDefault(cls) + 1;
                var before = lastHub > 0 ? path.Take(lastHub).LastOrDefault(x => x < N) : -1;
                sb.Append($"lasthop #{it}: {h.Name} [{cls}{(h.Closing ? "; closing: " + h.Why : "")}] after {(before >= 0 ? TypeLabel(before) : "?")}, {path.Count} nodes\n");
                removed.Add(path[lastHub]);
            }
            sb.Append("lasthop: by kind: " + string.Join("; ", kinds.OrderByDescending(k => k.Value).Select(k => k.Key + " x" + k.Value)) + "\n");
            return sb.ToString();
        }

        string Report(List<(int c, List<int> types)> capable, long graphMs, long scanMs, long sccMs)
        {
            var sb = new StringBuilder();
            sb.Append(PathReport());
            sb.Append(LastHopReport());
            sb.Append(MinCutReport());
            int closing = _hubs.Count(h => h.Closing);
            if (SiteGroupsOn) sb.Append($"groups: {_siteSplit} store sites are plain by their allocation sites; not: {string.Join(", ", _siteNo.Select(kv => kv.Key + " " + kv.Value))}\n");
            sb.Append($"groups: graph {N} types, {_hubs.Count} hubs ({closing} can close a cycle), {_adj.Count} nodes, {_edges} edges; {_bodies} bodies ({_skippedBodies} past the flow's budget); {graphMs} ms graph, {scanMs} ms proofs, {sccMs} ms components\n");
            var sizes = capable.Select(x => x.types.Count).OrderByDescending(x => x).ToList();
            var cyclic = Enumerable.Range(0, _members.Count).Select(c => _members[c].Count(x => x < N)).Where(x => x > 0).OrderByDescending(x => x).ToList();
            sb.Append($"groups: {capable.Count} cycle-capable components, {sizes.Sum()} types, largest {string.Join(", ", sizes.Take(10))}; on cycles of the graph {cyclic.Count} components, {cyclic.Sum()} types, largest {string.Join(", ", cyclic.Take(5))}\n");
            int total = _sites.Count;
            string Share(int n) => total == 0 ? "0" : (100.0 * n / total).ToString("F1") + "%";
            var byReason = _sites.GroupBy(s => s.Reason).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()} ({Share(g.Count())})");
            sb.Append($"groups: {total} store sites by reason: {string.Join(", ", byReason)}\n");
            sb.Append(OwnedReport());
            var byKind = _sites.GroupBy(s => s.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()} ({Share(g.Count())})");
            sb.Append($"groups: by kind: {string.Join(", ", byKind)}; fallback (Link, LinkAt, Move) {Share(_sites.Count(s => s.Kind is StoreKind.Link or StoreKind.LinkAt or StoreKind.Move))}\n");
            var inCap = _sites.Where(s => s.Kind != StoreKind.Plain).ToList();
            sb.Append($"groups: in capable components {inCap.Count} sites: {string.Join(", ", inCap.GroupBy(s => s.Reason).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count()))}\n");
            sb.Append(UpReport);
            sb.Append($"groups: {Sealed.Count} owned array fields sealed of {_fieldHubs.Keys.Count(IsOwnedCandidate)} candidates ({_unsealed} unsealed: their arrays were on a capable component)\n");
            sb.Append($"groups: {_unknownAddressStores} stores through addresses nothing places ({_wildStructStores} of structs), {_hubs.Count(h => h.AddressEscaped)} slots with escaped addresses; reflection sets fields: {_reflectionSets}\n");
            var why = _hubs.Where(h => h.Closing && HubCapable(h)).GroupBy(h => WhyClass(h.Why)).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}");
            sb.Append($"groups: closing hubs of capable components by why: {string.Join(", ", why)}\n");
            if (Groups.Trace is "2" or "3")
                foreach (var (c, types) in capable)
                {
                    sb.Append($"group {types.Count} types: {string.Join(", ", types.Take(Groups.Trace == "3" ? 100000 : 30).Select(t => StableKey.Of(_all[t])))}{(types.Count > 30 ? ", ..." : "")}\n");
                    foreach (var h in _members[c].Select(m => _hubOfNode[m]).Where(h => h is { Closing: true }).Take(40))
                        sb.Append($"  closing {h!.Name}: {h.Why} ({h.Proven}/{h.Stores} stores proven)\n");
                    // (IL2WASM_GROUPS_TRACE=3: each hub of the component and the types of it that it reaches through
                    // pass-through nodes: the edges that make the cycle)
                    if (Groups.Trace == "3")
                        foreach (var h in _members[c].Select(m => _hubOfNode[m]).Where(h => h != null))
                        {
                            var seen = new HashSet<int>(); var st = new Stack<int>(); var hit = new List<int>();
                            foreach (int x in _adj[h!.Node]) st.Push(x);
                            while (st.Count > 0) { int x = st.Pop(); if (!seen.Add(x)) continue; if (x < N) { if (_members[c].Contains(x)) hit.Add(x); continue; } foreach (int y in _adj[x]) st.Push(y); }
                            if (h.Kind == HubKind.Elem && h.Type is ArrayType hat) sb.Append($"  holds {h.Name}: {S.DebugHolds(MemKey.Elem(hat.ElementType))}\n");
                            sb.Append($"  hub {h.Name} -> {string.Join(", ", hit.OrderBy(i => i).Take(12).Select(i => StableKey.Of(_all[i])))}{(hit.Count > 12 ? $", ... ({hit.Count})" : "")}\n");
                        }
                }
            return sb.ToString();
        }

        static string WhyClass(string? why) => why == null ? "?" : why.StartsWith("an unproven store") ? "unproven store" : why.StartsWith("a struct stored") ? "struct through an address" : why.StartsWith("a block move") ? "block move" : why;

        public void Dump(string file)
        {
            var lines = _sites.Select(s => $"{StableKey.Of(s.M)} v{s.N.Id} {s.N.Op} {s.Kind} {s.Reason}{(s.Owned != OwnedBy.None ? ":" + s.Owned : "")}").OrderBy(l => l, StringComparer.Ordinal);
            var sb = new StringBuilder("# groups\n");
            foreach (var h in _hubs.OrderBy(h => h.Name, StringComparer.Ordinal)) sb.Append($"hub {h.Name} closing={h.Closing} capable={HubCapable(h)} escaped={h.AddressEscaped} {h.Why}\n");
            foreach (var l in lines) sb.Append(l).Append('\n');
            System.IO.File.AppendAllText(file, sb.ToString());
        }
    }
}

/// <summary>The groups as lowering reads them (Memory/StoreKinds.cs's IGroupFacts), within what the run-time fallback
/// does today:
/// <list type="bullet">
/// <item>the cycle-capable types are the classes and the single-dimensional arrays of references of the components (a
/// box or an array of structs, whose references the group visitor does not see, is not a member: a reference inside a
/// struct stays a plain counted reference, as in SimpleGroups);</item>
/// <item>a class's reference field is Inside when its hub is in a cycle-capable component; an array type's elements
/// exactly when the array type is cycle-capable;</item>
/// <item>every store into an Inside slot through the object is Link (the proofs' Fresh and Iso stores too, until the
/// lowering has Rt.ArenaLinkFresh and the isolated link); a store through an address that may land in one is LinkAt;
/// every other store Plain (Init where the plan says so).</item>
/// </list></summary>
public sealed class GroupFactsAdapter : IGroupFacts
{
    readonly GroupFacts _g;
    readonly List<TypeDesc> _cycleTypes;
    readonly ConcurrentDictionary<TypeDesc, bool> _addr = new();   // (lowering reads these on several threads: each answer is a pure function of its key)

    public GroupFactsAdapter(GroupFacts g)
    {
        _g = g;
        _cycleTypes = [.. g.CycleTypes.Where(IsMemberType)];
        AnyArray = _cycleTypes.Any(t => t is ArrayType);
    }

    static bool IsMemberType(TypeDesc t) => t is ArrayType at ? at.IsSzArray && Il2Wasm.IL.Ir.Kinds.Counted(at.ElementType)
        : t is DefType { IsValueType: true } && !t.IsNullable && Il2Wasm.IL.Ir.Kinds.Counted(t) ? !SimpleGroups.s_noBoxSlots
        : t is DefType { IsValueType: false, IsInterface: false } && !t.IsString;

    public bool Any => _cycleTypes.Count > 0;
    public bool AnyParts => _g.PartUp.Count > 0 || _g.PartLists.Count > 0;
    public FieldDesc? UpOfSlot(FieldDesc slot) => _g.PartUp.GetValueOrDefault(slot);
    public FieldDesc? SlotOfUp(FieldDesc up) => _g.UpPart.GetValueOrDefault(up);
    public IReadOnlyList<(TypeDesc Type, FieldDesc Up)> PartTypes => _g.PartTypes;
    public (FieldDesc Up, TypeDesc ListType)? PartListOfSlot(FieldDesc slot) => _g.PartLists.TryGetValue(slot, out var r) ? r : null;
    public IEnumerable<(TypeDesc ListType, FieldDesc Up)> PartListTypes => _g.PartLists.Values.Select(v => (v.ListType, v.Up)).Distinct();
    public bool IsListUp(FieldDesc up) => _g.ListUps.Contains(up);
    public bool IsPartListMethod(MethodDesc m) => _g.PartListTypes.Contains(m.OwningType) && PartListNames.Wrapped.Contains(m.GetName());
    public bool AnyArray { get; }
    public IReadOnlyList<TypeDesc> CycleTypes => _cycleTypes;
    public int SccOf(TypeDesc t) => IsMemberType(t) ? _g.SccOf(t) : 0;
    // (a struct-typed field's hub stands for the references inside it: its leaves are Inside slots, Lower/Groups.cs)
    public bool IsInsideField(FieldDesc f) => Any && Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType) && !f.OwningType.IsValueType && _g.CyclicField(f);
    public bool IsInsideElements(TypeDesc arrayType) => (arrayType is ArrayType || arrayType.IsValueType) && IsMemberType(arrayType) && _g.SccOf(arrayType) > 0;

    public StoreKind KindOf(MethodDesc m, Node n)
    {
        if (!Any) return StoreKind.Plain;
        var k = _g.KindOf(m, n);
        switch (n.Op)
        {
            case Opc.StFld when n.A.Length > 1 && n.A[0].Kind == VK.Ref && n.X is FieldDesc f:
                return IsInsideField(f) ? Linked(m, n, k) : StoreKind.Plain;
            case Opc.StElem when n.A.Length > 2:
                // (an array the static type admits whose elements are Inside: the same answer as the analysis's, and one
                // that holds for an inlined copy too)
                return n.X is TypeDesc et && Il2Wasm.IL.Ir.Kinds.Of(et) == VK.Ref && ArrayMayLink(n.A[0].Type) ? Linked(m, n, k) : StoreKind.Plain;
        }
        // (a node the analysis did not see: by the value's type alone, as the default does)
        if (!_g.Knows(m, n))
            return Direct(n, StoreKinds.RefStore(n) is { } rs && AddressStoreMayLink(n.Op == Opc.StInd && n.A[0].Type is ByRefType b ? b.ParameterType : rs.SlotType) ? StoreKind.LinkAt : StoreKind.Plain);
        if (k is StoreKind.LinkAt or StoreKind.Link or StoreKind.Fresh or StoreKind.Iso) return Direct(n, StoreKind.LinkAt);
        // (a store through an address the analysis calls plain, of a value a member's slot can hold: the slot may be a
        // struct's reference inside an Inside slot (c201), so the run time asks, Rt.SlotOwner; IL2WASM_TRUST_ADDRESS_KINDS=1:
        // the analysis's answer)
        return Direct(n, !s_trustAddressKinds && StoreKinds.RefStore(n) is { } r && AddressStoreMayLink(r.SlotType) ? StoreKind.LinkAt : StoreKind.Plain);
    }

    /// <summary>Piece 4b, step 1: a LinkAt whose address is directly a field or element address of an object in hand
    /// (StoreKinds.DirectSlot) into no slot of any member is Plain: a field no cycle-capable type has as Inside, or an
    /// element of an array no cycle-capable array type can be (Rt.SlotOwner's answer there is always 0). One into such a
    /// slot stays LinkAt here and links on its object in the lowering (Lower/RootLinks.cs).</summary>
    StoreKind Direct(Node n, StoreKind k)
    {
        if (k != StoreKind.LinkAt || StoreKinds.DirectSlot(n) is not { } d) return k;
        if (StoreKinds.RootLinksBreak && (d.Root.Type is not { } rt || SccOf(rt) == 0)) return StoreKind.Plain;
        // (verified: kept LinkAt, its store asserts the run time's answer is no member, Lower/RootLinks.cs)
        var r = (d.Element ? ArrayMayLink(d.Root.Type) : IsInsideField(d.Field!)) || StoreKinds.VerifyRootLinks ? k : StoreKind.Plain;
        if (StoreKinds.TraceRootLinks) Console.Error.WriteLine($"root links: {r} {n.Op} into {(d.Element ? d.Root.Type + " element" : d.Field)} (root {d.Root.Op} {d.Root.Type})");
        return r;
    }

    /// <summary>A store into an Inside slot through its object: Fresh where the analysis proved the container fresh
    /// there (Rt.ArenaLinkFresh, a plain store while the container is plain), else Link (an isolated value's store
    /// too: the general link at a cyclic site, 5.3). IL2WASM_NO_FRESH_LINKS=1: always Link.</summary>
    StoreKind Linked(MethodDesc m, Node n, StoreKind k) => k == StoreKind.Fresh && !s_noFreshLinks && _g.Knows(m, n) ? StoreKind.Fresh : StoreKind.Link;
    static readonly bool s_noFreshLinks = Environment.GetEnvironmentVariable("IL2WASM_NO_FRESH_LINKS") == "1";

    readonly ConcurrentDictionary<TypeDesc, bool> _arrays = new();
    static readonly bool s_trustAddressKinds = Environment.GetEnvironmentVariable("IL2WASM_TRUST_ADDRESS_KINDS") == "1";

    bool ArrayMayLink(TypeDesc? staticType)
    {
        if (staticType == null) return AnyArray;
        return _arrays.GetOrAdd(staticType, t => _cycleTypes.Any(c => c is ArrayType && c.CanCastTo(t)));
    }

    /// <summary>(the dependent hub, 5.5: any member can be a dependent's target; the lowering visits a member's
    /// dependents only in a program that has dependent handles, and only for a marked object)</summary>
    public bool VisitsDependents(TypeDesc t) => Any && IsMemberType(t) && _g.SccOf(t) > 0;

    public bool AddressStoreMayLink(TypeDesc valueType)
    {
        if (!Any || Il2Wasm.IL.Ir.Kinds.Of(valueType) != VK.Ref) return false;
        return _addr.GetOrAdd(valueType, t => _cycleTypes.Any(c => c.CanCastTo(t)));
    }
}
