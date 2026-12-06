#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Clone tokens (docs/design/SHIFT-3.md 2.2): a call site whose result is an isolated structure, objects the callee made and
/// stored nowhere but in each other before it returned, gets tokens of its own for the whole structure, and the structure's slots
/// are the clone's own. The token solve's heap is keyed by type (MemKey.Elem(string): every string any string[] of the program was
/// given), so a token for the returned array alone (FreshInfo's call tokens) still reads every string of the program out of it. A
/// clone owns its slots:
/// <list type="bullet">
/// <item>its <b>roots</b> are the call's tokens (SiteTokens' _callTok: one per type the callee returns fresh);</item>
/// <item>its <b>members</b> are the fresh objects the callee chain stores into the roots while they are fresh (a Substring's string
/// stored into Split's array), each renamed per call: a member token of the clone's own (σ) for each template token of the chain;</item>
/// <item>its <b>contents</b> (a Site variable per root token and key, never the type's key) are what the chain's direct stores into
/// the roots put there (members renamed, pass-through parameters replaced by this call's actual arguments, anything else as the
/// solve has it), what is stored later through a receiver whose set holds the root, and the "wild" stores of the key, those whose
/// receiver the solve does not know (unknown sets, stores through an address, the array model).</item>
/// </list>
/// A read whose receiver's tokens are all roots of clones (and empty arrays) reads only the contents and the wild stores; a read
/// whose receiver may be a clone among other objects reads the type's key and the clones' contents (so a member is seen by its clone
/// token wherever it can be seen). The chain must be checkable: its roots are used only as containers of direct stores, compared,
/// measured, returned, kept in a local whose address goes only to Array.Resize (modeled: its copy moves the elements into its
/// fresh array), or passed to helpers that do the same; members are used only by their store. After the solve an audit turns a
/// clone off, and the solve runs again, when the clone's roots reach an address (an element's or a field's address, a span, a
/// raw intrinsic) or the array model (Array.Copy, GetValue/SetValue), where the solve would read or write its slots by type.
/// <para>IL2WASM_NO_CLONE_TOKENS=1: none (FreshInfo's call tokens over the type's keys, as before). IL2WASM_CLONE_TOKENS_TRACE=1:
/// what was made and why a clone was turned off. Bounded by IL2WASM_SITE_TOKEN_MAX with the other tokens.</para></summary>
public sealed partial class ProgramSolution
{
    static readonly bool s_noCloneTokens = Environment.GetEnvironmentVariable("IL2WASM_NO_CLONE_TOKENS") == "1";
    static readonly bool s_cloneTrace = Environment.GetEnvironmentVariable("IL2WASM_CLONE_TOKENS_TRACE") == "1";
    static readonly bool s_cloneMemberTrace = Environment.GetEnvironmentVariable("IL2WASM_CLONE_TOKENS_TRACE") == "2";
    readonly HashSet<int> _memberIds = new();
    static readonly string? s_cloneReadTrace = Environment.GetEnvironmentVariable("IL2WASM_CLONE_READ_TRACE") is { Length: > 0 } crt ? crt : null;
    /// <summary>The Site variable index of the wild stores of a key (the site heap's own wild variable is -1).</summary>
    const int CloneWild = -3;
    const int ShapeDepth = 8;

    /// <summary>A call site with an isolated result: its roots, its member tokens, whether the audit turned it off.</summary>
    sealed class Clone
    {
        public required MethodDesc Caller;
        public required Node Call;
        public required MethodDesc Callee;
        public required int[] Roots;
        /// <summary>Template token (a site or call token of the chain) to this clone's member token.</summary>
        public readonly Dictionary<int, int> Sigma = new();
        public bool Off;
        public string? Why;
    }

    /// <summary>One item of a value stored into a root: a member (a fresh leaf only this store uses), a parameter of the method,
    /// or anything else (its set as the solve has it).</summary>
    readonly record struct ShapeItem(byte Kind, Node? Leaf, int Param)
    {
        public const byte Member = 0, Arg = 1, Other = 2;
    }

    sealed class ShapeStore
    {
        public required Node Store;
        public required MemKey Key;
        public readonly List<ShapeItem> Items = [];
    }

    /// <summary>What a fresh-result method does to the roots it returns, from its body: the direct stores into them, the fresh calls
    /// among its roots whose own structures are part of its (links), and the parameters its structure may hold (by store key).</summary>
    sealed class Shape
    {
        public readonly List<ShapeStore> Stores = [];
        public readonly List<(Node Call, MethodDesc Callee)> Links = [];
        public readonly List<(MemKey Key, int Param)> Args = [];
        /// <summary>The nodes whose values are the roots (allocations, fresh calls, loads of a root local), for the use checks.</summary>
        public readonly HashSet<Node> RootValues = [];
    }

    readonly Dictionary<MethodDesc, Shape?> _shapes = new();
    readonly HashSet<MethodDesc> _shapeBusy = new();
    readonly List<Clone> _clones = [];
    readonly Dictionary<int, Clone> _cloneOfRoot = new();
    readonly Dictionary<(MethodDesc, int), Clone> _cloneAt = new();
    readonly Dictionary<MethodDesc, List<Clone>> _clonesInChain = new();
    readonly Dictionary<(MethodDesc, int), ShapeStore> _shapeStoreAt = new();
    readonly Dictionary<(MethodDesc, int), MethodDesc> _linkAt = new();
    readonly HashSet<int> _emptyArrayTokens = new();
    readonly HashSet<int> _literalIds = new();
    /// <summary>The fresh call sites in registration order (SiteTokens.RegisterTokens), for the clones' numbering.</summary>
    readonly List<(MethodDesc Caller, Node Call, MethodDesc Callee)> _freshCalls = [];
    /// <summary>The clones the audit turned off, kept across the solve's reruns (by caller and call node).</summary>
    /// <summary>The clones the audit turned off, by caller, callee and the call's place among the caller's calls of it: kept for
    /// the compile's later rounds (one type system), which then need no second solve for them. A clone turned off is only less
    /// precise, never unsound, and the rounds run in one order, so the bytes stay the same from build to build.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeSystemContext, HashSet<(MethodDesc, MethodDesc, int)>> s_clonesOff = new();
    HashSet<(MethodDesc, MethodDesc, int)> ClonesOff => s_clonesOff.GetValue(_all![0].Context, _ => new());

    (MethodDesc, MethodDesc, int) OffKey(Clone c)
    {
        int k = 0;
        if (HeldBody(c.Caller) is { } b)
            foreach (var bl in b.Blocks)
                foreach (var n in bl.Code)
                {
                    if (n == c.Call) return (c.Caller, c.Callee, k);
                    if (n.Op == c.Call.Op && n.X == c.Call.X) k++;
                }
        return (c.Caller, c.Callee, -1 - c.Call.Id);
    }

    bool ClonesOn => _tokMode && _clones.Count > 0;

    /// <summary>The tokens of the clones that are on (roots and members): no unknown set holds them, the cones leave them out (the
    /// audit turns off a clone whose token reaches an unknown set, so the cone never needs them).</summary>
    readonly HashSet<int> _tracked = new();
    readonly Dictionary<TypeDesc, int[]> _tokTopCones = new();
    readonly Dictionary<int, Clone> _memberOwner = new();

    /// <summary>Before each solve: the tracked tokens of the clones still on; the cones are made again without them.</summary>
    void TrackClones()
    {
        _tracked.Clear();
        _tokTopCones.Clear();
        _coneSets.Clear();
        foreach (var c in _clones)
        {
            if (c.Off) continue;
            foreach (int r in c.Roots) _tracked.Add(r);
            foreach (int x in c.Sigma.Values) _tracked.Add(x);
        }
    }

    /// <summary>A literal string's token: immortal (count -1), so no count of it ever needs the atomic protocol (ThreadEscape asks).</summary>
    internal bool IsImmortalToken(int id) => _literalIds.Contains(id);

    void ClearClones()
    {
        _shapes.Clear(); _clones.Clear(); _cloneOfRoot.Clear(); _cloneAt.Clear(); _clonesInChain.Clear(); _shapeStoreAt.Clear();
        _linkAt.Clear(); _emptyArrayTokens.Clear(); _literalIds.Clear(); _freshCalls.Clear(); _paramReadOnly.Clear(); _memberIds.Clear(); _memberOwner.Clear(); _tracked.Clear(); _nodeById.Clear();
    }

    // ---- registration (before the solve, after every site token is numbered)

    /// <summary>The clones of the fresh call sites whose callee has a checkable shape, with their member tokens. False: over the bound.</summary>
    bool RegisterClones()
    {
        foreach (var lit in _literalTokens.Values) _literalIds.Add(lit);
        // (IL2WASM_SITE_HEAP: the stores of the site heap take the element writes before the clones' hook sees them)
        if (s_noCloneTokens || s_siteHeap > 0) return true;
        foreach (var (caller, call, callee) in _freshCalls)
        {
            if (!_callTok.TryGetValue((caller, call.Id), out var roots) || ShapeOf(callee, 0) is not { } top || !HasSlots(top, 0)) continue;
            // (roots are arrays of references: their elements are written only by element stores, the array model and addresses)
            if (!roots.All(r => TypeOfId(r) is ArrayType { ElementType.IsValueType: false })) continue;
            var c = new Clone { Caller = caller, Call = call, Callee = callee, Roots = roots };
            if (ClonesOff.Contains(OffKey(c))) { c.Off = true; c.Why = "turned off by the audit (this round or one before)"; }
            // (the chain, in a fixed order: the callee, then its links' callees depth first)
            var chain = new List<MethodDesc>();
            void Walk(MethodDesc f, int depth)
            {
                if (depth > ShapeDepth || chain.Contains(f) || ShapeOf(f, 0) is not { } sh) return;
                chain.Add(f);
                foreach (var (_, g) in sh.Links) Walk(g, depth + 1);
            }
            Walk(callee, 0);
            if (s_siteTrace) _tokWhere = "clone of " + callee + " in " + caller;
            foreach (var f in chain)
            {
                var sh = ShapeOf(f, 0)!;
                foreach (var s in sh.Stores) foreach (var it in s.Items) if (it.Kind == ShapeItem.Member) AddMembers(c, f, it.Leaf!);
                foreach (var (link, g) in sh.Links)
                    foreach (var (_, p) in ShapeOf(g, 0)!.Args)
                        if (p < link.A.Length) foreach (var leaf in ArgLeaves(link.A[p])) if (MemberLeaf(f, leaf, link)) AddMembers(c, f, leaf);
                if (!_clonesInChain.TryGetValue(f, out var l)) _clonesInChain[f] = l = [];
                l.Add(c);
            }
            _clones.Add(c);
            _cloneAt[(caller, call.Id)] = c;
            foreach (int r in roots) _cloneOfRoot[r] = c;
            if (_tokType.Count > s_tokenMax) return false;
        }
        // (the empty arrays: a NewArr of constant length 0 has no element to read)
        foreach (var ((m, id), tok) in _tokSite)
            if (HeldBody(m) is { } b && NodeById(b, id) is { Op: Opc.NewArr } na && na.A.Length > 0 && na.A[0].Op == Opc.Const && na.A[0].I == 0) _emptyArrayTokens.Add(tok);
        if (s_cloneTrace) Console.Error.WriteLine($"clones: {_clones.Count} clones of {_freshCalls.Count} fresh calls, {_clones.Sum(c => c.Sigma.Count)} member tokens, {_shapes.Count(kv => kv.Value != null)} shapes");
        return true;
    }

    readonly Dictionary<Body, Dictionary<int, Node>> _nodeById = new();
    Node? NodeById(Body b, int id)
    {
        if (!_nodeById.TryGetValue(b, out var d))
        {
            _nodeById[b] = d = new Dictionary<int, Node>();
            foreach (var bl in b.Blocks) { foreach (var n in bl.Phis) d[n.Id] = n; foreach (var n in bl.Code) d[n.Id] = n; }
        }
        return d.GetValueOrDefault(id);
    }

    /// <summary>The template tokens of a member leaf (a site token, or a fresh call's tokens), each given a member token of the clone's own.</summary>
    void AddMembers(Clone c, MethodDesc f, Node leaf)
    {
        foreach (int t in TemplateTokens(f, leaf))
            if (!c.Sigma.ContainsKey(t)) { int x = NewToken(TokenTypeIndex(t)); c.Sigma[t] = x; _memberIds.Add(x); _memberOwner[x] = c; }
    }

    IEnumerable<int> TemplateTokens(MethodDesc f, Node leaf)
    {
        if (_tokSite.TryGetValue((f, leaf.Id), out int t)) yield return t;
        if (_callTok.TryGetValue((f, leaf.Id), out var ts)) foreach (int x in ts) yield return x;
    }

    // ---- shapes (syntactic, from the held bodies)

    /// <summary>The structure holds something in a slot: a store, a parameter, or a link whose structure does (a fresh string alone
    /// has no slot, and its call token already is the call's own).</summary>
    bool HasSlots(Shape sh, int depth) => sh.Stores.Count > 0 || sh.Args.Count > 0 || depth < ShapeDepth && sh.Links.Any(l => ShapeOf(l.Callee, 0) is { } g && HasSlots(g, depth + 1));

    /// <summary>FreshInfo's leaf for a load of a root local (RootSlot), every load of which lets nothing out: the types it holds.</summary>
    TypeDesc[]? FreshSlotTypes(MethodDesc f, Body body, int slot, Dictionary<Node, List<Node>> users)
    {
        if (!RootSlot(f, body, slot)) return null;
        var types = new List<TypeDesc>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.VarLd && (int)n.I == slot && !OnlyBenign(f, users, n, true, 3)) return null;
                if (n.Op == Opc.VarSt && (int)n.I == slot)
                    foreach (var l in ArgLeaves(n.A[0]))
                    {
                        var t = l.Op == Opc.NewArr ? l.Type : l.Op == Opc.NewObj && l.X is MethodDesc c ? c.OwningType : null;
                        if (t != null && !types.Contains(t)) types.Add(t);
                    }
            }
        return types.Count > 0 ? [.. types] : null;
    }

    /// <summary>A leaf is a fresh object of the method: an allocation with a site token, or a call with call tokens.</summary>
    bool FreshLeaf(MethodDesc f, Node leaf) => _tokSite.ContainsKey((f, leaf.Id)) && leaf.Op is Opc.NewObj or Opc.NewArr or Opc.Box or Opc.Call || _callTok.ContainsKey((f, leaf.Id));

    /// <summary>The leaves of a value (through phis), parameters included.</summary>
    static IEnumerable<Node> ArgLeaves(Node v)
    {
        var seen = new HashSet<Node>();
        var stack = new Stack<Node>();
        stack.Push(v);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!seen.Add(x)) continue;
            if (x.Op == Opc.Phi) { foreach (var a in x.A) stack.Push(a); continue; }
            yield return x;
        }
    }

    /// <summary>A fresh leaf whose only uses are the given node (the store or the link call it goes into), phis that lead only to it,
    /// and uses that let nothing out (compared, measured, passed to a callee that keeps nothing of it).</summary>
    bool MemberLeaf(MethodDesc f, Node leaf, Node into)
    {
        if (!FreshLeaf(f, leaf) || HeldBody(f) is not { } body) return false;
        var users = UsersOf(f, body);
        var seen = new HashSet<Node> { leaf };
        var stack = new Stack<Node>();
        stack.Push(leaf);
        bool reached = false;
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!users.TryGetValue(x, out var us)) continue;
            foreach (var u in us)
            {
                if (u == into) { reached = true; continue; }
                switch (u.Op)
                {
                    case Opc.Phi: if (seen.Add(u)) stack.Push(u); break;
                    case Opc.Cmp: break;
                    case Opc.LdLen when u.A[0] == x: break;
                    case Opc.Call when u.X is MethodDesc c && (CallKind)u.Sub == CallKind.Direct && c != f:
                        for (int k = 0; k < u.A.Length; k++) if (u.A[k] == x && !ParamReadOnly(c, k, 3)) return false;
                        break;
                    default: return false;
                }
            }
        }
        return reached;
    }

    readonly Dictionary<(MethodDesc, int), bool> _paramReadOnly = new();

    /// <summary>The callee neither lets the parameter's reference out nor stores into it, reads its slots or takes an address in it:
    /// it compares it, measures it, and passes it to callees that do the same (to a depth). Its slots stay what the caller put there.</summary>
    bool ParamReadOnly(MethodDesc c, int k, int depth)
    {
        if (_paramReadOnly.TryGetValue((c, k), out bool r)) return r;
        r = false;
        if (depth > 0 && Covers(c) && HeldBody(c) is { } body && _freshBusy.Add(c))
        {
            try
            {
                var users = UsersOf(c, body);
                r = true;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op == Opc.Arg && (int)n.I == k && !RootUsesOk(c, users, n, null, depth - 1, false)) { r = false; break; }
            }
            finally { _freshBusy.Remove(c); }
        }
        return _paramReadOnly[(c, k)] = r;
    }

    /// <summary>The uses of a root value: a container of direct stores (recorded), compared, measured, returned (when allowed), a phi,
    /// kept in a root local, passed to read-only callees. No read of its slots, no address in it.</summary>
    bool RootUsesOk(MethodDesc f, Dictionary<Node, List<Node>> users, Node start, List<Node>? stores, int depth, bool allowRet, HashSet<int>? rootSlots = null)
    {
        var seen = new HashSet<Node> { start };
        var stack = new Stack<Node>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!users.TryGetValue(x, out var us)) continue;
            foreach (var u in us)
            {
                switch (u.Op)
                {
                    case Opc.Ret: if (!allowRet) return false; break;
                    case Opc.Phi: if (seen.Add(u)) stack.Push(u); break;
                    case Opc.Cmp: break;
                    case Opc.LdLen when u.A[0] == x: break;
                    case Opc.StFld or Opc.StElem when stores != null && u.A[0] == x && !u.A.Skip(1).Contains(x): stores.Add(u); break;
                    case Opc.VarSt when rootSlots != null && rootSlots.Contains((int)u.I): break;
                    case Opc.Call when u.X is MethodDesc c && (CallKind)u.Sub == CallKind.Direct && c != f && depth > 0:
                        for (int k = 0; k < u.A.Length; k++) if (u.A[k] == x && !ParamReadOnly(c, k, depth)) return false;
                        break;
                    default: return false;
                }
            }
        }
        return true;
    }

    /// <summary>Array.Resize&lt;T&gt;(ref T[], int): moves the elements of the array in the local into a fresh array it stores there
    /// (modeled: the elements stay the structure's, its copy writes nothing a clone reads).</summary>
    static bool IsArrayResize(MethodDesc? m) =>
        m != null && m.GetName() == "Resize" && m.HasInstantiation && m.OwningType is MetadataType { } t && t.GetName() == "Array" && t.GetNamespace() == "System" && m.Signature.Length == 2;

    /// <summary>A local of the method that holds a root: every store into it is of a fresh allocation, its address goes only to
    /// Array.Resize, and every load of it is used as a root is (each load's uses are checked by the caller).</summary>
    bool RootSlot(MethodDesc f, Body body, int slot)
    {
        bool any = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.VarSt && (int)n.I == slot)
                {
                    if (n.A.Length == 0) return false;
                    foreach (var leaf in ArgLeaves(n.A[0]))
                        if (!(leaf.Op == Opc.NewArr || leaf.Op == Opc.NewObj && leaf.X is MethodDesc ctor && _host.ConstructorTarget(ctor) == ctor) && leaf.Op != Opc.LdNull) return false;
                    any = true;
                }
                else if (n.Op == Opc.LocA && (int)n.I == slot)
                {
                    var users = UsersOf(f, body);
                    if (!users.TryGetValue(n, out var us)) continue;
                    foreach (var u in us)
                        if (!(u.Op == Opc.Call && u.X is MethodDesc rm && IsArrayResize(rm) && u.A.Length == 2 && u.A[0] == n && u.A[1] != n)) return false;
                }
            }
        return any;
    }

    /// <summary>The shape of a fresh-result method, or null: not one, or not checkable (a root used in a way the shape does not
    /// follow, a member used elsewhere). Memoised; a recursion is not followed.</summary>
    Shape? ShapeOf(MethodDesc f, int depth)
    {
        if (_shapes.TryGetValue(f, out var known)) return known;
        if (depth > ShapeDepth || FreshInfo(f) is not { } fi || HeldBody(f) is not { } body || !_shapeBusy.Add(f)) return null;
        Shape? sh = new Shape();
        try
        {
            var users = UsersOf(f, body);
            var stores = new List<Node>();
            var slots = new HashSet<int>();
            foreach (var leaf in fi.Leaves) if (leaf.Op == Opc.VarLd) slots.Add((int)leaf.I);
            foreach (int s in slots) if (!RootSlot(f, body, s)) { sh = null; break; }
            if (sh != null)
            {
                // (the root values: the fresh leaves, every load of a root local, the allocations stored into one)
                foreach (var leaf in fi.Leaves) sh.RootValues.Add(leaf);
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (n.Op == Opc.VarLd && slots.Contains((int)n.I)) sh.RootValues.Add(n);
                        if (n.Op == Opc.VarSt && slots.Contains((int)n.I) && n.A.Length > 0) foreach (var l in ArgLeaves(n.A[0])) if (l.Op != Opc.LdNull) sh.RootValues.Add(l);
                    }
                foreach (var rv in sh.RootValues)
                    if (!RootUsesOk(f, users, rv, stores, 3, true, slots)) { sh = null; break; }
            }
            if (sh != null)
            {
                foreach (var leaf in fi.Leaves)
                    if (leaf.Op == Opc.Call && leaf.X is MethodDesc g && (CallKind)leaf.Sub == CallKind.Direct && _callTok.ContainsKey((f, leaf.Id)))
                    {
                        if (ShapeOf(g, depth + 1) is null) { sh = null; break; }
                        sh.Links.Add((leaf, g));
                    }
                    else if (leaf.Op == Opc.NewObj && leaf.X is MethodDesc ctor && _host.ConstructorTarget(ctor) is { } tgt && tgt != ctor)
                    {
                        if (ShapeOf(tgt, depth + 1) is null) { sh = null; break; }
                        sh.Links.Add((leaf, tgt));
                    }
            }
            if (sh != null)
            {
                foreach (var n in stores.Distinct().OrderBy(n => n.Id))
                {
                    var key = n.Op == Opc.StElem && n.A[0].Type is ArrayType at ? MemKey.Elem(at.ElementType) : (MemKey?)null;
                    if (key is not { } k) { sh = null; break; }
                    var ss = new ShapeStore { Store = n, Key = k };
                    var value = n.Op == Opc.StFld ? n.A[1] : n.A[2];
                    if (value.Kind != VK.Ref) continue;
                    foreach (var leaf in ArgLeaves(value)) AddItems(f, ss.Items, leaf, n, 0);
                    sh.Stores.Add(ss);
                }
            }
            if (sh != null)
            {
                foreach (var ss in sh.Stores) foreach (var it in ss.Items) if (it.Kind == ShapeItem.Arg && !sh.Args.Contains((ss.Key, it.Param))) sh.Args.Add((ss.Key, it.Param));
                foreach (var (link, g) in sh.Links)
                    foreach (var (k, p) in ShapeOf(g, depth + 1)!.Args)
                        if (p < link.A.Length)
                            foreach (var leaf in ArgLeaves(link.A[p]))
                                if (leaf.Op == Opc.Arg && leaf.Kind == VK.Ref && !sh.Args.Contains((k, (int)leaf.I))) sh.Args.Add((k, (int)leaf.I));
            }
        }
        finally { _shapeBusy.Remove(f); }
        if (sh != null)
        {
            foreach (var s in sh.Stores) _shapeStoreAt[(f, s.Store.Id)] = s;
            foreach (var (link, g) in sh.Links) _linkAt[(f, link.Id)] = g;
        }
        if (s_cloneTrace) Console.Error.WriteLine("clones: shape of " + f + (sh == null ? ": none" : $": {sh.Stores.Count} stores, {sh.Links.Count} links, {sh.Args.Count} parameters"));
        return _shapes[f] = sh;
    }

    /// <summary>The items of a leaf of a value stored into a root: a member (and, for a fresh call, the parameters it passes through),
    /// a parameter of the method, or something else.</summary>
    void AddItems(MethodDesc f, List<ShapeItem> items, Node leaf, Node into, int depth)
    {
        if (leaf.Op == Opc.Arg && leaf.Kind == VK.Ref) { items.Add(new ShapeItem(ShapeItem.Arg, leaf, (int)leaf.I)); return; }
        if (leaf.Op is Opc.LdNull) return;
        if (MemberLeaf(f, leaf, into))
        {
            items.Add(new ShapeItem(ShapeItem.Member, leaf, -1));
            // (a fresh call's result is also the arguments it passes through: their leaves, this method's)
            if (depth < 4 && leaf.Op == Opc.Call && leaf.X is MethodDesc cm && PassThrough(cm) is { } ps)
                foreach (int p in ps) if (p < leaf.A.Length) foreach (var l2 in ArgLeaves(leaf.A[p])) AddItems(f, items, l2, leaf, depth + 1);
            return;
        }
        items.Add(new ShapeItem(ShapeItem.Other, leaf, -1));
    }

    // ---- the solve (called from TypeSets.cs)

    /// <summary>The set of a store's items in this clone: members renamed, a fresh call's other returns, the rest as the solve has it
    /// (the parameters are written by the calls).</summary>
    IdSet? ItemsSet(State st, MethodDesc f, Clone c, List<ShapeItem> items, Func<Node, IdSet?> of)
    {
        IdSet? acc = IdSet.Empty;
        foreach (var it in items)
        {
            switch (it.Kind)
            {
                case ShapeItem.Member:
                    var ids = new List<int>();
                    foreach (int t in TemplateTokens(f, it.Leaf!)) ids.Add(c.Sigma.TryGetValue(t, out int ct) ? ct : t);
                    if (ids.Count > 0) acc = Join(acc, Pool.Of(ids));
                    // (what the fresh call returns apart from its fresh objects and the parameters it passes through: RetOther of the token solve)
                    if (it.Leaf!.Op == Opc.Call && it.Leaf.X is MethodDesc cm) acc = Join(acc, ReadVar(st, new Var(VarKind.Ret, cm, 2, default), f));
                    else if (it.Leaf.Op == Opc.NewObj && it.Leaf.X is MethodDesc ctor && _host.ConstructorTarget(ctor) is { } tgt && tgt != ctor) acc = Join(acc, ReadVar(st, new Var(VarKind.Ret, tgt, 2, default), f));
                    break;
                case ShapeItem.Other:
                    acc = Join(acc, of(it.Leaf!));
                    break;
            }
            if (acc == null) return null;
        }
        return acc;
    }

    /// <summary>The key a store's key names in a root token's objects (an element of the root's array type, or the field), or null.</summary>
    MemKey? RootKey(int root, MemKey k)
    {
        var t = TypeOfId(root);
        return k.Kind is KeyKind.Elem or KeyKind.Slot && t is ArrayType at && !at.ElementType.IsValueType ? MemKey.Elem(at.ElementType) : null;
    }

    void WriteContents(State st, Clone c, MemKey k, IdSet? set, Action<MethodDesc> enqueue)
    {
        if (set is { IsEmpty: true }) return;
        foreach (int r in c.Roots) if (RootKey(r, k) is { } rk) Write(st, new Var(VarKind.Site, null, r, rk), set, enqueue);
    }

    /// <summary>Hook (Sinks.Key: a field or element store): the type's key write, as before, and the clones' share of it: a direct
    /// store of a chain into its roots goes into the clones' contents (members renamed), a store through a receiver that may be a
    /// clone's root into that root's contents, an element store through a receiver the solve does not know into the key's wild
    /// stores. A store through an address cannot reach a clone (the audit turns off a clone any address is made in), nor can the
    /// array model's (it turns off a clone given to Array.Copy or SetValue). True: the key was written here.</summary>
    bool CloneStore(State st, MethodDesc m, Node n, MemKey k, Node v, Node? recv, Func<Node, IdSet?> of, Action<MethodDesc> enqueue)
    {
        if (!ClonesOn || k.Kind is not (KeyKind.Elem or KeyKind.Slot) || n.Op != Opc.StElem) return false;
        var val = of(v);
        if (s_cloneMemberTrace && val is { } vt && vt.Items.ToArray().Any(i => _memberIds.Contains(i))) Console.Error.WriteLine($"clones: member stored into {k} by {m} at v{n.Id} (receiver {(recv != null && of(recv) is { } rr ? string.Join(",", rr.Items.ToArray().Select(TokenName)) : "Top")})");
        Write(st, new Var(VarKind.Key, null, 0, k), val, enqueue);
        var r = recv != null && recv.Kind == VK.Ref ? of(recv) : null;
        if (r is not { } rs) { Write(st, new Var(VarKind.Site, null, CloneWild, k), val, enqueue); return true; }
        if (_shapeStoreAt.TryGetValue((m, n.Id), out var ss) && _clonesInChain.TryGetValue(m, out var cs))
            foreach (var c in cs) if (!c.Off) WriteContents(st, c, ss.Key, ItemsSet(st, m, c, ss.Items, of), enqueue);
        foreach (int t in rs.Items)
            if (_cloneOfRoot.TryGetValue(t, out var c) && !c.Off && RootKey(t, k) is { } rk) Write(st, new Var(VarKind.Site, null, t, rk), val, enqueue);
        return true;
    }

    /// <summary>Hook (Sinks, a call): a clone's call writes its pass-through parameters' actual arguments into its contents; a link
    /// of a chain writes its own arguments for the parameters its callee's structure holds.</summary>
    void CloneCall(State st, MethodDesc m, Node n, Func<Node, IdSet?> of, Action<MethodDesc> enqueue)
    {
        if (!ClonesOn) return;
        if (_cloneAt.TryGetValue((m, n.Id), out var c) && !c.Off && ShapeOf(c.Callee, 0) is { } sh)
            foreach (var (k, p) in sh.Args)
                if (p < n.A.Length) WriteContents(st, c, k, of(n.A[p]), enqueue);
        if (_linkAt.TryGetValue((m, n.Id), out var g) && ShapeOf(g, 0) is { } gs && _clonesInChain.TryGetValue(m, out var cs))
            foreach (var (k, p) in gs.Args)
            {
                if (p >= n.A.Length) continue;
                var items = new List<ShapeItem>();
                foreach (var leaf in ArgLeaves(n.A[p])) if (!(leaf.Op == Opc.Arg && leaf.Kind == VK.Ref)) AddItems(m, items, leaf, n, 0);
                foreach (var cl in cs) if (!cl.Off) WriteContents(st, cl, k, ItemsSet(st, m, cl, items, of), enqueue);
            }
    }

    sealed class CloneReadResult { public IdSet? Value; }
    readonly CloneReadResult _cloneRead = new();

    /// <summary>Hook (Value, LdFld/LdElem through a receiver): a receiver whose tokens are all clones' roots (and empty arrays) reads
    /// their contents and the key's wild stores; one that may also be something else reads the type's key and the clones' contents;
    /// null: no clone (the ordinary read).</summary>
    CloneReadResult? CloneRead(State st, MemKey k, Node? recv, Func<Node, IdSet?> of, MethodDesc reader)
    {
        if (!ClonesOn || recv == null || recv.Kind != VK.Ref || k.Kind != KeyKind.Elem) return null;
        var r = of(recv);
        IdSet? acc;
        if (r is not { } rs)
        {
            // (unknown: any clone whose root the receiver's type admits)
            acc = ReadKey(st, k, null, reader);
            foreach (var c in _clones)
            {
                if (c.Off) continue;
                foreach (int t in c.Roots)
                    if ((recv.Type == null || TypeOfId(t).CanCastTo(recv.Type)) && RootKey(t, k) is { } rk) { acc = Join(acc, ReadVar(st, new Var(VarKind.Site, null, t, rk), reader)); if (acc == null) break; }
                if (acc == null) break;
            }
            _cloneRead.Value = acc;
            return _cloneRead;
        }
        bool any = false, other = false;
        foreach (int t in rs.Items)
        {
            if (_cloneOfRoot.TryGetValue(t, out var c) && !c.Off) any = true;
            else if (!_emptyArrayTokens.Contains(t)) other = true;
        }
        if (!any)
        {
            if (s_cloneReadTrace != null && reader.ToString()!.Contains(s_cloneReadTrace))
                Console.Error.WriteLine($"clones: no clone read {k} in {reader}: receiver {string.Join(",", rs.Items.ToArray().Select(t => t + "(" + TokenName(t) + ")"))}");
            return null;
        }
        int kid = VarId(st, new Var(VarKind.Key, null, 0, k));
        bool pure = !other && !st.RawRefStore && !st.Escaped.Contains(kid);
        if (pure)
        {
            // (the key's wild stores and those of the keys that may alias it: registered as a reader of the key, so a write of an
            // alias that appears later runs this read again)
            st.Readers[kid].Add(ReaderState(reader));
            NoteRead(kid);
            if (st.ReadKeys.Add(kid)) st.ReadKeyList.Add(kid);
            acc = ReadVar(st, new Var(VarKind.Site, null, CloneWild, k), reader);
            foreach (int a in AliasesOf(st, kid)) { if (acc == null) break; acc = Join(acc, ReadVar(st, new Var(VarKind.Site, null, CloneWild, st.Vars[a].Key), reader)); }
        }
        else acc = ReadKey(st, k, null, reader);
        var wildPart = acc;
        foreach (int t in rs.Items)
        {
            if (acc == null) break;
            if (_cloneOfRoot.TryGetValue(t, out var c) && !c.Off && RootKey(t, k) is { } rk) acc = Join(acc, ReadVar(st, new Var(VarKind.Site, null, t, rk), reader));
        }
        if (s_cloneReadTrace != null && reader.ToString()!.Contains(s_cloneReadTrace))
            Console.Error.WriteLine($"clones: read {k} in {reader}: receiver {string.Join(",", rs.Items.ToArray().Select(t => t + (_cloneOfRoot.ContainsKey(t) ? "(clone)" : _emptyArrayTokens.Contains(t) ? "(empty)" : "(" + TokenName(t) + ")")))}; {(pure ? "pure" : "mixed")}; wild/key part {(wildPart == null ? "Top" : wildPart.Value.Count.ToString())}, result {(acc == null ? "Top" : acc.Value.Count.ToString())}");
        _cloneRead.Value = acc;
        return _cloneRead;
    }

    /// <summary>Hook (TokSlotHolds): what a clone's root holds in a slot, as a clone read through it alone sees it.</summary>
    bool CloneSlotHolds(int tok, MemKey k, out IdSet? set)
    {
        set = null;
        if (!SiteTokensSolved || _tokStore == null || _clones.Count == 0 || _tokMode) return false;
        // (an array made with length 0 has no element: Array.Empty's, List's)
        if (_emptyArrayTokens.Contains(tok) && k.Kind is KeyKind.Elem or KeyKind.Slot) { set = IdSet.Empty; return true; }
        using var _ = new TokScope(this);
        if (_ts is not { } st || !_cloneOfRoot.TryGetValue(tok, out var c) || c.Off || RootKey(tok, k) is not { } rk) return false;
        if (st.RawRefStore || !st.Ids.TryGetValue(new Var(VarKind.Key, null, 0, k), out int kid) || st.Escaped.Contains(kid)) return false;
        IdSet? Get(Var v) => st.Ids.TryGetValue(v, out int id) ? st.Sets[id] : IdSet.Empty;
        var acc = Join(Get(new Var(VarKind.Site, null, tok, rk)), Get(new Var(VarKind.Site, null, CloneWild, k)));
        // (the aliases of the key, as the reads saw them)
        foreach (int a in AliasesOf(st, kid)) { if (acc == null) break; acc = Join(acc, Get(new Var(VarKind.Site, null, CloneWild, st.Vars[a].Key))); }
        set = acc;
        return true;
    }

    // ---- the audit (after the solve)

    /// <summary>The clones whose roots reach what the solve reads or writes by type: an address in them (an element's or field's
    /// address, a conversion to a pointer, an intrinsic given the object), the array model (Array.Copy, GetValue, SetValue). Each is
    /// turned off; true: one was, the solve must run again.</summary>
    bool AuditClones()
    {
        if (_clones.Count == 0 || _tokStore is not { } store) return false;
        var off = new List<(Clone C, string Why)>();
        void Hit(IdSet? set, TypeDesc? declared, MethodDesc m, Node n)
        {
            if (set is { } s)
            {
                foreach (int t in s.Items) if (_cloneOfRoot.TryGetValue(t, out var c) && !c.Off) off.Add((c, n.Op + " " + n.X + " in " + m));
                return;
            }
            // (an unknown set holds no tracked token: the escape audit turns off the clone of one that reaches one)
        }
        {
            foreach (var m in Methods.Items)
            {
                if (HeldBody(m) is not { } body || IsArrayResize(m) || !store.MethodTypes.ContainsKey(m)) continue;
                IdSet? Of(Node x) => TryTokensOfNode(m, x.Id, out var s) ? s : null;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        switch (n.Op)
                        {
                            case Opc.LdElemA or Opc.LdFldA when n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                                Hit(Of(n.A[0]), n.A[0].Type, m, n);
                                break;
                            case Opc.Conv when n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                                Hit(Of(n.A[0]), n.A[0].Type, m, n);
                                break;
                            // (the array model reads the elements by type: GetValue's array, Array.Copy's source; its writes are wild stores)
                            case Opc.Call when n.X is MethodDesc am && ArraysApi(am) is "get" or "set" && n.A.Length > 0 && n.A[0].Kind == VK.Ref && !InCopySlow(m):
                                Hit(Of(n.A[0]), n.A[0].Type, m, n);
                                break;
                            case Opc.Call when n.X is MethodDesc am && ArrayCopyOperands(m, am, n) is { } ops:
                                Hit(Of(ops.Src), ops.Src.Type, m, n);
                                Hit(Of(ops.Dst), ops.Dst.Type, m, n);
                                break;
                            // (an intrinsic that makes an address of the object; an intrinsic's other uses read nothing into the flow: its
                            // Ref result is unknown, the cone, which holds the members)
                            case Opc.Call when n.X is MethodDesc cm && IsIntrinsic(m, cm) && (n.Type is ByRefType or PointerType || n.Kind is not (VK.Ref or VK.Void) && n.Type is { IsPrimitive: true } pt && pt.Category is TypeFlags.IntPtr or TypeFlags.UIntPtr):
                                for (int i = 0; i < n.A.Length; i++)
                                    if (n.A[i].Kind == VK.Ref) Hit(Of(n.A[i]), n.A[i].Type, m, n);
                                break;
                        }
                    }
            }
        }
        AuditEscapes(off);
        bool any = false;
        foreach (var (c, why) in off)
        {
            if (c.Off) continue;
            c.Off = true; c.Why = why; any = true;
            ClonesOff.Add(OffKey(c));
            if (s_cloneTrace) Console.Error.WriteLine("clones: off: " + c.Callee + " in " + c.Caller + ": " + why);
        }
        return any;
    }

    /// <summary>The clones a tracked token of which (a root or a member) may reach an unknown set: a node whose set is unknown with an
    /// operand that holds it, a store into a key whose set is unknown, a call of a method the solve does not see into or of an
    /// intrinsic, a parameter or a return whose set is unknown. The cones leave the tracked tokens out, so each such clone is turned off.</summary>
    void AuditEscapes(List<(Clone C, string Why)> off)
    {
        if (_tokStore is not { Ts: { } st }) return;
        var obj = _all![0].Context.GetWellKnownType(WellKnownType.Object);
        bool TopVar(Var v) => st.Ids.TryGetValue(v, out int id) && st.Sets[id] == null;
        foreach (var m in Methods.Items)
        {
            if (HeldBody(m) is not { } body || !_tokStore.MethodTypes.ContainsKey(m)) continue;
            foreach (var b in body.Blocks)
                foreach (var n in b.Phis.Concat(b.Code))
                {
                    List<Clone>? hit = null;
                    foreach (var a in n.A)
                        if (a.Kind == VK.Ref && TryTokensOfNode(m, a.Id, out var s) && s is { } ss)
                            foreach (int t in ss.Items)
                                if ((_cloneOfRoot.TryGetValue(t, out var c) || _memberOwner.TryGetValue(t, out c)) && !c.Off) (hit ??= []).Add(c);
                    if (hit == null) continue;
                    string? why = null;
                    if (n.Kind == VK.Ref && TryTokensOfNode(m, n.Id, out var own) && own == null) why = "an unknown value";
                    else switch (n.Op)
                    {
                        case Opc.StFld when n.X is FieldDesc f: if (TopVar(new Var(VarKind.Key, null, 0, FKey(f)))) why = "a field whose set is unknown"; break;
                        case Opc.StSFld when n.X is FieldDesc sf: if (TopVar(new Var(VarKind.Key, null, 0, FKey(sf)))) why = "a static whose set is unknown"; break;
                        case Opc.StElem when n.A.Length > 2:
                            if (TopVar(new Var(VarKind.Key, null, 0, n.A[0].Type is ArrayType at ? MemKey.Elem(at.ElementType) : MemKey.Slot(n.A[2].Type ?? obj)))) why = "elements whose set is unknown";
                            break;
                        case Opc.StInd: why = "a store through an address"; break;
                        case Opc.Ret:
                            if (TopVar(new Var(VarKind.Ret, m, 0, default)) || TopVar(new Var(VarKind.Ret, m, 1, default)) || TopVar(new Var(VarKind.Ret, m, 2, default))) why = "a return whose set is unknown";
                            break;
                        case Opc.Call or Opc.NewObj when n.X is MethodDesc cm:
                        {
                            var target = n.Op == Opc.NewObj ? _host.ConstructorTarget(cm) : cm;
                            int skip = n.Op == Opc.NewObj && target == cm ? 1 : 0;
                            if (n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct && !IsIntrinsic(m, cm))
                            {
                                // (each target the receiver's set gives: one the solve does not see into, or a parameter whose set is unknown)
                                foreach (var vt in TargetsOver(cm, n.A.Length > 0 ? n.A[0] : null, x => TryTokensOfNode(m, x.Id, out var xs) ? xs : null))
                                {
                                    if (!Covers(vt) || HeldBody(vt) == null) { why = "a virtual call the solve does not see into"; break; }
                                    for (int i = 0; i < n.A.Length && why == null; i++)
                                        if (n.A[i].Kind == VK.Ref && TopVar(new Var(VarKind.Param, vt, i, default))) why = "a parameter whose set is unknown";
                                    if (why != null) break;
                                }
                                break;
                            }
                            if (IsIntrinsic(m, cm))
                            {
                                // (an intrinsic keeps none of its operands but the value it writes through its first address)
                                if (IntrinsicSignatures.WritesThroughFirstRef(cm) || RefSlotApi(cm) is "exchange" or "write") why = "a store through an address";
                                break;
                            }
                            if (RefSlotApi(cm) is "exchange" or "write") { why = "a store through an address"; break; }
                            if (!Covers(target) || HeldBody(target) == null) { why = "a call the solve does not see into"; break; }
                            for (int i = 0; i < n.A.Length && why == null; i++)
                                if (n.A[i].Kind == VK.Ref && TopVar(new Var(VarKind.Param, target, i + skip, default))) why = "a parameter whose set is unknown";
                            break;
                        }
                        case Opc.CallI or Opc.LdFtn or Opc.LdVirtFtn or Opc.Intrinsic: why = "an indirect call"; break;
                    }
                    if (why != null) foreach (var c in hit.Distinct()) off.Add((c, why + " at " + n.Op + " " + n.X + " in " + m));
                }
        }
    }

    /// <summary>For traces: the clones and their state.</summary>
    internal IEnumerable<string> CloneReport() => _clones.Select(c => $"{c.Callee} in {c.Caller}: {(c.Off ? "off (" + c.Why + ")" : "on")}, roots {string.Join(",", c.Roots)}, {c.Sigma.Count} members");
}
