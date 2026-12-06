#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Allocation-site objects in the type sets (docs/MEMORY-IR.md 6.3), for the thread escape analysis of a threaded build.
/// The ordinary solve's sets hold constructed types; this solve runs the same flow with sets of tokens: a constructed type's
/// own index stands for the objects of that type the IR makes no site of (what a runtime function allocates, what generated
/// code allocates, what the solve cannot place: the "unknown token" of the type), and every allocation site of the IR
/// (NewObj, NewArr, Box, and a literal string by its value) has a token of its own, numbered from the number of
/// constructed types on, of the type it allocates. A value that came from one site holds that site's token; a set the
/// solve cannot see all the sources of is Top, read as the cone of its static type, which holds the unknown tokens and
/// every site token of the types it admits (so a read of it is as shared as the most shared of them). Everything else is the
/// ordinary solve: the same variables, the same flows, the same joins (the cap is larger, IL2WASM_SITE_TOKEN_CAP).
/// <para>The result is read by <see cref="ThreadEscape"/>: its closure runs over tokens, so that an object a worker reaches
/// shares its own site's token, not every object of its type (the main thread's strings, arrays and entities stay plain beside a
/// worker's error path and its own scenes). Sound by the ordinary solve's soundness: every flow it follows carries the tokens,
/// and what it does not follow is Top.</para>
/// <para>Bounded: more than IL2WASM_SITE_TOKEN_MAX sites (default 60000) and the solve is not made (the type-level analysis
/// answers; one stderr line says so). IL2WASM_NO_SITE_TOKENS=1: not made. IL2WASM_SITE_TOKENS_TRACE=1 reports it. The cap is
/// not raised for the self-compile (about 100k sites on work/shift-3): there the solve costs about twice the ordinary type
/// sets per round (20.7 s against 9.7 s in round 1, 3.5 GB allocated, about 1 GB held through lowering), far past the 3%
/// compile-time budget (coord/shift-3-counts, the site-token cap).</para></summary>
public sealed partial class ProgramSolution
{
    static readonly bool s_noSiteTokens = Environment.GetEnvironmentVariable("IL2WASM_NO_SITE_TOKENS") == "1";
    static readonly bool s_siteTrace = Environment.GetEnvironmentVariable("IL2WASM_SITE_TOKENS_TRACE") == "1";
    static readonly int s_tokenMax = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_SITE_TOKEN_MAX"), out int tm) ? tm : 60000;
    static int s_capReported;
    static readonly int s_tokCap = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_SITE_TOKEN_CAP"), out int tc) ? tc : 1024;

    /// <summary>The token solve is running, or a query is reading its sets (the ordinary state is swapped out).</summary>
    bool _tokMode;
    /// <summary>The site tokens were solved for this round's program.</summary>
    internal static readonly bool SiteGroupsRequested = Environment.GetEnvironmentVariable("IL2WASM_SITE_GROUPS") == "1";
    internal bool SiteTokensSolved { get; private set; }
    internal (long Ms, int Tokens, int Evaluations, int TopVars) SiteTokenTime;

    int _tokN;
    readonly List<int> _tokType = [];
    readonly Dictionary<(MethodDesc, int), int> _tokSite = new();
    readonly Dictionary<string, int> _literalTokens = new();
    List<int>?[]? _tokByType;
    readonly Dictionary<TypeDesc, int[]> _tokCones = new();
    TsStore? _tokStore;

    /// <summary>What a solve leaves: the sets of the variables and of the values, and the caches that depend on them.</summary>
    sealed class TsStore
    {
        public State? Ts;
        public Dictionary<MethodDesc, MethodTypes> MethodTypes = new();
        public Dictionary<int, AliasList> AliasesOf = new(), AliasesOfWrite = new();
        public Dictionary<long, bool> AliasById = new();
        public Dictionary<TypeDesc, IdSet?> ConeSets = new();
        public bool Solved;
    }

    void SwapStore(TsStore s)
    {
        (_ts, s.Ts) = (s.Ts, _ts);
        (_methodTypes, s.MethodTypes) = (s.MethodTypes, _methodTypes);
        (_aliasesOf, s.AliasesOf) = (s.AliasesOf, _aliasesOf);
        (_aliasesOfWrite, s.AliasesOfWrite) = (s.AliasesOfWrite, _aliasesOfWrite);
        (_aliasById, s.AliasById) = (s.AliasById, _aliasById);
        (_coneSets, s.ConeSets) = (s.ConeSets, _coneSets);
        (TypeSetsSolved, s.Solved) = (s.Solved, TypeSetsSolved);
    }

    /// <summary>Reads the token solve (its sets in place of the ordinary ones) while the scope lasts.</summary>
    readonly struct TokScope : IDisposable
    {
        readonly ProgramSolution _s;
        public TokScope(ProgramSolution s) { _s = s; s.SwapStore(s._tokStore!); s._tokMode = true; }
        public void Dispose() { _s._tokMode = false; _s.SwapStore(_s._tokStore!); }
    }

    /// <summary>The type an id of a set stands for: a constructed type's index, or a site token's (its allocation's type).</summary>
    TypeDesc TypeOfId(int i) => i < _all!.Length ? _all[i] : _all[_tokType[i - _tokN]];

    /// <summary>The ids a static type admits: its constructed types, and in the token solve their site tokens too.</summary>
    int[] ConeIds(TypeDesc t)
    {
        var cone = ConeOf(t);
        if (!_tokMode || _tokByType == null) return cone;
        if (_tokCones.TryGetValue(t, out var known)) return known;
        var all = new List<int>(cone);
        foreach (int i in cone) if (_tokByType[i] is { } l) all.AddRange(l);
        all.Sort();
        return _tokCones[t] = [.. all];
    }

    /// <summary>The ids an unknown set of a static type stands for: its cone, less the tokens of the clones that are on (no unknown
    /// set holds one: the audit turns off a clone whose token reaches one).</summary>
    int[] UnknownConeIds(TypeDesc t) => _tokMode && _tokByType != null && _tracked.Count > 0 ? TokenCone(t) : ConeIds(t);

    /// <summary>The site token of an allocation node, or null (a site no token was made for: the type's own).</summary>
    int? SiteToken(MethodDesc m, Node n) => _tokSite.TryGetValue((m, n.Id), out int t) ? t : null;

    int? LiteralToken(Node n) => n.X is string s && _literalTokens.TryGetValue(s, out int t) ? t : null;

    readonly List<string> _tokDesc = [];
    string? _tokWhere;

    int NewToken(int typeIndex)
    {
        int id = _tokN + _tokType.Count;
        _tokType.Add(typeIndex);
        if (s_siteTrace) _tokDesc.Add(_tokWhere ?? "");
        (_tokByType![typeIndex] ??= []).Add(id);
        return id;
    }

    /// <summary>A token for every allocation site of the held bodies, in the bodies' order (so the numbering is the same in every
    /// build). False when there are more than the bound.</summary>
    bool RegisterTokens()
    {
        _tokN = _all!.Length;
        _tokType.Clear(); _tokSite.Clear(); _literalTokens.Clear(); _tokCones.Clear(); _tokTopCones.Clear(); _callTok.Clear();
        ClearClones();
        _tokByType = new List<int>?[_tokN];
        _allIndex ??= BuildAllIndex();
        int IndexOf(TypeDesc? t)
        {
            if (t == null) return -1;
            if (t.IsNullable) t = t.Instantiation[0];
            return _allIndex!.TryGetValue(t, out int x) ? x : -1;
        }
        int stringIndex = IndexOf(_all[0].Context.GetWellKnownType(WellKnownType.String));
        foreach (var m in Methods.Items)
        {
            if (HeldBody(m) is not { } body) continue;
            if (s_siteTrace) _tokWhere = m.ToString();
            foreach (var bl in body.Blocks)
                foreach (var n in bl.Code)
                {
                    int ti = -1;
                    switch (n.Op)
                    {
                        case Opc.NewArr: ti = IndexOf(n.Type); break;
                        case Opc.Box: ti = IndexOf(n.X as TypeDesc ?? n.Type); break;
                        case Opc.NewObj when n.X is MethodDesc ctor && _host.ConstructorTarget(ctor) == ctor: ti = IndexOf(ctor.OwningType); break;
                        // (and where the runtime wraps its own fresh string: Take<string>(AllocString(n)), inlined or not)
                        case Opc.Call when !s_noStringSites && stringIndex >= 0 && IsTakeOfNewString(n): ti = stringIndex; break;
                        case Opc.LdStr when n.X is string lit && stringIndex >= 0:
                            if (!_literalTokens.ContainsKey(lit)) _literalTokens[lit] = NewToken(stringIndex);
                            continue;
                    }
                    // (a call of a method whose result is a fresh allocation: a token of its own for each call, FreshInfo)
                    if (ti < 0 && !s_noFreshTokens && n.Kind == VK.Ref && (n.Op == Opc.Call && n.X is MethodDesc fcm0 && (CallKind)n.Sub == CallKind.Direct ? fcm0 : n.Op == Opc.NewObj && n.X is MethodDesc fctor && _host.ConstructorTarget(fctor) is { } ftgt && ftgt != fctor ? ftgt : null) is { } fcm && FreshInfo(fcm) is { } fr)
                    {
                        var ids = new List<int>();
                        foreach (var ft in fr.Types) if (IndexOf(ft) is var fi and >= 0) ids.Add(NewToken(fi));
                        if (ids.Count == fr.Types.Length && ids.Count > 0) { _callTok[(m, n.Id)] = [.. ids]; _freshCalls.Add((m, n, fcm)); }
                        continue;
                    }
                    if (ti < 0) continue;
                    _tokSite[(m, n.Id)] = NewToken(ti);
                }
        }
        // (every site counted before the cap is tested, so that the line past it names the real number)
        if (_tokType.Count > s_tokenMax) return false;
        // (the clones of the fresh calls whose results are isolated structures: CloneTokens.cs)
        if (!RegisterClones()) return false;
        return _tokType.Count <= s_tokenMax;
    }

    /// <summary>Rt.Take&lt;string&gt;(Rt.AllocString(n)): the runtime's fresh string (the only way a string is made from memory).</summary>
    internal static bool IsTakeOfNewString(Node n) =>
        n.Op == Opc.Call && n.X is MethodDesc { HasInstantiation: true } t && t.GetName() == "Take" && t.OwningType is MetadataType { } o && o.GetName() == "Rt" && o.GetNamespace() == "Il2Wasm.Runtime"
        && t.Instantiation[0].IsString && n.A.Length == 1;

    static readonly bool s_noFreshTokens = Environment.GetEnvironmentVariable("IL2WASM_NO_FRESH_TOKENS") == "1";
    static readonly bool s_freshTrace = Environment.GetEnvironmentVariable("IL2WASM_FRESH_TRACE") == "1";

    /// <summary>The tokens of a call node of a method that returns fresh allocations: one for each type it allocates.</summary>
    readonly Dictionary<(MethodDesc, int), int[]> _callTok = new();

    /// <summary>A method whose results include fresh allocations: the leaves of its Ret operands that are allocations (or calls of
    /// methods that are) nothing else can reach, and the types they allocate.</summary>
    sealed record FreshRet(HashSet<Node> Leaves, TypeDesc[] Types);

    readonly Dictionary<MethodDesc, FreshRet?> _fresh = new();
    readonly HashSet<MethodDesc> _freshBusy = new();
    readonly Dictionary<MethodDesc, Dictionary<Node, List<Node>>> _usersOf = new();
    readonly Dictionary<(MethodDesc, int), bool> _paramNoEscape = new();

    Dictionary<Node, List<Node>> UsersOf(MethodDesc m, Body body)
    {
        if (_usersOf.TryGetValue(m, out var u)) return u;
        u = new Dictionary<Node, List<Node>>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Phis.Concat(b.Code))
                foreach (var a in n.A)
                {
                    if (!u.TryGetValue(a, out var l)) u[a] = l = [];
                    l.Add(n);
                }
        return _usersOf[m] = u;
    }

    /// <summary>The value (an allocation, or a parameter) is used only as a container (fields and elements read and written, its
    /// length, addresses into it), compared, passed to calls that do the same with it (to a depth of three), and, when allowRet,
    /// returned (through phis): no reference to it is stored anywhere, so what the method returns of it is reachable by nothing else.</summary>
    bool OnlyBenign(MethodDesc m, Dictionary<Node, List<Node>> users, Node start, bool allowRet, int depth)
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
                    case Opc.StFld: if (u.A[0] != x || u.A.Length > 1 && u.A[1] == x) return false; break;
                    case Opc.StElem: if (u.A[0] != x || u.A.Skip(1).Contains(x)) return false; break;
                    case Opc.LdFld or Opc.LdElem or Opc.LdFldA or Opc.LdElemA or Opc.LdLen: if (u.A[0] != x || u.A.Skip(1).Contains(x)) return false; break;
                    case Opc.Cmp: break;
                    case Opc.Call when u.X is MethodDesc c && (CallKind)u.Sub == CallKind.Direct && depth > 0 && c != m:
                        for (int k = 0; k < u.A.Length; k++)
                            if (u.A[k] == x && !ParamNoEscape(c, k, depth - 1)) return false;
                        break;
                    default: return false;
                }
            }
        }
        return true;
    }

    /// <summary>The callee does not let the parameter's reference out (OnlyBenign, not returned).</summary>
    bool ParamNoEscape(MethodDesc c, int k, int depth)
    {
        if (_paramNoEscape.TryGetValue((c, k), out bool r)) return r;
        r = false;
        if (Covers(c) && HeldBody(c) is { } body && _freshBusy.Add(c))
        {
            try
            {
                var users = UsersOf(c, body);
                r = true;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op == Opc.Arg && (int)n.I == k && !OnlyBenign(c, users, n, false, depth)) { r = false; break; }
            }
            finally { _freshBusy.Remove(c); }
        }
        return _paramNoEscape[(c, k)] = r;
    }

    /// <summary>The allocations a method returns that nothing else can reach, or null: none (or not analyzed). Syntactic, from the
    /// held body, so it is made before the token solve: an allocation (new, newarr, box, the runtime's new string) or a call of such a
    /// method (one level: the outer call's token stands for it) that is a leaf of a Ret operand and passes OnlyBenign. IL2WASM_NO_FRESH_TOKENS=1: none.</summary>
    FreshRet? FreshInfo(MethodDesc m)
    {
        if (s_noFreshTokens) return null;
        if (_fresh.TryGetValue(m, out var known)) return known;
        if (!Covers(m) || HeldBody(m) is not { } body || !_freshBusy.Add(m)) return null;
        FreshRet? res = null;
        try
        {
            var users = UsersOf(m, body);
            var leaves = new HashSet<Node>();
            var types = new List<TypeDesc>();
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.Ret && n.A.Length > 0 && n.A[0].Kind == VK.Ref)
                        foreach (var leaf in OtherLeaves(n.A[0]))
                        {
                            TypeDesc[]? lt = null;
                            switch (leaf.Op)
                            {
                                case Opc.NewObj when leaf.X is MethodDesc ctor && _host.ConstructorTarget(ctor) == ctor: lt = [ctor.OwningType]; break;
                                case Opc.NewObj when leaf.X is MethodDesc c2 && _host.ConstructorTarget(c2) is { } t2 && t2 != c2 && FreshInfo(t2) is { } inner2: lt = inner2.Types; break;
                                case Opc.NewArr when leaf.Type != null: lt = [leaf.Type]; break;
                                case Opc.Box when (leaf.X as TypeDesc ?? leaf.Type) is { } bt: lt = [bt]; break;
                                case Opc.Call when IsTakeOfNewString(leaf): lt = [leaf.Type ?? ((MethodDesc)leaf.X!).Instantiation[0]]; break;
                                case Opc.Call when leaf.X is MethodDesc fc && (CallKind)leaf.Sub == CallKind.Direct && leaf.Kind == VK.Ref && FreshInfo(fc) is { } inner: lt = inner.Types; break;
                                // (a local that holds only fresh arrays, trimmed by Array.Resize: CloneTokens.RootSlot)
                                case Opc.VarLd when !s_noCloneTokens && leaf.Kind == VK.Ref && FreshSlotTypes(m, body, (int)leaf.I, users) is { } slt: lt = slt; break;
                            }
                            if (lt == null || !OnlyBenign(m, users, leaf, true, 3)) continue;
                            leaves.Add(leaf);
                            foreach (var t in lt) if (!types.Contains(t)) types.Add(t);
                        }
            if (leaves.Count > 0) res = new FreshRet(leaves, [.. types]);
        }
        finally { _freshBusy.Remove(m); }
        if (s_freshTrace && res != null) Console.Error.WriteLine("fresh: " + m + " returns " + res.Leaves.Count + " fresh (" + string.Join(",", res.Types.Select(t => t.ToString())) + ")");
        return _fresh[m] = res;
    }

    /// <summary>The tokens of this call node (a direct call of a method with fresh results), or null.</summary>
    int[]? CallTokens(MethodDesc caller, Node call) => _tokMode && _callTok.TryGetValue((caller, call.Id), out var t) ? t : null;

    static readonly bool s_noStringSites = Environment.GetEnvironmentVariable("IL2WASM_NO_STRING_SITES") == "1";

    /// <summary>string.FastAllocateString(int): the one function the library's strings come from (Rt.AllocString, then Take): its
    /// result is a new string at each call. IL2WASM_NO_STRING_SITES=1: the result is Top, as before (every string token).</summary>
    internal static bool IsFastAllocateString(MethodDesc? m) =>
        m != null && m.GetName() == "FastAllocateString" && m.OwningType.IsString && m.Signature.IsStatic;

    Dictionary<TypeDesc, int> BuildAllIndex()
    {
        var d = new Dictionary<TypeDesc, int>();
        for (int i = 0; i < _all!.Length; i++) d[_all[i]] = i;
        return d;
    }

    /// <summary>The solve again with site tokens (after the ordinary one, in a threaded build; ThreadEscape reads it).</summary>
    internal void SolveSiteTokens(IReadOnlyCollection<MethodDesc> externalRoots)
    {
        SiteTokensSolved = false;
        if (s_noSiteTokens || !Threaded && !SiteGroupsRequested || !TypeSetsSolved || s_noTypeSets) return;
        var clock = Stopwatch.StartNew();
        long allocated0 = s_siteTrace ? GC.GetTotalAllocatedBytes() : 0;
        EnsureIndex();
        if (!RegisterTokens())
        {
            // (in every build, not only under the trace: past the cap every thread answer falls back to the types, a loss of
            // precision the program would otherwise not see; backlog 20261206-024743)
            // (once per process: the rounds of one compile would repeat it)
            if (System.Threading.Interlocked.Exchange(ref s_capReported, 1) == 0)
                Console.Error.WriteLine($"site tokens: {_tokType.Count} sites over the cap {s_tokenMax}: thread answers by type");
            _tokStore = null; _tokByType = null; _tokType.Clear(); _tokSite.Clear(); _literalTokens.Clear();
            return;
        }
        var normalTime = TypeSetsTime;
        int evaluations = 0;
        for (int pass = 0; ; pass++)
        {
            var store = new TsStore();
            SwapStore(store);
            _tokMode = true;
            TrackClones();
            try { SolveTypeSetsOnce(externalRoots); }
            finally { _tokMode = false; }
            SwapStore(store);
            _tokStore = store;
            evaluations += TypeSetsTime.Evaluations;
            // (a clone whose roots reach what the solve reads by type is turned off, and the solve runs again: CloneTokens.AuditClones)
            SiteTokensSolved = true;
            bool again = pass < 3 && AuditClones();
            SiteTokensSolved = false;
            if (!again) break;
            if (s_siteTrace) Console.Error.WriteLine($"site tokens: clones turned off, solving again ({clock.ElapsedMilliseconds} ms so far)");
        }
        TypeSetsTime = TypeSetsTime with { Evaluations = evaluations };
        SiteTokenTime = (clock.ElapsedMilliseconds, _tokType.Count, TypeSetsTime.Evaluations, TypeSetsTime.TopVars);
        TypeSetsTime = normalTime;
        SiteTokensSolved = true;
        if (s_cloneTrace) foreach (var line in CloneReport()) Console.Error.WriteLine("clones: " + line);
        if (s_cloneReadTrace != null)
            foreach (var m in Methods.Items)
                if (m.ToString()!.Contains(s_cloneReadTrace) && HeldBody(m) is { } tb)
                    foreach (var b in tb.Blocks) foreach (var n in b.Code)
                        if (n.Kind == VK.Ref && TryTokensOfNode(m, n.Id, out var ts))
                            Console.Error.WriteLine($"clones: node {n.Id} {n.Op} {n.X} in {m}: {(ts is { } tss ? tss.Count + " " + string.Join(",", tss.Items.ToArray().Take(6).Select(t => t + "(" + TokenName(t) + ")")) : "Top")}");
        if (s_siteTrace) Console.Error.WriteLine($"site tokens: {_tokType.Count} allocation sites ({_literalTokens.Count} literals) over {_tokN} types, {SiteTokenTime.Ms} ms, {SiteTokenTime.Evaluations} evaluations, {SiteTokenTime.TopVars} unknown variables (the type sets: {normalTime.Ms} ms, {normalTime.Evaluations} evaluations, {normalTime.TopVars} unknown), {(GC.GetTotalAllocatedBytes() - allocated0) >> 20} MB allocated");
    }

    // ---- what ThreadEscape asks

    /// <summary>The type a token (or constructed type's index) stands for.</summary>
    internal TypeDesc TokenType(int id) => TypeOfId(id);

    /// <summary>A token for a trace: the type, and where it is allocated.</summary>
    internal string TokenName(int id) => id < _tokN ? "unknown " + _all![id] : _tokType.Count > id - _tokN && _tokDesc.Count > id - _tokN ? (_literalIds.Contains(id) ? "literal " : "") + _all![_tokType[id - _tokN]] + " at " + _tokDesc[id - _tokN] : "?";

    /// <summary>The number of ids (the constructed types' own and the sites').</summary>
    internal int TokenIdCount => _tokN + _tokType.Count;

    /// <summary>The number of the constructed types' own ids (the sites' follow).</summary>
    internal int TokenTypeCount => _tokN;

    /// <summary>The index of the constructed type an id stands for (its own, or its site's).</summary>
    internal int TokenTypeIndex(int id) => id < _tokN ? id : _tokType[id - _tokN];

    /// <summary>Is the id a site's token (not a constructed type's own)?</summary>
    internal bool IsSiteToken(int id) => id >= _tokN;

    /// <summary>Every id (a type's own and its sites') of the types a static type admits.</summary>
    internal int[] TokenCone(TypeDesc t)
    {
        if (_tokByType == null) return [];
        var cone = ConeOf(t);
        if (_tokTopCones.TryGetValue(t, out var known)) return known;
        var all = new List<int>(cone);
        foreach (int i in cone) if (_tokByType[i] is { } l) foreach (int x in l) if (!_tracked.Contains(x)) all.Add(x);
        all.Sort();
        return _tokTopCones[t] = [.. all];
    }

    /// <summary>The ids of one constructed type: its own and its sites'.</summary>
    internal IEnumerable<int> TokensOfType(int typeIndex)
    {
        yield return typeIndex;
        if (_tokByType?[typeIndex] is { } l) foreach (int t in l) yield return t;
    }

    internal int TypeIndexOf(TypeDesc t)
    {
        _allIndex ??= BuildAllIndex();
        return _allIndex.TryGetValue(t, out int x) ? x : -1;
    }

    /// <summary>The ids a node's value can hold in its method, once the token solve is done. False: no information (not solved,
    /// not a value the solve keeps); set null: unknown (read as the static type's cone).</summary>
    internal bool TryTokensOfNode(MethodDesc m, int id, out IdSet? set)
    {
        set = null;
        if (!SiteTokensSolved || _tokStore is not { } st || !st.MethodTypes.TryGetValue(m, out var mt) || id < 0 || id >= mt.Dense.Length || mt.Dense[id] == 0) return false;
        set = mt.Types[mt.Dense[id] - 1];
        return true;
    }

    /// <summary>What a field (a static) holds, as ids; null: unknown.</summary>
    internal IdSet? TokFieldHolds(FieldDesc f)
    {
        if (!SiteTokensSolved) return null;
        using var _ = new TokScope(this);
        return HoldsSet(FKey(f));
    }

    /// <summary>What the elements of arrays of this element type hold (the exact arrays' own key and the wider views of it).</summary>
    internal IdSet? TokElementsHoldExact(TypeDesc e)
    {
        if (!SiteTokensSolved) return null;
        using var _ = new TokScope(this);
        return ElementsHoldExactSet(e);
    }

    /// <summary>What the elements of any array of this element type may hold (every view of the key).</summary>
    internal IdSet? TokElementsHold(TypeDesc e)
    {
        if (!SiteTokensSolved) return null;
        using var _ = new TokScope(this);
        return HoldsSet(MemKey.Elem(e));
    }

    /// <summary>The site tokens of a type's definition (every constructed instance of it), for the report.</summary>
    internal (int Total, int[] Ids) SiteTokensOfDefinition(TypeDesc def)
    {
        var ids = new List<int>();
        if (_tokByType != null)
            for (int i = 0; i < _all!.Length; i++)
                if (_all[i].GetTypeDefinition() == def.GetTypeDefinition() && _tokByType[i] is { } l) ids.AddRange(l);
        return (ids.Count, [.. ids]);
    }
}
