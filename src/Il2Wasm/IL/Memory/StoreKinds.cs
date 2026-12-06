#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>What lowering reads about cycle groups (docs/MEMORY-IR.md 5.1, 5.3): which constructed types are
/// cycle-capable (a member of some group at run time, with the arena prefix), which of their slots are Inside edges (a
/// store there goes through the group fallback: link, unlink, visit, is_slot), and each store site's StoreKind.
/// <para>The contract the lowering relies on (the run-time fallback breaks if it does not hold):</para>
/// <list type="bullet">
/// <item>a slot is Inside for every cycle-capable type that has it, or for none: <see cref="IsInsideField"/> is a
/// property of the field (and <see cref="IsInsideElements"/> of the array type), not of the object it is in;</item>
/// <item>an array type is cycle-capable exactly when its elements are Inside;</item>
/// <item>every store into an Inside slot through the object has kind Link, and every store through an address that can
/// land in one has kind LinkAt (or Move for a block of references); every other store is Plain or Init: no Inside slot
/// is ever written by a plain store while its container is a member;</item>
/// <item>the answers do not change during a round's lowering (they are made once from the round's solution).</item>
/// </list>
/// Groups.cs (the owner-chain proofs, 5.2) replaces the default by setting <see cref="StoreKinds.Provider"/>: it may
/// remove edges (fewer cycle-capable types, fewer Inside slots) and give a site a cheaper kind (Down, Fresh, Iso, the
/// part kinds) where its proof holds; lowering reads only this interface.</summary>
public interface IGroupFacts
{
    /// <summary>Some type is cycle-capable (else the program has no groups and nothing of the fallback is emitted).</summary>
    bool Any { get; }
    /// <summary>The cycle-capable types, in a stable order.</summary>
    IReadOnlyList<TypeDesc> CycleTypes { get; }
    /// <summary>A cycle-capable type's component (1 and up, the same number for the types of one SCC); 0 for any other.</summary>
    int SccOf(TypeDesc t);
    /// <summary>An instance field of a class (the FieldDesc as declared on its owning type's instantiation) is an Inside
    /// slot of every cycle-capable type that has it: a reference field itself, a struct-typed field every reference
    /// inside it (its leaves, Lower/Groups.cs's ReferenceLeaves).</summary>
    bool IsInsideField(FieldDesc f);
    /// <summary>The elements of a cycle-capable array type are Inside slots, every reference inside them for an array of
    /// structs (true exactly for the cycle-capable arrays); for a boxed struct type, every reference inside the box.</summary>
    bool IsInsideElements(TypeDesc arrayType);
    /// <summary>The lowering of a store site (StFld, StElem, StInd, StSFld, or a struct store) of method m.</summary>
    StoreKind KindOf(MethodDesc m, Node store);
    /// <summary>A store through an address of a value of this type (a ref, a span, Interlocked, a struct's reference
    /// leaf) can land in an Inside slot: LinkAt.</summary>
    bool AddressStoreMayLink(TypeDesc valueType);
    /// <summary>Some array type is cycle-capable (Array.Copy, Array.Clear and block moves of references go element by element).</summary>
    bool AnyArray { get; }
    /// <summary>A cycle-capable type whose objects can be a dependent handle's target (a ConditionalWeakTable's key)
    /// with a dependent of its own component (5.5's pseudo-hub): its visit goes through its dependents' slots too.</summary>
    bool VisitsDependents(TypeDesc t);
    /// <summary>Some class has a part pair (5.2 a, b): a field that holds its part and the part's back reference to it. The
    /// back reference is not counted while the part is attached to its owner and nothing else holds the part, so the pair
    /// closes no cycle and neither type is cycle-capable on its account (Lower/Parts.cs, Rt.PartAttach and its kin).</summary>
    bool AnyParts { get; }
    /// <summary>The back reference (the Up field) of a part slot (the Down field that holds the part), or null for any other field.</summary>
    FieldDesc? UpOfSlot(FieldDesc slot);
    /// <summary>The part slot an Up field is the back reference of, or null.</summary>
    FieldDesc? SlotOfUp(FieldDesc up);
    /// <summary>The constructed classes that are parts (the types that have an Up field), for the table of their offsets.</summary>
    IReadOnlyList<(TypeDesc Type, FieldDesc Up)> PartTypes { get; }
    /// <summary>The field is a part list: the owner's field holding a List&lt;P&gt; of its parts (P's Up field is the back reference).
    /// Calls that add or remove an element through it are wrapped (Lower/Parts.cs), and the list's methods that do so are not inlined.</summary>
    (FieldDesc Up, TypeDesc ListType)? PartListOfSlot(FieldDesc slot);
    /// <summary>The part list types, each with the Up field of its elements.</summary>
    IEnumerable<(TypeDesc ListType, FieldDesc Up)> PartListTypes { get; }
    /// <summary>The field is the Up field of a part list's parts.</summary>
    bool IsListUp(FieldDesc up);
    /// <summary>The method adds or removes an element of a part list (its calls are wrapped, so it is never inlined).</summary>
    bool IsPartListMethod(MethodDesc m);
}

/// <summary>The store kinds' entry point: the facts for a round (made once from its solution), the hook Groups.cs sets,
/// and the switch. IL2WASM_NO_GROUPS=1: no type is cycle-capable (cycles leak, as before slice S2).</summary>
public static class StoreKinds
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_GROUPS") == "1";

    /// <summary>Groups.cs's facts for a round's solution and its constructed types (null: the default below).</summary>
    public static Func<ProgramSolution?, IReadOnlyList<TypeDesc>, IGroupFacts>? Provider;

    public static IGroupFacts For(ProgramSolution? sol, IReadOnlyList<TypeDesc> constructed) =>
        Off ? NoGroups.Instance : Provider != null ? Provider(sol, constructed) : SimpleGroups.Build(sol, constructed);

    /// <summary>IL2WASM_NO_ROOT_LINKS=1: every store through an address that can land in an Inside slot is LinkAt (the
    /// run time finds the slot's object), as before shift 2 piece 4b.</summary>
    public static readonly bool NoRootLinks = Environment.GetEnvironmentVariable("IL2WASM_NO_ROOT_LINKS") == "1";
    /// <summary>IL2WASM_ROOT_LINKS_BREAK=1 (the negative twin of tests c589-c590, wrong on purpose): a direct slot is a
    /// member's only when the root's static type is itself cycle-capable, else Plain. A covariant Base[] that is a
    /// Derived[], or a field declared on a class that is never a member itself, then misses its links and leaks.</summary>
    public static readonly bool RootLinksBreak = Environment.GetEnvironmentVariable("IL2WASM_ROOT_LINKS_BREAK") == "1";
    /// <summary>IL2WASM_VERIFY_ROOT_LINKS=1, or the checked build: a direct slot no member has stays LinkAt, and its store
    /// asserts first that the run time finds no member for it (Rt.VerifyRootPlain): the compiler's answer and
    /// Rt.SlotOwner's agree. A check, never shipped.</summary>
    /// <summary>IL2WASM_ROOT_LINKS_TRACE=1: each direct slot's answer, on stderr.</summary>
    public static readonly bool TraceRootLinks = Environment.GetEnvironmentVariable("IL2WASM_ROOT_LINKS_TRACE") == "1";
    public static bool VerifyRootLinks => s_verifyRootLinks || Constants.CheckedBuild;
    static readonly bool s_verifyRootLinks = Environment.GetEnvironmentVariable("IL2WASM_VERIFY_ROOT_LINKS") == "1";

    /// <summary>The object a reference store through an address writes into, when the address is directly a field
    /// address of an object in hand (ldflda, through the field addresses of structs nested in that field) or an
    /// element address of an array in hand (ldelema, then the fields of a struct element), with the types agreeing at
    /// each step: the object, whether the slot is an array's element, and the object's field the slot is in (null for
    /// an element). Null for anything else: address arithmetic (Unsafe.Add, pointers: not bounds-checked, it may leave
    /// the object), a call's returned address (CollectionsMarshal.AsSpan(list) points into list._items, not list), a
    /// box's data, a reinterpreted address (Unsafe.As: a field address of another type), or a value stored at an
    /// address that is no reference slot. Shift 2 piece 4b, step 1 (SHIFT-2.md 5.8).</summary>
    public static (Node Root, bool Element, FieldDesc? Field)? DirectSlot(Node site)
    {
        if (NoRootLinks) return null;
        Node a;
        // (need: the struct type the address must point to; null: a reference-typed slot)
        TypeDesc? need;
        if (site.Op == Opc.StInd && site.A.Length > 1 && site.A[1].Kind == VK.Ref) { a = site.A[0]; need = null; }
        else if (site.Op == Opc.StFld && site.A.Length > 1 && site.A[0].Kind == VK.Ptr && site.A[1].Kind == VK.Ref && site.X is FieldDesc sf
            && Kinds.Of(sf.FieldType) == VK.Ref && sf.OwningType.IsValueType) { a = site.A[0]; need = sf.OwningType; }
        else return null;
        for (int guard = 0; guard < 16; guard++)
        {
            if (a.Op == Opc.LdFldA && a.A.Length == 1 && a.X is FieldDesc g && !g.IsStatic)
            {
                bool fits = need == null ? Kinds.Of(g.FieldType) == VK.Ref : g.FieldType == need && Kinds.Of(g.FieldType) == VK.Struct;
                if (!fits) return null;
                var x = a.A[0];
                if (x.Kind == VK.Ref) return g.OwningType.IsValueType || x.Op is Opc.LdNull or Opc.Const ? null : (x, false, g);
                if (x.Kind != VK.Ptr || !g.OwningType.IsValueType) return null;
                need = g.OwningType;
                a = x;
                continue;
            }
            if (a.Op == Opc.LdElemA && a.A.Length >= 2 && a.X is TypeDesc et && a.A[0] is { Kind: VK.Ref } arr && arr.Op is not (Opc.LdNull or Opc.Const)
                && arr.Type is ArrayType { IsSzArray: true } at && at.ElementType == et)
            {
                bool fits = need == null ? Kinds.Of(et) == VK.Ref : et == need && Kinds.Of(et) == VK.Struct;
                return fits ? (arr, true, null) : null;
            }
            return null;
        }
        return null;
    }

    /// <summary>A store of a reference value at this node (the value stored, and the slot's type); null when the node is
    /// no such store.</summary>
    public static (Node Value, TypeDesc SlotType)? RefStore(Node n) => n.Op switch
    {
        Opc.StFld when n.A[1].Kind == VK.Ref => (n.A[1], ((FieldDesc)n.X!).FieldType),
        Opc.StElem when n.A[2].Kind == VK.Ref => (n.A[2], (TypeDesc)n.X!),
        Opc.StInd when n.A[1].Kind == VK.Ref => (n.A[1], n.Type!),
        _ => null,
    };
}

/// <summary>No groups: every store Plain.</summary>
sealed class NoGroups : IGroupFacts
{
    public static readonly NoGroups Instance = new();
    public bool Any => false;
    public bool AnyArray => false;
    public IReadOnlyList<TypeDesc> CycleTypes => [];
    public int SccOf(TypeDesc t) => 0;
    public bool IsInsideField(FieldDesc f) => false;
    public bool IsInsideElements(TypeDesc arrayType) => false;
    public StoreKind KindOf(MethodDesc m, Node store) => StoreKind.Plain;
    public bool AddressStoreMayLink(TypeDesc valueType) => false;
    public bool VisitsDependents(TypeDesc t) => false;
    public bool AnyParts => false;
    public FieldDesc? UpOfSlot(FieldDesc slot) => null;
    public FieldDesc? SlotOfUp(FieldDesc up) => null;
    public IReadOnlyList<(TypeDesc Type, FieldDesc Up)> PartTypes => [];
    public (FieldDesc Up, TypeDesc ListType)? PartListOfSlot(FieldDesc slot) => null;
    public IEnumerable<(TypeDesc ListType, FieldDesc Up)> PartListTypes => [];
    public bool IsListUp(FieldDesc up) => false;
    public bool IsPartListMethod(MethodDesc m) => false;
}

/// <summary>The conservative default (5.1 with no edge removed): the nodes are the constructed reference types (classes
/// and single-dimension arrays of references); an edge goes from a type, through each of its instance reference fields
/// (and its elements), to the constructed reference types the slot can hold: the solved TypeSet of the field's key
/// (ProgramSolution.FieldHolds/ElementsHold) where it is known, else every constructed type the slot's declared type
/// admits. A component is cycle-capable when it has two types or a self-loop. A slot is Inside when it can hold a type of
/// the component of a cycle-capable type that has it. References inside structs (a struct field, a box, an array of
/// structs) are no edges: such slots stay plain counted references, so a cycle through one is not collected.</summary>
sealed class SimpleGroups : IGroupFacts
{
    readonly Dictionary<TypeDesc, int> _scc = new();
    readonly HashSet<FieldDesc> _insideFields = new();
    readonly List<TypeDesc> _cycleTypes = [];
    readonly ConcurrentDictionary<TypeDesc, bool> _addrLinks = new();   // (read on several lowering threads: a pure function of its key)
    readonly HashSet<TypeDesc> _visitsDependents = new();
    static readonly bool s_noDependentEdges = Environment.GetEnvironmentVariable("IL2WASM_NO_DEPENDENT_EDGES") == "1";
    public bool VisitsDependents(TypeDesc t) => _visitsDependents.Contains(t);
    public bool AnyParts => false;
    public FieldDesc? UpOfSlot(FieldDesc slot) => null;
    public FieldDesc? SlotOfUp(FieldDesc up) => null;
    public IReadOnlyList<(TypeDesc Type, FieldDesc Up)> PartTypes => [];
    public (FieldDesc Up, TypeDesc ListType)? PartListOfSlot(FieldDesc slot) => null;
    public IEnumerable<(TypeDesc ListType, FieldDesc Up)> PartListTypes => [];
    public bool IsListUp(FieldDesc up) => false;
    public bool IsPartListMethod(MethodDesc m) => false;
    public bool Any => _cycleTypes.Count > 0;
    public bool AnyArray { get; private set; }
    public IReadOnlyList<TypeDesc> CycleTypes => _cycleTypes;
    public int SccOf(TypeDesc t) => _scc.GetValueOrDefault(t);
    public bool IsInsideField(FieldDesc f) => _insideFields.Contains(f);
    public bool IsInsideElements(TypeDesc arrayType) => (arrayType is ArrayType || arrayType.IsValueType) && _scc.ContainsKey(arrayType);
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_TRACE") == "1";

    public StoreKind KindOf(MethodDesc m, Node n)
    {
        if (!Any) return StoreKind.Plain;
        switch (n.Op)
        {
            case Opc.StFld when n.A[1].Kind == VK.Ref:
                // (through an object: the field's own answer. Through an address it is a struct's field, wherever the
                // struct is: no reference inside a struct is an edge here, so it is a plain counted reference)
                if (n.A[0].Kind == VK.Ref) return IsInsideField((FieldDesc)n.X!) ? StoreKind.Link : StoreKind.Plain;
                // (through an address: a struct's field, wherever the struct is, which may be an Inside slot's leaf)
                return AddressStoreMayLink(((FieldDesc)n.X!).FieldType) ? StoreKind.LinkAt : StoreKind.Plain;
            case Opc.StElem when n.A[2].Kind == VK.Ref:
            {
                // (the array's static type, or any cycle-capable array a covariant reference can be)
                var at = n.A[0].Type;
                if (at == null) return AnyArray ? StoreKind.Link : StoreKind.Plain;
                return _cycleTypes.Any(c => c is ArrayType && c.CanCastTo(at)) ? StoreKind.Link : StoreKind.Plain;
            }
            case Opc.StInd when n.A[1].Kind == VK.Ref:
                return AddressStoreMayLink(n.Type!) ? StoreKind.LinkAt : StoreKind.Plain;
        }
        return StoreKind.Plain;
    }

    public bool AddressStoreMayLink(TypeDesc valueType)
    {
        if (!Any) return false;
        // (a value that can be of a cycle-capable type: the slot it lands in may be an Inside one; the run time asks
        // the slot's object, Rt.SlotOwner)
        return _addrLinks.GetOrAdd(valueType, t => Kinds.Of(t) == VK.Ref && _cycleTypes.Any(c => c.CanCastTo(t)));
    }

    public static IGroupFacts Build(ProgramSolution? sol, IReadOnlyList<TypeDesc> constructed)
    {
        var nodes = constructed.Where(IsNode).Distinct().ToList();
        if (nodes.Count == 0) return NoGroups.Instance;
        var index = new Dictionary<TypeDesc, int>();
        for (int i = 0; i < nodes.Count; i++) index[nodes[i]] = i;
        var cones = new Dictionary<TypeDesc, int[]>();
        int[] Cone(TypeDesc declared)
        {
            if (cones.TryGetValue(declared, out var c)) return c;
            c = Enumerable.Range(0, nodes.Count).Where(i => nodes[i].CanCastTo(declared)).ToArray();
            cones[declared] = c;
            return c;
        }
        int[] Targets(IEnumerable<TypeDesc>? holds, TypeDesc declared)
        {
            if (holds == null) return Cone(declared);
            return holds.Where(t => index.ContainsKey(t) && t.CanCastTo(declared)).Select(t => index[t]).Distinct().OrderBy(i => i).ToArray();
        }
        // (a struct's references, each by its own key: what a struct slot can hold)
        // (by the declared types: a struct's fields are written through addresses the type sets do not place)
        int[] LeafTargets(TypeDesc st) => Leaves(st).SelectMany(lf => Cone(lf.FieldType)).Distinct().OrderBy(i => i).ToArray();
        // each node's slots: (the field, or null for an array's elements; the node indices it can hold)
        var slots = new List<(FieldDesc? Field, int[] To)>[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            var t = nodes[i];
            var l = slots[i] = [];
            if (t is ArrayType at)
            {
                l.Add((null, Kinds.Of(at.ElementType) == VK.Ref ? Targets(sol?.ElementsHold(at.ElementType), at.ElementType) : LeafTargets(at.ElementType)));
                continue;
            }
            if (t.IsValueType) { l.Add((null, LeafTargets(t))); continue; }
            foreach (var f in RefFields(t)) l.Add((f, Kinds.Of(f.FieldType) == VK.Ref ? Targets(sol?.FieldHolds(f), f.FieldType) : LeafTargets(f.FieldType)));
        }
        // (5.5: a ConditionalWeakTable<K, V>'s entries are key-to-value edges, a pseudo-hub on each type a K can be,
        // to the types a V can be: a dependent handle's slot, which the solve does not see; IL2WASM_NO_DEPENDENT_EDGES=1:
        // none, a value that holds its key keeps both as before)
        var dependentFrom = new HashSet<int>();
        if (!s_noDependentEdges)
            foreach (var cwt in constructed)
            {
                if (cwt is not MetadataType { HasInstantiation: true } mt || mt.Instantiation.Length != 2) continue;
                var def = (MetadataType)mt.GetTypeDefinition();
                if (def.GetName() != "ConditionalWeakTable`2" || def.GetNamespace() != "System.Runtime.CompilerServices") continue;
                var to = Cone(mt.Instantiation[1]);
                foreach (int k in Cone(mt.Instantiation[0])) { slots[k].Add((null, to)); dependentFrom.Add(k); }
            }
        // Tarjan, iterative (the graph can be deep)
        var comp = new int[nodes.Count];
        Array.Fill(comp, -1);
        var low = new int[nodes.Count];
        var num = new int[nodes.Count];
        Array.Fill(num, -1);
        var onStack = new bool[nodes.Count];
        var stack = new Stack<int>();
        int counter = 0, comps = 0;
        var compSize = new List<int>();
        for (int root = 0; root < nodes.Count; root++)
        {
            if (num[root] >= 0) continue;
            var work = new Stack<(int v, int slot, int k)>();
            work.Push((root, 0, 0));
            num[root] = low[root] = counter++; stack.Push(root); onStack[root] = true;
            while (work.Count > 0)
            {
                var (v, s, k) = work.Pop();
                bool descended = false;
                while (s < slots[v].Count)
                {
                    var to = slots[v][s].To;
                    while (k < to.Length)
                    {
                        int w = to[k++];
                        if (num[w] < 0)
                        {
                            work.Push((v, s, k));
                            num[w] = low[w] = counter++; stack.Push(w); onStack[w] = true;
                            work.Push((w, 0, 0));
                            descended = true;
                            break;
                        }
                        if (onStack[w]) low[v] = Math.Min(low[v], num[w]);
                    }
                    if (descended) break;
                    s++; k = 0;
                }
                if (descended) continue;
                if (low[v] == num[v])
                {
                    int size = 0;
                    while (true) { int w = stack.Pop(); onStack[w] = false; comp[w] = comps; size++; if (w == v) break; }
                    compSize.Add(size);
                    comps++;
                }
                if (work.Count > 0) { var (p, _, _) = work.Peek(); low[p] = Math.Min(low[p], low[v]); }
            }
        }
        var g = new SimpleGroups();
        // cycle-capable: two types, or a self-loop; numbered 1 and up in node order (stable: the solution's order)
        var number = new Dictionary<int, int>();
        for (int i = 0; i < nodes.Count; i++)
        {
            int c = comp[i];
            bool capable = compSize[c] > 1 || slots[i].Any(sl => sl.To.Contains(i));
            if (!capable) continue;
            if (!number.TryGetValue(c, out int n)) number[c] = n = number.Count + 1;
            g._scc[nodes[i]] = n;
            g._cycleTypes.Add(nodes[i]);
            if (nodes[i] is ArrayType) g.AnyArray = true;
        }
        if (g._cycleTypes.Count == 0) return NoGroups.Instance;
        // Inside slots: a slot of a cycle-capable type that can hold a type of its component
        for (int i = 0; i < nodes.Count; i++)
        {
            if (!g._scc.ContainsKey(nodes[i])) continue;
            foreach (var (f, to) in slots[i])
                if (f != null && to.Any(w => comp[w] == comp[i])) g._insideFields.Add(f);
            if (dependentFrom.Contains(i)) g._visitsDependents.Add(nodes[i]);
        }
        // (an array type is cycle-capable through its elements alone: they hold its component)
        if (s_trace)
            foreach (var grp in g._cycleTypes.GroupBy(t => g._scc[t]))
                Console.Error.WriteLine($"groups: component {grp.Key} ({grp.Count()} types): {string.Join(", ", grp.Take(12))}{(grp.Count() > 12 ? ", ..." : "")}");
        return g;
    }

    /// <summary>A node of the type graph: a class (not string, not a delegate's own runtime fields' types aside) or a
    /// single-dimension array of references.</summary>
    static bool IsNode(TypeDesc t) =>
        t is ArrayType at ? at.IsSzArray && Kinds.Counted(at.ElementType)
        // (a box of a struct with references: its contents are its slots; IL2WASM_NO_BOX_SLOTS=1: no node)
        : t is DefType { IsValueType: true } && !t.IsNullable && !t.IsGenericDefinition && Kinds.Counted(t) ? !s_noBoxSlots
        : t is DefType { IsValueType: false, IsInterface: false } && !t.IsString && !t.IsGenericDefinition;
    internal static readonly bool s_noBoxSlots = Environment.GetEnvironmentVariable("IL2WASM_NO_BOX_SLOTS") == "1";

    /// <summary>The instance fields of a class that hold references (reference fields and structs with references),
    /// its bases' too.</summary>
    internal static IEnumerable<FieldDesc> RefFields(TypeDesc t)
    {
        for (TypeDesc? c = t; c != null; c = c.BaseType)
            foreach (var f in c.GetFields())
                if (!f.IsStatic && Kinds.Counted(f.FieldType)) yield return f;
    }

    /// <summary>The reference fields inside a struct, nested structs' too.</summary>
    internal static IEnumerable<FieldDesc> Leaves(TypeDesc st)
    {
        foreach (var f in st.GetFields())
        {
            if (f.IsStatic) continue;
            if (Kinds.Of(f.FieldType) == VK.Ref) yield return f;
            else if (Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType)) foreach (var l in Leaves(f.FieldType)) yield return l;
        }
    }
}
