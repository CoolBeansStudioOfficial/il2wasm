#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>The per-method OSSA plan (docs/MEMORY-IR.md 1.2, 2.1, 4.3, 4.6, 4.7, 7): every counted value is Owned
/// (it holds one count, consumed exactly once on every path: moved into a consuming use, or released) or Guaranteed
/// (it holds none; its root lives over its uses) or Trivial (null, a literal). It replaces Ownership.Insert and keeps
/// Ownership's analysis (the split edges, the derived addresses, liveness with the handlers as successors and a
/// finally's end followed by its leave targets), with these differences:
/// - parameters follow the entry's convention (Signatures): a Lend parameter is Guaranteed(Arg), with no retain on
///   entry and no release (4.2); a HandOver one is Owned with no retain on entry (the caller's count moved in); a
///   method outside the solution keeps the naive retain on entry, as its callers may be generated code;
/// - counted loads, phis and borrowed-return results are Guaranteed where Borrows says so; a Guaranteed value's uses
///   are uses of its root (its Val root lives to them);
/// - at a direct call the call rule (4.3) and the variant chosen (4.4) decide each argument: HandOver (a move, Moves
///   bit), KeepAlive (lowering's retain at the push) or Lend (a release after the call at the last use);
/// - an address carried round a loop by a phi keeps its objects (7.3's one fix);
/// - a returned span or byref over an object only this function holds hands that object to its caller (7.4):
///   Rt.ReturnKeepers.Hold before the return, Rt.ReturnKeepers.Take after the call, an Owned base of the result; where the keeper
///   protocol does not reach (a callee outside the solution, the stub CoreLib), the naive keep stays (a leak, counted);
/// - GC.KeepAlive's argument is held by a count of this frame to the call (a borrow with a root that may be written
///   flips to Owned).
/// The body may come in unplanned or planned (Canon re-plans a spliced body): the count nodes and Moves bits of an
/// earlier plan are taken out first. The result depends only on the body and the solution (sorted ids, list order).</summary>
public static class Plan
{
    /// <summary>IL2WASM_NO_RETURN_KEEP=1: no keeper protocol (the naive keep: a returned span's base only this function
    /// held is never let go).</summary>
    static readonly bool s_noKeeper = Environment.GetEnvironmentVariable("IL2WASM_NO_RETURN_KEEP") == "1";

    /// <summary>The nodes a plan inserted besides Retain/Release (the keeper calls), taken out when a body is planned
    /// again.</summary>
    static readonly ConditionalWeakTable<Node, object> s_inserted = new();

    /// <summary>Per body: the values the plan leaves holding a count at a return on purpose (the naive keep where the
    /// keeper protocol does not reach), for the verifier.</summary>
    internal static readonly ConditionalWeakTable<Body, HashSet<Node>> KnownKeeps = new();

    /// <summary>Counters for the report (all plans of the process).</summary>
    public static int Keepers, MovedKeepers, MissedKeepers, Takes, Flips, ArmFlips, Plans;

    /// <summary>IL2WASM_PLAN_STATS=1: the counters, and each method whose returned address keeps a base the protocol
    /// does not reach, on stderr when the process exits.</summary>
    static readonly bool s_stats = Environment.GetEnvironmentVariable("IL2WASM_PLAN_STATS") == "1";
    static readonly SortedSet<string> s_missed = new(StringComparer.Ordinal);
    /// <summary>IL2WASM_PLAN_TAKES=1: the targets of the calls a take follows, with their static counts, at exit.</summary>
    static readonly bool s_takeDump = Environment.GetEnvironmentVariable("IL2WASM_PLAN_TAKES") == "1";
    static readonly Dictionary<string, int> s_takeCallees = new(StringComparer.Ordinal);

    static Plan()
    {
        if (s_stats)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Console.Error.WriteLine($"plan: {Plans} plans, {Keepers} keepers held ({MovedKeepers} moved), {Takes} takes, {Moves.Found} slot takes ({Moves.Rewrites} windows made), {MissedKeepers} keeps not handed on, {Flips} flips ({ArmFlips} arm counts), {InitStores.Found} init stores ({InitStores.Skipped} bodies past the budget), {FrameObjects.Found} frame objects, {Verify.Checked} verified");
                foreach (var m in s_missed) Console.Error.WriteLine("plan: keep not handed on: " + m);
                if (s_takeDump) foreach (var (k, c) in s_takeCallees.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)) Console.Error.WriteLine($"plan: take after {k}: {c}");
            };
    }

    /// <summary>Plans one body for one entry: inserts the Retain and Release nodes and Node.Moves bits into the body,
    /// and fills the plan's tables (Own from Borrows.Analyze, Args from Signatures.CallRule, Callees from
    /// Signatures.ChooseVariant, Stores, Loads, Counts, Accesses, Allocs, Categories).</summary>
    public static MethodPlan Build(PlanContext ctx)
    {
        Strip(ctx.Body);
        long t0 = s_slow > 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var plan = new Planner(ctx).Run();
        if (s_slow > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds is var ms && ms >= s_slow)
            Console.Error.WriteLine($"plan: {ms:F0} ms for {ctx.Method} ({ctx.Body.Blocks.Count} blocks, {ctx.Body.ValueCount} values)");
        System.Threading.Interlocked.Increment(ref Plans);
        Built?.Invoke(ctx, plan);
        if (s_dump != null && ctx.Method.ToString()!.Contains(s_dump)) Console.Error.WriteLine("plan of " + ctx.Method + " (" + ctx.Entry + "):" + Environment.NewLine + ctx.Body.Dump());
        return plan;
    }

    /// <summary>Called with each plan Build makes, with its context (the tests read the variants chosen through it).</summary>
    public static Action<PlanContext, MethodPlan>? Built;

    /// <summary>IL2WASM_PLAN_SLOW=ms: each plan that takes at least that long, on stderr.</summary>
    static readonly int s_slow = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_PLAN_SLOW"), out int ms) ? ms : 0;

    static readonly bool s_noLoopPhiRoot = Environment.GetEnvironmentVariable("IL2WASM_NO_LOOP_PHI_ROOT") == "1";
    static readonly bool s_noDeadVars = Environment.GetEnvironmentVariable("IL2WASM_NO_DEAD_VARS") == "1";
    static readonly bool s_noPersistentPhis = Environment.GetEnvironmentVariable("IL2WASM_NO_PERSISTENT_PHIS") == "1";
    static readonly bool s_noReturnThis = Environment.GetEnvironmentVariable("IL2WASM_NO_RETURN_THIS_THROUGH_CALLS") == "1";
    static readonly bool s_loopPhiRootBreak = Environment.GetEnvironmentVariable("IL2WASM_LOOP_PHI_ROOT_BREAK") == "1";

    /// <summary>IL2WASM_PLAN_DUMP=text: the planned body of each method whose name contains it, on stderr.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2WASM_PLAN_DUMP") is { Length: > 0 } d ? d : null;

    /// <summary>Takes an earlier plan out of a body: its Retain and Release nodes, its keeper calls, its Moves bits.</summary>
    static void Strip(Body body)
    {
        foreach (var b in body.Blocks)
        {
            b.Code.RemoveAll(n => n.Op is Opc.Retain or Opc.Release || s_inserted.TryGetValue(n, out _));
            foreach (var n in b.Phis) n.Moves = 0;
            foreach (var n in b.Code) n.Moves = 0;
        }
    }

    internal static void MarkInserted(Node n) => s_inserted.AddOrUpdate(n, true);
    internal static bool IsInserted(Node n) => s_inserted.TryGetValue(n, out _);

    // ------------------------------------------------------------------ shared with Verify

    /// <summary>A value that holds counts: a reference, or a struct with references in it.</summary>
    internal static bool IsRef(Node n) => Ownership.IsRef(n);

    /// <summary>Null, a literal string, a constant: holds no count and needs none (strings are immortal literals).</summary>
    internal static bool IsTrivial(Node n) => n.Op is Opc.LdNull or Opc.LdStr || n.Op == Opc.Const && n.Kind == VK.Ref;

    /// <summary>The operations whose result lowering can leave uncounted (a Guaranteed borrow): the counted loads, a
    /// phi, a call's result in its borrowed-return entry, and a parameter.</summary>
    internal static bool CanBorrow(Node n) => n.Op is Opc.LdFld or Opc.LdElem or Opc.LdSFld or Opc.LdInd or Opc.VarLd or Opc.Phi or Opc.Arg or Opc.Call;

    /// <summary>The parameter a call operand is passed to (this is 0; a constructor's operand k is parameter k+1).</summary>
    internal static int ParamOf(Node call, int k) => Signatures.ParamOf(call, k);

    /// <summary>A call site where a variant other than the entry may be chosen (S1: direct calls and constructors).</summary>
    internal static bool DirectSite(Node n) => n.X is MethodDesc m && (n.Op == Opc.Call && n.Sub == (byte)CallKind.Direct || n.Op == Opc.NewObj && m.OwningType is not ArrayType);

    /// <summary>The variant takes parameter p owned (HandOver at the caller).</summary>
    internal static bool Owns(Variant v, int p) => Signatures.Owns(v, p);

    /// <summary>The convention of entry v of m (Signatures.ConventionOf's parameters, by the same rule without reading the
    /// demand: the entry lends everything; an owned entry is HandOver at its mask; a borrowed-return entry lends
    /// everything); null for a method outside the solution (the naive convention:
    /// the callee retains each parameter on entry).</summary>
    internal static ParamConv[]? ConventionOf(ProgramSolution sol, MethodDesc m, Variant v)
    {
        if (!sol.Covers(m)) return null;
        int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        var c = new ParamConv[n];
        if (v.Kind == VariantKind.Owned) { for (int i = 0; i < n; i++) if (Owns(v, i)) c[i] = ParamConv.HandOver; return c; }
        // (the entry: every parameter Lend, Signatures.Of's convention; a HandOver here would need every caller,
        // generated ones included, to hand its count over. Not asked of Signatures.Of, which reads the solved facts:
        // their first use solves the whole program's Mods)
        return c;
    }

    /// <summary>A method's result is an address into memory (a byref, or a byref-like struct such as a span).</summary>
    internal static bool ReturnsAddress(MethodDesc m)
    {
        var r = m.Signature.ReturnType;
        return r is ByRefType || r is DefType { IsByRefLike: true, IsValueType: true };
    }

    /// <summary>The runtime's keeper calls (null without them: the stub CoreLib).</summary>
    internal static (MethodDesc Hold, MethodDesc Take)? KeeperCalls(TypeSystemContext c)
    {
        if (s_noKeeper || !Pipeline.Planned) return null;
        lock (s_keeperCalls)
        {
            if (s_keeperCalls.TryGetValue(c, out var k)) return k;
            (MethodDesc, MethodDesc)? r = null;
            if (c.SystemModule.GetType("Il2Wasm.Runtime"u8, "Rt"u8, throwIfNotFound: false) is MetadataType rt && rt.GetNestedType("ReturnKeepers"u8) is MetadataType rk)
            {
                var hold = rk.GetMethods().FirstOrDefault(x => x.GetName() == "Hold");
                var take = rk.GetMethods().FirstOrDefault(x => x.GetName() == "Take");
                if (hold != null && take != null) r = (hold, take);
            }
            s_keeperCalls.Add(c, r);
            return r;
        }
    }
    static readonly Dictionary<TypeSystemContext, (MethodDesc, MethodDesc)?> s_keeperCalls = new();

    /// <summary>IL2WASM_NO_KEEP_MOVE=1: a hold always counts the object again and the function's own count of it goes
    /// after (3 count operations a keeper, against 1 with the move).</summary>
    static readonly bool s_noKeepMove = Environment.GetEnvironmentVariable("IL2WASM_NO_KEEP_MOVE") == "1";

    /// <summary>Rt.ReturnKeepers.HoldFrom (null without it, or with IL2WASM_NO_KEEP_MOVE=1).</summary>
    internal static MethodDesc? HoldFromCall(TypeSystemContext c)
    {
        if (s_noKeepMove || KeeperCalls(c) is not { } kc) return null;
        lock (s_holdFrom)
        {
            if (s_holdFrom.TryGetValue(c, out var r)) return r;
            r = ((MetadataType)kc.Hold.OwningType).GetMethods().FirstOrDefault(x => x.GetName() == "HoldFrom");
            s_holdFrom.Add(c, r);
            return r;
        }
    }
    static readonly Dictionary<TypeSystemContext, MethodDesc?> s_holdFrom = new();

    /// <summary>The method may hand its caller a keeper (7.4): it is in the solution, returns an address, and either makes
    /// an object (a type that can be on the heap: a byref-like struct cannot), calls what it cannot see (calli, a
    /// delegate), calls something whose result is counted (Unsafe's forwarding casts aside), or calls a target that
    /// may itself hand it a keeper (the only ways an object only it holds comes to be). The callee hands a keeper only
    /// where this holds, and every caller of such a target takes after the call. A least fixed point over the calls
    /// (a recursion in progress counts as no keeper), memoized per solution.</summary>
    internal static bool MayKeep(ProgramSolution sol, MethodDesc m) => MayKeep(sol, m, Variant.Entry);

    /// <summary>MayKeep for one entry of m: an owned entry by the rule above; any other entry (its parameters lent)
    /// of a method with owned variants by its body alone (the owned variants' parameters are what makes the rule
    /// say yes for those).</summary>
    internal static bool MayKeep(ProgramSolution sol, MethodDesc m, Variant v)
    {
        if (!ReturnsAddress(m) || sol.Summary(m) is null) return false;
        // (a function that holds its out parameters' addresses holds its returned ones too: the caller's takes then match its holds one for one)
        if (OutKeeps(sol, m).Length > 0) return true;
        var memo = KeeperLock(sol);
        lock (memo)
        {
            if (!MayKeep(sol, m, memo)) return false;
            if (v.Kind == VariantKind.Owned || s_noKeepBody || !Signatures.VariantsOf(sol, m).Any(x => x.Kind == VariantKind.Owned)) return true;
            var lend = s_mayKeepLend.GetValue(memo, _ => new Dictionary<MethodDesc, bool>());
            if (lend.TryGetValue(m, out bool r)) return r;
            r = sol.BodyOf(m) is not { } body || BodyMayKeep(sol, body, memo);
            return lend[m] = r;
        }
    }

    static readonly ConditionalWeakTable<ProgramSolution, Dictionary<MethodDesc, bool>> s_mayKeep = new();

    /// <summary>The one lock of a solution's keeper analyses (MayKeep, OutKeeps, ReloadPath), which call each other:
    /// a lock of each, taken in either order, could deadlock two planner threads.</summary>
    static Dictionary<MethodDesc, bool> KeeperLock(ProgramSolution sol)
    {
        lock (s_mayKeep) { if (!s_mayKeep.TryGetValue(sol, out var memo)) s_mayKeep.Add(sol, memo = new()); return memo; }
    }
    static readonly ConditionalWeakTable<Dictionary<MethodDesc, bool>, Dictionary<MethodDesc, bool>> s_mayKeepLend = new();

    static bool MayKeep(ProgramSolution sol, MethodDesc m, Dictionary<MethodDesc, bool> memo)
    {
        if (memo.TryGetValue(m, out bool r)) return r;
        if (!ReturnsAddress(m) || sol.Summary(m) is not { } s) return memo[m] = false;
        if (OutKeeps(sol, m).Length > 0) return memo[m] = true;
        memo[m] = false;
        // (or it has an owned variant: a parameter handed over is the function's alone, and a span over it needs a keeper)
        r = s.CallsUnknown || s.ReturnsRead && ReloadPath(sol, m) == null || s.Constructs.Any(t => t is not DefType { IsByRefLike: true })
            || Signatures.VariantsOf(sol, m).Any(v => v.Kind == VariantKind.Owned)
            || s.Calls.Concat(s.Intrinsics).Any(c => CountedResult(c) || ReturnsAddress(c) && (MayKeep(sol, c, memo) || ReloadPath(sol, c) != null))
            || s.Slots.Any(c => CountedResult(c) || ReturnsAddress(c) && sol.Targets(c).Any(t => MayKeep(sol, t, memo)));
        // (and its body: some return's address may point into an object only it holds. Without it every caller takes
        // after every call of a function returning a span: 5,648 takes ran in a BigInteger and string program, and
        // none found a hold. An owned variant's parameters are the function's own: the clause above keeps those)
        if (r && !s_noKeepBody && !Signatures.VariantsOf(sol, m).Any(v => v.Kind == VariantKind.Owned) && sol.BodyOf(m) is { } body)
            r = BodyMayKeep(sol, body, memo);
        return memo[m] = r;
    }

    /// <summary>IL2WASM_NO_KEEP_BODY=1: MayKeep from the summary alone.</summary>
    static readonly bool s_noKeepBody = Environment.GetEnvironmentVariable("IL2WASM_NO_KEEP_BODY") == "1";

    /// <summary>Some return of the body gives an address whose objects may include one only this function holds: a
    /// superset of the planner's KeepCase over Keep (an address's bases, a borrow's root), read off the import. An object
    /// is held elsewhere when it is a parameter (lent; an owned variant is decided before), a static's, or a variable's;
    /// a field or element load is followed to the object it is read from (its borrow's root may be that object);
    /// anything made or returned by a call may be the function's alone; a variable's address, a pointer phi and an
    /// address a call returns (with its keeper, when its target may keep) are followed.</summary>
    static bool BodyMayKeep(ProgramSolution sol, Body body, Dictionary<MethodDesc, bool> memo)
    {
        var seen = new HashSet<Node>();
        bool reload = ReloadPath(sol, body.Method) != null;
        bool Replaceable(ProgramSolution sol, Node x) => !reload && Plan.Replaceable(sol, x);
        Dictionary<long, List<Node>>? varStores = null;
        bool Keeps(Node x)
        {
            if (!seen.Add(x)) return false;
            if (x.Kind == VK.Ref || x.Kind == VK.Struct && IsRef(x) && !Ownership.ByRefLike(x))
            {
                if (IsTrivial(x)) return false;
                switch (x.Op)
                {
                    case Opc.Arg or Opc.VarLd: return false;
                    case Opc.LdSFld: return Replaceable(sol, x);
                    case Opc.LdFld or Opc.LdElem or Opc.LdInd: return Replaceable(sol, x) || x.A.Length > 0 && Keeps(x.A[0]);
                    case Opc.CastClass or Opc.IsInst: return x.A.Length > 0 && Keeps(x.A[0]);
                    case Opc.Phi: return x.A.Any(Keeps);
                    case Opc.Call when IsForwardingAs(x) || x.X is MethodDesc um && um.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && x.A.Length == 1:
                        return Keeps(x.A[0]);
                    default: return true;
                }
            }
            if (x.Op == Opc.Phi) return x.A.Any(Keeps);
            if (x.Op is Opc.VarLd or Opc.LocA)
            {
                if (varStores == null)
                {
                    varStores = new();
                    foreach (var b in body.Blocks)
                        foreach (var n in b.Code)
                        {
                            if (n.Op == Opc.VarSt && n.A.Length > 0)
                            {
                                if (!varStores.TryGetValue(n.I, out var l)) varStores[n.I] = l = [];
                                l.Add(n.A[0]);
                            }
                            // (what is written into a byref-like local through its address: a ref struct's fields filled one by
                            // one, a constructor or a method called on it, as the planner's bases follow them)
                            foreach (var (slot, operand) in Ownership.ByRefLikeLocalWrites(body, n))
                            {
                                if (!varStores.TryGetValue(slot, out var l)) varStores[slot] = l = [];
                                l.Add(operand);
                            }
                        }
                }
                return varStores.TryGetValue(x.I, out var vs) && vs.Any(Keeps);
            }
            bool r = false;
            if (Ownership.Derives(x)) foreach (var a in x.A) r |= Keeps(a);
            if (r) return true;
            if (x.Op == Opc.CallI) return true;
            if (x.Op == Opc.Call && x.X is MethodDesc c && (x.Kind == VK.Ptr || x.Kind == VK.Struct))
            {
                if (c.OwningType.IsDelegate && c.GetName() == "Invoke") return true;
                // (a target that leaves its replaceable object to its caller: this function's reload of it, which a
                // return holds unless this function leaves it to its own callers too)
                if (x.Sub == (byte)CallKind.Direct) return ReturnsAddress(c) && (MayKeep(sol, c, memo) || !reload && ReloadPath(sol, c) != null);
                var ts = sol.CallTargets(x);
                return ts.Count == 0 || ts.Any(t => MayKeep(sol, t, memo));
            }
            return false;
        }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Ret && n.A.Length == 1 && n.A[0].Kind is VK.Ptr or VK.Struct && Keeps(n.A[0])) return true;
        return false;
    }

    /// <summary>IL2WASM_NO_REPLACEABLE_KEEP=1: a returned address into an object read from a field, an element or a static
    /// gets no keeper (the caller keeps only the holder, which may replace the object while the address lives).</summary>
    static readonly bool s_noReplaceableKeep = Environment.GetEnvironmentVariable("IL2WASM_NO_REPLACEABLE_KEEP") == "1";

    /// <summary>A reference read from a place its holder may write again (7.4): a field that is not init-only (or one
    /// of an object read so itself), an array element, a byref's target, a static that is not Persistent. An address
    /// into such an object, returned, outlives the holder's hold on it: `CollectionsMarshal.AsSpan(list)` points into
    /// `list._items`, which the list's growth replaces and lets go while the span is still used. Under .NET the span
    /// keeps the old array; here the returning function holds a keeper of it, as for an object only it holds.</summary>
    internal static bool Replaceable(ProgramSolution sol, Node x, int depth = 0)
    {
        if (s_noReplaceableKeep || depth > 8 || IsTrivial(x)) return false;
        switch (x.Op)
        {
            case Opc.LdFld when x.X is FieldDesc f:
                if (!ProgramBorrows.Of(sol).InitOnly(MemKey.Field(f))) return true;
                return x.A.Length > 0 && x.A[0].Kind == VK.Ref && Replaceable(sol, x.A[0], depth + 1);
            case Opc.LdSFld when x.X is FieldDesc sf: return !sol.Persistent(sf);
            case Opc.LdElem or Opc.LdInd: return true;
            case Opc.CastClass or Opc.IsInst: return x.A.Length > 0 && Replaceable(sol, x.A[0], depth + 1);
            case Opc.Call when IsForwardingAs(x): return Replaceable(sol, x.A[0], depth + 1);
            default: return false;
        }
    }

    /// <summary>Replaceable from the body alone (MethodSummary.ReturnsRead): some return's address points into an object
    /// read from a field that is not declared initonly, an element, a byref or a static that is not initonly, through
    /// derived addresses, phis and byref-like locals. Calls are not followed (MayKeep follows them).</summary>
    internal static bool ReturnsReadAddress(Body body)
    {
        if (s_noReplaceableKeep || !ReturnsAddress(body.Method)) return false;
        var seen = new HashSet<Node>();
        Dictionary<long, List<Node>>? varStores = null;
        bool Read(Node x, int depth)
        {
            if (depth > 64 || !seen.Add(x)) return false;
            if (x.Kind == VK.Ref)
                return x.Op switch
                {
                    Opc.LdFld => x.X is not FieldDesc { IsInitOnly: true, OwningType.IsValueType: false } || x.A.Length > 0 && x.A[0].Kind == VK.Ref && Read(x.A[0], depth + 1),
                    Opc.LdSFld => x.X is not FieldDesc { IsInitOnly: true, IsThreadStatic: false },
                    Opc.LdElem or Opc.LdInd => true,
                    Opc.CastClass or Opc.IsInst or Opc.Phi => x.A.Any(a => Read(a, depth + 1)),
                    Opc.Call when IsForwardingAs(x) => Read(x.A[0], depth + 1),
                    _ => false,
                };
            if (x.Op == Opc.Phi) return x.A.Any(a => Read(a, depth + 1));
            if (x.Op is Opc.VarLd or Opc.LocA)
            {
                if (varStores == null)
                {
                    varStores = new();
                    foreach (var b in body.Blocks)
                        foreach (var n in b.Code)
                        {
                            if (n.Op == Opc.VarSt && n.A.Length > 0) { if (!varStores.TryGetValue(n.I, out var l)) varStores[n.I] = l = []; l.Add(n.A[0]); }
                            foreach (var (slot, operand) in Ownership.ByRefLikeLocalWrites(body, n)) { if (!varStores.TryGetValue(slot, out var l)) varStores[slot] = l = []; l.Add(operand); }
                        }
                }
                return varStores.TryGetValue(x.I, out var vs) && vs.Any(a => Read(a, depth + 1));
            }
            return Ownership.Derives(x) && x.A.Any(a => Read(a, depth + 1));
        }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Ret && n.A.Length == 1 && n.A[0].Kind is VK.Ptr or VK.Struct && Read(n.A[0], 0)) return true;
        return false;
    }

    /// <summary>A write of an address into what an out parameter points to (MethodSummary.OutWrites): of parameter Param,
    /// an address read off the body alone as Replaceable (Direct), or one a call returned (Callee, CalleeParam -1), or the
    /// parameter's address passed on to Callee's parameter CalleeParam.</summary>
    internal readonly record struct OutWrite(int Param, bool Direct, MethodDesc? Callee, int CalleeParam);

    /// <summary>An out parameter: a byref to a byref-like struct (`out Span&lt;T&gt;`, `ref View`, a ref struct's `this`).</summary>
    internal static bool OutParam(TypeDesc? t) => t is ByRefType { ParameterType: DefType { IsByRefLike: true, IsValueType: true } };

    /// <summary>The parameter a pointer is (through field addresses inside it), or -1.</summary>
    static int ArgRootOf(Node p)
    {
        for (int guard = 0; guard < 8 && p.Op == Opc.LdFldA && p.A.Length == 1; guard++) p = p.A[0];
        return p.Op == Opc.Arg ? (int)p.I : -1;
    }

    /// <summary>The type of parameter k of callee c (this = 0), or null.</summary>
    static TypeDesc? ParamType(MethodDesc c, int k)
    {
        if (!c.Signature.IsStatic) { if (k == 0) return c.OwningType.IsValueType ? c.OwningType.MakeByRefType() : c.OwningType; k--; }
        return k >= 0 && k < c.Signature.Length ? c.Signature[k] : null;
    }

    /// <summary>The out parameters' writes of a body (null: none). An address written into what an out parameter points
    /// to outlives the call as a returned one does (7.4): the callee holds a keeper of each address there at its return,
    /// the caller takes them (OutKeeps).</summary>
    internal static List<OutWrite>? OutWritesOf(Body body)
    {
        if (s_noReplaceableKeep) return null;
        var outs = new HashSet<int>();
        foreach (var a in body.Args) if (OutParam(a.Type)) outs.Add((int)a.I);
        if (outs.Count == 0) return null;
        var r = new List<OutWrite>();
        Dictionary<long, List<Node>>? varStores = null;
        // (what an address value is made from: a replaceable read, or the address-returning calls it comes from)
        void Sources(Node v, int param)
        {
            var seen = new HashSet<Node>();
            bool direct = false;
            var callees = new List<MethodDesc>();
            void Walk(Node x, int depth)
            {
                if (direct || depth > 64 || !seen.Add(x)) return;
                if (x.Kind == VK.Ref)
                {
                    switch (x.Op)
                    {
                        case Opc.LdFld: if (x.X is not FieldDesc { IsInitOnly: true, OwningType.IsValueType: false }) direct = true; else if (x.A.Length > 0 && x.A[0].Kind == VK.Ref) Walk(x.A[0], depth + 1); break;
                        case Opc.LdSFld: if (x.X is not FieldDesc { IsInitOnly: true, IsThreadStatic: false }) direct = true; break;
                        case Opc.LdElem or Opc.LdInd: direct = true; break;
                        case Opc.CastClass or Opc.IsInst or Opc.Phi: foreach (var a in x.A) Walk(a, depth + 1); break;
                        case Opc.Call when IsForwardingAs(x): Walk(x.A[0], depth + 1); break;
                    }
                    return;
                }
                if (x.Op == Opc.Phi) { foreach (var a in x.A) Walk(a, depth + 1); return; }
                if (x.Op is Opc.VarLd or Opc.LocA)
                {
                    if (varStores == null)
                    {
                        varStores = new();
                        foreach (var b in body.Blocks)
                            foreach (var n in b.Code)
                            {
                                if (n.Op == Opc.VarSt && n.A.Length > 0) { if (!varStores.TryGetValue(n.I, out var l)) varStores[n.I] = l = []; l.Add(n.A[0]); }
                                foreach (var (slot, operand) in Ownership.ByRefLikeLocalWrites(body, n)) { if (!varStores.TryGetValue(slot, out var l)) varStores[slot] = l = []; l.Add(operand); }
                            }
                    }
                    if (varStores.TryGetValue(x.I, out var vs)) foreach (var a in vs) Walk(a, depth + 1);
                    return;
                }
                if (x.Op == Opc.CallI) { direct = true; return; }
                if (x.Op == Opc.Call && x.X is MethodDesc c && (x.Kind == VK.Ptr || Ownership.ByRefLike(x)))
                {
                    if (c.OwningType.IsDelegate && c.GetName() == "Invoke") { direct = true; return; }
                    if (!callees.Contains(c)) callees.Add(c);
                }
                if (Ownership.Derives(x)) foreach (var a in x.A) Walk(a, depth + 1);
            }
            Walk(v, 0);
            if (direct) r.Add(new OutWrite(param, true, null, -1));
            else foreach (var c in callees) r.Add(new OutWrite(param, false, c, -1));
        }
        static bool Carries(Node v) => v.Kind == VK.Ptr || Ownership.ByRefLike(v);
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                int i;
                switch (n.Op)
                {
                    case Opc.StInd when n.A.Length > 1 && outs.Contains(i = ArgRootOf(n.A[0])) && Carries(n.A[1]): Sources(n.A[1], i); break;
                    case Opc.StFld when n.A.Length > 1 && n.A[0].Kind == VK.Ptr && outs.Contains(i = ArgRootOf(n.A[0])) && Carries(n.A[1]): Sources(n.A[1], i); break;
                    case Opc.CpBlk or Opc.CallI:
                        foreach (var a in n.A) if (a.Kind == VK.Ptr && outs.Contains(i = ArgRootOf(a))) r.Add(new OutWrite(i, true, null, -1));
                        break;
                    case Opc.Call or Opc.NewObj when n.X is MethodDesc c:
                        for (int k = 0; k < n.A.Length; k++)
                        {
                            if (n.A[k].Kind != VK.Ptr || !outs.Contains(i = ArgRootOf(n.A[k]))) continue;
                            int pk = Signatures.ParamOf(n, k);
                            if (c.OwningType.IsDelegate && c.GetName() == "Invoke") r.Add(new OutWrite(i, true, null, -1));
                            else if (pk >= 0 && OutParam(ParamType(c, pk))) r.Add(new OutWrite(i, false, c, pk));
                        }
                        break;
                }
            }
        return r.Count == 0 ? null : r.Distinct().ToList();
    }

    static readonly ConditionalWeakTable<ProgramSolution, Dictionary<MethodDesc, int[]>> s_outKeeps = new();

    /// <summary>The out parameters (OutParam) whose pointee's addresses m holds a keeper of at each return, ascending: a
    /// write there of a replaceable read, of a call's address whose target may keep, or the parameter passed on to such
    /// a parameter. A least fixed point (a recursion in progress counts as none), memoized per solution; callee and
    /// callers read the same answer. A virtual call takes over its targets' union.</summary>
    internal static int[] OutKeeps(ProgramSolution sol, MethodDesc m)
    {
        if (s_noReplaceableKeep || !Pipeline.Planned || sol.Summary(m) is not { OutWrites: { } ws }) return [];
        Dictionary<MethodDesc, int[]> memo;
        lock (s_outKeeps) { if (!s_outKeeps.TryGetValue(sol, out memo!)) s_outKeeps.Add(sol, memo = new()); }
        lock (KeeperLock(sol))
        {
            if (memo.TryGetValue(m, out var r)) return r;
            memo[m] = [];
            var set = new SortedSet<int>();
            foreach (var w in ws)
            {
                if (set.Contains(w.Param)) continue;
                if (w.Direct
                    || w.Callee != null && w.CalleeParam < 0 && CalleeMayKeep(sol, w.Callee)
                    || w.Callee != null && w.CalleeParam >= 0 && CalleeOutKeeps(sol, w.Callee).Contains(w.CalleeParam))
                    set.Add(w.Param);
            }
            return memo[m] = [.. set];
        }
    }

    static bool CalleeMayKeep(ProgramSolution sol, MethodDesc c) =>
        ReturnsAddress(c) && (sol.Summary(c) == null ? false : MayKeep(sol, c) || ReloadPath(sol, c) != null || c.IsVirtual && sol.Targets(c).Any(t => MayKeep(sol, t)));

    static IEnumerable<int> CalleeOutKeeps(ProgramSolution sol, MethodDesc c) =>
        c.IsVirtual ? sol.Targets(c).SelectMany(t => OutKeeps(sol, t)).Concat(OutKeeps(sol, c)) : OutKeeps(sol, c);

    /// <summary>The one chain of fields from a parameter (LdFld over LdFld over Arg, at most 3) that every replaceable
    /// object some return's address points into is read by, or null: another kind of read (an element, a static, a
    /// byref's target, a cast), two chains, or a chain too long.</summary>
    internal static (int Arg, FieldDesc[] Steps, MethodDesc[] Via)? ReturnReadPathOf(Body body)
    {
        (int, FieldDesc[])? path = null;
        var via = new List<MethodDesc>();
        bool fail = false;
        var seen = new HashSet<Node>();
        Dictionary<long, List<Node>>? varStores = null;
        static (int, FieldDesc[])? Chain(Node x)
        {
            var steps = new List<FieldDesc>();
            while (x.Op == Opc.LdFld && x.X is FieldDesc f && !f.IsStatic && x.A.Length == 1 && steps.Count < 3) { steps.Insert(0, f); x = x.A[0]; }
            return x.Op == Opc.Arg && steps.Count > 0 ? ((int)x.I, steps.ToArray()) : null;
        }
        void Base(Node x)
        {
            // (a replaceable read: Replaceable's syntactic part)
            bool replaceable = x.Op switch
            {
                Opc.LdFld => x.X is not FieldDesc { IsInitOnly: true, OwningType.IsValueType: false } || x.A.Length > 0 && x.A[0].Kind == VK.Ref && ReturnsReadChain(x.A[0]),
                Opc.LdSFld => x.X is not FieldDesc { IsInitOnly: true, IsThreadStatic: false },
                Opc.LdElem or Opc.LdInd => true,
                Opc.CastClass or Opc.IsInst or Opc.Phi => x.A.Any(ReturnsReadChain),
                Opc.Call => IsForwardingAs(x) && ReturnsReadChain(x.A[0]),
                _ => false,
            };
            if (!replaceable) return;
            var c = Chain(x);
            if (c == null) { fail = true; return; }
            if (path == null) path = c;
            else if (path.Value.Item1 != c.Value.Item1 || !path.Value.Item2.SequenceEqual(c.Value.Item2)) fail = true;
        }
        static bool ReturnsReadChain(Node x) => x.Op switch
        {
            Opc.LdFld => x.X is not FieldDesc { IsInitOnly: true, OwningType.IsValueType: false } || x.A.Length > 0 && x.A[0].Kind == VK.Ref && ReturnsReadChain(x.A[0]),
            Opc.LdSFld => x.X is not FieldDesc { IsInitOnly: true, IsThreadStatic: false },
            Opc.LdElem or Opc.LdInd => true,
            Opc.CastClass or Opc.IsInst or Opc.Phi => x.A.Any(ReturnsReadChain),
            _ => false,
        };
        void Walk(Node x, int depth)
        {
            if (fail || depth > 64 || !seen.Add(x)) return;
            if (x.Kind == VK.Ref) { Base(x); return; }
            if (x.Op == Opc.Phi) { foreach (var a in x.A) Walk(a, depth + 1); return; }
            if (x.Op is Opc.VarLd or Opc.LocA)
            {
                if (varStores == null)
                {
                    varStores = new();
                    foreach (var b in body.Blocks)
                        foreach (var n in b.Code)
                        {
                            if (n.Op == Opc.VarSt && n.A.Length > 0) { if (!varStores.TryGetValue(n.I, out var l)) varStores[n.I] = l = []; l.Add(n.A[0]); }
                            foreach (var (slot, operand) in Ownership.ByRefLikeLocalWrites(body, n)) { if (!varStores.TryGetValue(slot, out var l)) varStores[slot] = l = []; l.Add(operand); }
                        }
                }
                if (varStores.TryGetValue(x.I, out var vs)) foreach (var a in vs) Walk(a, depth + 1);
                return;
            }
            // (a call's address: through a direct call, its operands' objects, where the target gives an address only into
            // what it is given (ReloadPath checks it: Via); through calli, a delegate or a virtual call, a fail)
            if (x.Op is Opc.Call or Opc.CallI && (x.Kind == VK.Ptr || Ownership.ByRefLike(x)))
            {
                if (x.Op == Opc.CallI || x.Sub != (byte)CallKind.Direct || x.X is not MethodDesc vc || vc.OwningType.IsDelegate) { fail = true; return; }
                if (!via.Contains(vc)) via.Add(vc);
            }
            if (Ownership.Derives(x)) foreach (var a in x.A) Walk(a, depth + 1);
        }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Ret && n.A.Length == 1 && n.A[0].Kind is VK.Ptr or VK.Struct) Walk(n.A[0], 0);
        return fail || path == null ? null : (path.Value.Item1, path.Value.Item2, via.ToArray());
    }

    static readonly ConditionalWeakTable<ProgramSolution, Dictionary<MethodDesc, (int, FieldDesc[], MethodDesc[])?>> s_reload = new();
    static readonly ConditionalWeakTable<ProgramSolution, HashSet<MethodDesc>> s_indirect = new();
    /// <summary>IL2WASM_NO_RELOAD=1: a returned address into a replaceable read is always held by the callee.</summary>
    static readonly bool s_noReload = Environment.GetEnvironmentVariable("IL2WASM_NO_RELOAD") == "1";
    /// <summary>IL2WASM_RELOAD_TRACE=1: each ReloadPath decision, on stderr.</summary>
    static readonly bool s_reloadTrace = Environment.GetEnvironmentVariable("IL2WASM_RELOAD_TRACE") == "1";

    /// <summary>The caller's form of the replaceable-read keeper (7.4): when m's returned address points only into the object
    /// one chain of fields from a parameter reads (MethodSummary.ReturnReadPath), and that chain still names that object
    /// when m returns (nothing m does or lets go may write a field of it: Mods and ReleaseEffects; no other thread may:
    /// the thread escape), each direct caller reads the chain again after the call, a base of the result like any load
    /// (a borrow where nothing writes the field while the result is used, else counted), and m holds nothing for it. m
    /// must be called only directly: not virtual, its address not taken (ldftn, a delegate). Null otherwise: m holds.</summary>
    internal static (int Arg, FieldDesc[] Steps, MethodDesc[] Via)? ReloadPath(ProgramSolution sol, MethodDesc m)
    {
        if (s_noReload || s_noReplaceableKeep || sol.Summary(m) is not { ReturnReadPath: { } path }) return null;
        Dictionary<MethodDesc, (int, FieldDesc[], MethodDesc[])?> memo;
        lock (s_reload) { if (!s_reload.TryGetValue(sol, out memo!)) s_reload.Add(sol, memo = new()); }
        lock (KeeperLock(sol))
        {
            if (memo.TryGetValue(m, out var r)) return r;
            // (a recursion in progress: no reload)
            memo[m] = r = null;
            HashSet<MethodDesc> indirect;
            lock (s_indirect)
                if (!s_indirect.TryGetValue(sol, out indirect!))
                {
                    indirect = [];
                    foreach (var x in sol.Methods.Items)
                        if (sol.Summary(x) is { } xs) { foreach (var f in xs.FunctionPointers) indirect.Add(f); foreach (var d in xs.Delegates) indirect.Add(d.Target); }
                    s_indirect.Add(sol, indirect);
                }
            // (a call the address came through gives one only into its operands: it holds nothing, leaves nothing to reload,
            // and reads no replaceable object itself)
            // (a target outside the summaries, an intrinsic such as Unsafe.BitCast, keeps nothing: MayKeep's own rule)
            bool viaPure = path.Via.All(c => sol.Summary(c)?.ReturnsRead != true && !MayKeep(sol, c) && ReloadPath(sol, c) == null);
            if (viaPure && !m.IsVirtual && !indirect.Contains(m) && !indirect.Contains(m.GetTypicalMethodDefinition()))
            {
                var keys = path.Steps.Select(MemKey.Field).ToList();
                var facts = sol.Facts(m);
                var alias = ProgramBorrows.Of(sol).Aliases(keys);
                bool written = alias.Hits(facts.Mods) || alias.Hits(facts.ReleaseEffects);
                bool shared = sol.Threaded && keys.Any(k => sol.ThreadEscape.KeyMayBeShared(k));
                if (!written && !shared) r = path;
                if (s_reloadTrace) Console.Error.WriteLine($"reload: {m}: {(r != null ? "reloaded by callers" : written ? "held: its effects may write the chain" : "held: another thread may write the chain")}");
            }
            else if (s_reloadTrace) Console.Error.WriteLine($"reload: {m}: held: {(!viaPure ? "an address through a call that keeps or reads" : "virtual or its address taken")}");
            return memo[m] = r;
        }
    }

    static bool CountedResult(MethodDesc c)
    {
        if (c.OwningType is MetadataType u && u.GetName() == "Unsafe" && u.GetNamespace() == "System.Runtime.CompilerServices") return false;
        try { return c.Signature.ReturnType is { } t && !t.IsVoid && Kinds.Counted(t); } catch { return true; }
    }

    /// <summary>A call after which the caller takes a keeper: its result is an address and some target may keep (a
    /// target not known here, as through calli or a delegate, is taken after too: a take matches nothing when
    /// nothing was held).</summary>
    internal static bool NeedsTake(PlanContext ctx, Node n, Variant callee = default)
    {
        if (n.Op is not (Opc.Call or Opc.CallI) || IsInserted(n)) return false;
        if (n.Kind != VK.Ptr && !(n.Kind == VK.Struct && n.Type is DefType { IsByRefLike: true })) return false;
        if (n.Kind == VK.Ptr && n.Type is not ByRefType) return false;
        if (n.Op == Opc.CallI) return true;
        var m = (MethodDesc)n.X!;
        if (m.OwningType.IsDelegate && m.GetName() == "Invoke") return true;
        if (n.Sub == (byte)CallKind.Direct) return MayKeep(ctx.Solution, m, callee);
        var targets = ctx.Solution.CallTargets(n);
        if (targets.Count == 0) return true;
        foreach (var t in targets) if (MayKeep(ctx.Solution, t)) return true;
        return false;
    }

    /// <summary>The ring of holds is this long (Rt.ReturnKeepers): a returned struct with more addresses gets no keeper.</summary>
    internal const int MaxKeeperAddresses = 4;

    /// <summary>The addresses a keeper take reads, as field paths from the value: none for an address itself (it is
    /// read as it is); for a byref-like struct, each address field, in field order, with the address fields of the
    /// byref-like structs inside it (a ref struct of two spans has two). Null when there is no address field, or more
    /// than the ring holds. The callee holds them in this order; the caller takes them in the reverse order (a take
    /// matches only the newest hold).</summary>
    internal static List<FieldDesc[]>? TakeFields(Node n) => n.Kind == VK.Ptr ? [] : TakeFields(n.Type);

    /// <summary>TakeFields of a byref-like struct type.</summary>
    internal static List<FieldDesc[]>? TakeFields(TypeDesc? type)
    {
        var r = new List<FieldDesc[]>();
        void Walk(DefType t, List<FieldDesc> prefix, int depth)
        {
            if (depth > 4) return;
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic) continue;
                if (Kinds.Of(f.FieldType) == VK.Ptr) { r.Add([.. prefix, f]); continue; }
                if (f.FieldType is DefType { IsByRefLike: true, IsValueType: true } ft) { prefix.Add(f); Walk(ft, prefix, depth + 1); prefix.RemoveAt(prefix.Count - 1); }
            }
        }
        if (type is DefType dt) Walk(dt, [], 0);
        return r.Count == 0 || r.Count > MaxKeeperAddresses ? null : r;
    }

    /// <summary>The loads of one address of a keeper (TakeFields), each one inserted: the last one is the address.</summary>
    static List<Node> AddressLoads(Body body, Node n, FieldDesc[] path, Block b)
    {
        var r = new List<Node>();
        Node cur = n;
        foreach (var f in path)
        {
            bool last = f == path[^1];
            var x = last
                ? new Node { Op = Opc.LdFld, Kind = VK.Ptr, SType = StackType.ByRef, Type = f.FieldType, X = f, A = [cur], Block = b, Id = body.NextId() }
                : new Node { Op = Opc.LdFld, Kind = VK.Struct, SType = StackType.ValueType, Type = f.FieldType, X = f, A = [cur], Block = b, Id = body.NextId() };
            MarkInserted(x);
            r.Add(x);
            cur = x;
        }
        return r;
    }

    /// <summary>IL2WASM_NO_FORWARD_AS=1: Unsafe.As(object)'s result is counted as a call's (a retain, a release).</summary>
    static readonly bool s_noPersistent = Environment.GetEnvironmentVariable("IL2WASM_NO_PERSISTENT_LOADS") == "1";
    static readonly bool s_noForwardAs = Environment.GetEnvironmentVariable("IL2WASM_NO_FORWARD_AS") == "1";
    /// <summary>IL2WASM_NO_CAST_FORWARD=1: a cast (castclass, isinst) of a value this body owns takes a count of its own.</summary>
    static readonly bool s_noCastForward = Environment.GetEnvironmentVariable("IL2WASM_NO_CAST_FORWARD") == "1";

    /// <summary>Unsafe.As&lt;T&gt;(object), the reference forwarding cast (lowering's intrinsic: its operand as it is).</summary>
    internal static bool IsForwardingAs(Node n) => n.Op == Opc.Call && n.Sub == (byte)CallKind.Direct && n.Kind == VK.Ref && n.A.Length == 1 && n.A[0].Kind == VK.Ref
        && n.X is MethodDesc m && m.GetName() == "As" && m.OwningType is MetadataType t && t.GetName() == "Unsafe" && t.GetNamespace() == "System.Runtime.CompilerServices";

    internal static bool IsGcKeepAlive(Node n) => n.Op == Opc.Call && n.X is MethodDesc m && m.GetName() == "KeepAlive"
        && m.OwningType is MetadataType t && t.GetName() == "GC" && t.GetNamespace() == "System";

    // ------------------------------------------------------------------ the planner

    sealed class Planner
    {
        readonly PlanContext _ctx;
        readonly Body _body;
        readonly Dictionary<Node, OwnKind> _kind = new();
        readonly Dictionary<Node, BorrowPath> _path = new();
        readonly Dictionary<int, Node> _byId = new();
        readonly Dictionary<Node, List<Node>> _bases = new();
        readonly Dictionary<Block, HashSet<Node>> _liveIn = new(), _liveOut = new();
        readonly HashSet<(Node, int)> _phiMoves = [];
        readonly Dictionary<Node, Variant> _variant = new();
        readonly Dictionary<Node, ArgConv[]> _args = new();
        readonly Dictionary<Node, RcCategory> _cat = new();
        readonly HashSet<Node> _keeps = [];
        ParamConv[]? _conv;
        (MethodDesc Hold, MethodDesc Take)? _keeper;
        bool _mayKeep;
        int[] _outKeeps = [];
        HashSet<Node> _init = [];

        public Planner(PlanContext ctx) { _ctx = ctx; _body = ctx.Body; }

        public MethodPlan Run()
        {
            // (shift 2's moves: a take's window made first, so every analysis below sees the moved store, Moves.cs)
            Moves.Prepare(_ctx);
            _init = InitStores.Find(_ctx);
            InsertReloads();
            var info = Ownership.Analyze(_body);
            var borrows = Borrows.Analyze(_ctx, info);
            _conv = ConventionOf(_ctx.Solution, _ctx.Method, _ctx.Entry);
            _keeper = KeeperCalls(_ctx.Method.Context);
            _mayKeep = _keeper != null && MayKeep(_ctx.Solution, _ctx.Method, _ctx.Entry);
            _outKeeps = _keeper != null ? OutKeeps(_ctx.Solution, _ctx.Method) : [];
            foreach (var b in _body.Blocks) { foreach (var n in b.Phis) _byId[n.Id] = n; foreach (var n in b.Code) _byId[n.Id] = n; }
            Kinds(info, borrows);
            SlotTakes();
            Variants(info);
            Validate();
            ArmCounts();
            InsertTakes();
            FindBases();
            Liveness();
            foreach (var b in _body.Blocks) Insert(b);
            TakeWindows();
            EntryRetains();
            return Result();
        }

        OwnKind KindOf(Node n) => _kind.TryGetValue(n, out var k) ? k : IsTrivial(n) ? OwnKind.Trivial : OwnKind.Owned;
        bool Owned(Node n) => IsRef(n) && KindOf(n) == OwnKind.Owned;

        // ---- kinds

        void Kinds(Ownership.Info info, BorrowFacts borrows)
        {
            foreach (var v in info.RefValues)
            {
                if (IsTrivial(v)) { _kind[v] = OwnKind.Trivial; continue; }
                if (v.Op == Opc.Arg)
                {
                    int i = (int)v.I;
                    if (_conv != null && i < _conv.Length && _conv[i] == ParamConv.Lend) { _kind[v] = OwnKind.Guaranteed; _path[v] = new BorrowPath(RootKind.Arg, i); }
                    else _kind[v] = OwnKind.Owned;
                    continue;
                }
                var f = borrows.Own[v];
                // (an inlined node: the callee plan's fact, Ir/Inline.cs; a borrow rooted in the callee's own
                // parameters or frame does not carry over, one rooted in a value of this body or a static does)
                if (f.Kind != OwnKind.Guaranteed && Inline.SourceFactOf(_body, v) is { Own: { Kind: OwnKind.Guaranteed, Path: { Root: RootKind.Val or RootKind.Static } } } sf)
                    f = sf.Own;
                // (a call's result is borrowed only in its borrowed-return entry: decided with the variant)
                if (f.Kind == OwnKind.Guaranteed && f.Path != null && CanBorrow(v) && v.Op is not (Opc.Arg or Opc.Call)) { _kind[v] = OwnKind.Guaranteed; _path[v] = f.Path; }
                else if (f.Kind == OwnKind.Guaranteed && f.Path != null && v.Op == Opc.Call && DirectSite(v)) { _kind[v] = OwnKind.Guaranteed; _path[v] = f.Path; }
                else _kind[v] = OwnKind.Owned;
            }
            // (2.5's Persistent statics: an object a static holds for the program's life, which nothing writes again,
            // needs no count to be read, and a getter of one (Signatures' Static-rooted borrowed return) gives a borrow
            // too, from its borrowed-return entry. IL2WASM_NO_PERSISTENT_LOADS=1: off)
            if (!s_noPersistent)
                foreach (var v in info.RefValues)
                {
                    if (v.Op == Opc.LdSFld && v.Kind == VK.Ref && v.X is FieldDesc sf && !sf.IsThreadStatic && _ctx.Solution.Persistent(sf))
                    { _kind[v] = OwnKind.Guaranteed; _path[v] = new BorrowPath(RootKind.Static, _ctx.Solution.Keys.Intern(MemKey.Static(sf))); }
                    else if (v.Op == Opc.Call && v.Kind == VK.Ref && DirectSite(v) && v.X is MethodDesc gm && _ctx.Solution.Covers(gm)
                        && Signatures.Demand(_ctx.Solution, gm).ReturnBorrow is { Root: RootKind.Static, Steps.Length: 0 } sp
                        && Signatures.VariantsOf(_ctx.Solution, gm).Contains(new Variant(VariantKind.BorrowReturn)))
                    { _kind[v] = OwnKind.Guaranteed; _path[v] = sp; }
                }
            // (a phi over persistent statics' borrows, `useChars ? CharsAsBytes : Bytes`: each input's object is held by a
            // static nothing writes again, so the phi's is too, whichever it is; its path is one of them, which no write
            // flips. IL2WASM_NO_PERSISTENT_PHIS=1: Owned, counted at the phi)
            if (!s_noPersistent && !s_noPersistentPhis)
                for (bool changed = true; changed;)
                {
                    changed = false;
                    foreach (var b in _body.Blocks)
                        foreach (var v in b.Phis)
                        {
                            if (v.Kind != VK.Ref || KindOf(v) != OwnKind.Owned || !_kind.ContainsKey(v)) continue;
                            BorrowPath? first = null;
                            bool all = true;
                            foreach (var x in v.A)
                            {
                                if (!IsRef(x) || KindOf(x) == OwnKind.Trivial) continue;
                                if (KindOf(x) == OwnKind.Guaranteed && _path.TryGetValue(x, out var xp) && xp.Root == RootKind.Static && xp.Steps.Length == 0 && PersistentRoot(x)) first ??= xp;
                                else { all = false; break; }
                            }
                            if (all && first != null) { _kind[v] = OwnKind.Guaranteed; _path[v] = first; _persistentPhis.Add(v); changed = true; }
                        }
                }
            // (2.1's forwarding operations: Unsafe.As(object) is its operand under another type, with no count of its own:
            // a borrow of the operand when that is Owned here, or the same borrow when the operand is a whole parameter,
            // which the caller holds over the call. A borrow with a longer path is counted: its proof covers only its
            // own uses)
            if (!s_noForwardAs)
                foreach (var b in _body.Blocks)
                    foreach (var v in b.Code)
                    {
                        // (and a cast, castclass or isinst: the same object or null, 2.1's forwarding operations)
                        if (!(IsForwardingAs(v) || !s_noCastForward && v.Op is Opc.CastClass or Opc.IsInst && v.Kind == VK.Ref && v.A.Length == 1 && v.A[0].Kind == VK.Ref) || !_kind.ContainsKey(v)) continue;
                        if (v.Op is Opc.CastClass or Opc.IsInst && KindOf(v) == OwnKind.Guaranteed) continue;
                        // (not a cast of a handler's value, `catch (Exception) when (...)`: the exception in flight's count
                        // is the runtime's, and a filter that throws re-enters the dispatch while the borrow is out (r04's
                        // ThrowingFilter, checked: a retain of a freed object). Handlers are cold; counted as before)
                        if (v.Op is Opc.CastClass or Opc.IsInst && v.A[0].Op == Opc.CatchVal) continue;
                        var a = v.A[0];
                        var k = KindOf(a);
                        if (k == OwnKind.Trivial) { _kind[v] = OwnKind.Trivial; _path.Remove(v); }
                        else if (k == OwnKind.Owned && IsRef(a)) { _kind[v] = OwnKind.Guaranteed; _path[v] = new BorrowPath(RootKind.Val, a.Id); }
                        else if (k == OwnKind.Guaranteed && _path.TryGetValue(a, out var p) && p.Root == RootKind.Arg && p.Steps.Length == 0) { _kind[v] = OwnKind.Guaranteed; _path[v] = p; }
                    }
            // (a call that returns one of its parameters whole, `return this` (Signatures' Arg-rooted borrowed return
            // with no steps, StringBuilder.Append): its result is that operand under the callee's result type, as for
            // Unsafe.As above, taken from its borrowed-return entry. IL2WASM_NO_RETURN_THIS_THROUGH_CALLS=1: counted)
            if (!s_noForwardAs && !s_noReturnThis)
                foreach (var b in _body.Blocks)
                    foreach (var v in b.Code)
                    {
                        if (v.Op != Opc.Call || v.Kind != VK.Ref || !DirectSite(v) || !_kind.ContainsKey(v) || KindOf(v) != OwnKind.Owned || v.X is not MethodDesc rm || !_ctx.Solution.Covers(rm)) continue;
                        if (Signatures.Demand(_ctx.Solution, rm).ReturnBorrow is not { Root: RootKind.Arg, Steps.Length: 0 } rp) continue;
                        if (!Signatures.VariantsOf(_ctx.Solution, rm).Contains(new Variant(VariantKind.BorrowReturn))) continue;
                        int k = -1;
                        for (int j = 0; j < v.A.Length; j++) if (ParamOf(v, j) == rp.Index) { k = j; break; }
                        if (k < 0 || !IsRef(v.A[k])) continue;
                        var a = v.A[k];
                        var ak = KindOf(a);
                        if (ak == OwnKind.Owned && !IsTrivial(a)) { _kind[v] = OwnKind.Guaranteed; _path[v] = new BorrowPath(RootKind.Val, a.Id); }
                        else if (ak == OwnKind.Guaranteed && _path.TryGetValue(a, out var ap) && ap.Root is RootKind.Arg or RootKind.Static && ap.Steps.Length == 0) { _kind[v] = OwnKind.Guaranteed; _path[v] = ap; }
                    }
            // (GC.KeepAlive: its argument is held by this frame to the call; a borrow whose root another write can
            // let go is counted instead)
            foreach (var b in _body.Blocks)
                foreach (var n in b.Code)
                    if (IsGcKeepAlive(n))
                        foreach (var a in n.A)
                            if (IsRef(a) && KindOf(a) == OwnKind.Guaranteed && _path[a].Root is not RootKind.Arg) Flip(a);
            Validate();
        }

        void Flip(Node v) { _kind[v] = OwnKind.Owned; _path.Remove(v); Flips++; }

        static readonly bool s_noArmCounts = Environment.GetEnvironmentVariable("IL2WASM_NO_ARM_COUNTS") == "1";

        /// <summary>Shift 2's arm counts (SHIFT-2.md 2.4, a move counted as a copy): a borrowed phi with a null or literal
        /// input whose one use is a store that takes a count, `Label = c ? s_words[i] : null`, is Owned instead: its other
        /// inputs are counted on their edges and the null arm counts nothing, where the store counted every pass. The
        /// phi's only use is the store, so no borrow is rooted in it.</summary>
        void ArmCounts()
        {
            if (s_noArmCounts) return;
            Dictionary<Node, int>? uses = null;
            foreach (var b in _body.Blocks)
                foreach (var v in b.Phis)
                {
                    if (!IsRef(v) || KindOf(v) != OwnKind.Guaranteed || _persistentPhis.Contains(v)) continue;
                    if (!v.A.Any(x => IsRef(x) && IsTrivial(x)) || v.A.All(x => !IsRef(x) || IsTrivial(x))) continue;
                    if (uses == null)
                    {
                        uses = [];
                        foreach (var c in _body.Blocks)
                            foreach (var n in c.Phis.Concat(c.Code))
                                foreach (var x in n.A) uses[x] = uses.TryGetValue(x, out int k) ? k + 1 : 1;
                    }
                    if (!uses.TryGetValue(v, out int count) || count != 1 || !StoreOf(v)) continue;
                    Flip(v);
                    _armPhis.Add(v);
                    ArmFlips++;
                }

            bool StoreOf(Node v)
            {
                foreach (var b in _body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op is Opc.StFld or Opc.StSFld or Opc.StElem && n.A.Length > 0 && n.A[^1] == v && Consumes(n, n.A.Length - 1)) return true;
                return false;
            }
        }

        // ---- takes (SHIFT-2.md 2.4, 3.2; Moves.cs)

        /// <summary>The planned takes: load to overwrite.</summary>
        Dictionary<Node, Node> _slotTakes = [];

        /// <summary>A take's load holds the slot's count from its definition: Owned, with no retain (lowering reads
        /// Loads[load] = Take), whatever Borrows made it.</summary>
        void SlotTakes()
        {
            _slotTakes = Moves.Find(_ctx, n => _init.Contains(n));
            foreach (var l in _slotTakes.Keys) { _kind[l] = OwnKind.Owned; _path.Remove(l); }
        }

        /// <summary>The releases the insertion put between a take's load and its overwrite (other values' last uses there,
        /// or the load's own when nothing else uses it) wait until after the overwrite: a release may run a destroy or a
        /// finalizer, which must not find the slot pointing at an object whose count the load holds (Moves.Window).</summary>
        void TakeWindows()
        {
            foreach (var (l, s2) in _slotTakes.OrderBy(p => p.Key.Id))
            {
                var moved = Moves.After(l).TakeWhile(n => n != s2).Where(n => n.Op == Opc.Release).ToList();
                foreach (var r in moved) r.Block.Code.Remove(r);
                var code = s2.Block.Code;
                code.InsertRange(code.IndexOf(s2) + 1, moved);
                foreach (var r in moved) r.Block = s2.Block;
            }
        }

        /// <summary>The phis made borrows of persistent statics (their inputs are such loads, getters or phis).</summary>
        readonly HashSet<Node> _persistentPhis = [];
        /// <summary>The phis ArmCounts made Owned.</summary>
        readonly HashSet<Node> _armPhis = [];

        /// <summary>A borrow whose object a persistent static holds: a load of one, a getter's borrowed return of one, or a
        /// phi over them (the persistent rule above).</summary>
        bool PersistentRoot(Node x) => _persistentPhis.Contains(x)
            || x.Op == Opc.LdSFld && x.X is FieldDesc sf && !sf.IsThreadStatic && _ctx.Solution.Persistent(sf)
            || x.Op == Opc.Call && x.X is MethodDesc gm && _ctx.Solution.Covers(gm) && Signatures.Demand(_ctx.Solution, gm).ReturnBorrow is { Root: RootKind.Static, Steps.Length: 0 };

        /// <summary>An Owned input a Guaranteed phi may take: its path's root itself (IL2WASM_LOOP_PHI_ROOT_BREAK=1, the
        /// rule's test: any Owned input, which the verifier rejects, check 7).</summary>
        bool PhiRootInput(BorrowPath p, Node x) =>
            !s_noLoopPhiRoot && KindOf(x) == OwnKind.Owned && (s_loopPhiRootBreak || p.Root == RootKind.Val && p.Index == x.Id);

        /// <summary>Guaranteed values whose root cannot hold them flip to Owned, to a fixed point (flips only make more
        /// values Owned, which only makes more roots valid): a Val root must be an Owned value of this body; a phi is
        /// Guaranteed only over Guaranteed or Trivial inputs.</summary>
        HashSet<Node>? _terminal;
        HashSet<Node> Terminal()
        {
            if (_terminal != null) return _terminal;
            _terminal = [];
            foreach (var b in _body.Blocks) if (b.Term is { Op: Opc.Ret or Opc.Throw } t) foreach (var x in t.A) _terminal.Add(x);
            return _terminal;
        }

        void Validate()
        {
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (var v in _kind.Keys.OrderBy(v => v.Id).ToList())
                {
                    if (_kind[v] != OwnKind.Guaranteed || v.Op == Opc.Arg) continue;
                    var p = _path[v];
                    bool ok = p.Root switch
                    {
                        RootKind.Val => _byId.TryGetValue(p.Index, out var r) && r != v && Owned(r),
                        RootKind.Arg => _body.Args.Any(a => a.I == p.Index),
                        _ => true,
                    };
                    // (a phi is Guaranteed over Guaranteed or Trivial inputs, and over its own root: a loop's entry input
                    // `n = head` of `for (var n = head; n != null; n = n.Next)`, which holds its count while the phi is
                    // live, kept by the phi's uses. IL2WASM_NO_LOOP_PHI_ROOT=1: an Owned root input makes the phi Owned)
                    if (ok && v.Op == Opc.Phi) ok = v.A.All(x => !IsRef(x) || KindOf(x) is OwnKind.Guaranteed or OwnKind.Trivial || PhiRootInput(p, x));
                    // (a return or a throw counts its value after the operation's own releases, which let its root go:
                    // a borrow of a value of this body that one of them uses is counted at its definition instead)
                    if (ok && Terminal().Contains(v) && RootNode(p) != null) ok = false;
                    if (!ok) { Flip(v); changed = true; }
                }
            }
        }

        /// <summary>The Owned values a use of x keeps alive: x itself if Owned; a Guaranteed value's root; an address's
        /// bases (and theirs).</summary>
        IEnumerable<Node> Keep(Node x)
        {
            var seen = new HashSet<Node>();
            var r = new List<Node>();
            KeepInto(x, r, seen);
            return r;
        }

        void KeepInto(Node x, List<Node> r, HashSet<Node> seen)
        {
            if (!seen.Add(x)) return;
            if (IsRef(x))
            {
                var k = KindOf(x);
                if (k == OwnKind.Owned) { r.Add(x); return; }
                if (k != OwnKind.Guaranteed || !_path.TryGetValue(x, out var p)) return;
                if (RootNode(p) is { } root) KeepInto(root, r, seen);
                return;
            }
            if (_bases.TryGetValue(x, out var bs)) foreach (var b in bs) KeepInto(b, r, seen);
        }

        Node? RootNode(BorrowPath p) => p.Root switch
        {
            RootKind.Val => _byId.GetValueOrDefault(p.Index),
            // (a parameter this entry owns is a root like a value; a lent one is the caller's)
            RootKind.Arg => _body.Args.FirstOrDefault(a => a.I == p.Index && Owned(a)),
            _ => null,
        };

        // ---- variants and the call rule (4.3, 4.4)

        void Variants(Ownership.Info info)
        {
            foreach (var b in _body.Blocks)
            {
                // (the naive last uses: a superset of the planned ones' order, enough for the mask; a value that turns
                // out to live on after the call is kept alive instead of handed over)
                var live = new HashSet<Node>(info.LiveOut[b]);
                if (b.Succs.Distinct().Count() == 1 && b.Succs[0].Phis.Count > 0)
                {
                    int pi = b.Succs[0].Preds.IndexOf(b);
                    foreach (var phi in b.Succs[0].Phis) { var v = phi.A[pi]; if (IsRef(v)) live.Add(v); else if (info.Bases.TryGetValue(v, out var pb)) live.UnionWith(pb); }
                }
                for (int i = b.Code.Count - 1; i >= 0; i--)
                {
                    var n = b.Code[i];
                    live.Remove(n);
                    if (n.Op is Opc.Call or Opc.NewObj or Opc.CallI) Call(n, live);
                    foreach (var a in n.A) { if (IsRef(a)) live.Add(a); else if (info.Bases.TryGetValue(a, out var ab)) live.UnionWith(ab); }
                }
            }
        }

        void Call(Node n, HashSet<Node> liveAfter)
        {
            var v = Variant.Entry;
            // (a callee with no variants is called at its entry: the call rule is not asked, as it reads the solved facts)
            if (DirectSite(n) && _ctx.Solution.Covers((MethodDesc)n.X!) && Signatures.VariantsOf(_ctx.Solution, (MethodDesc)n.X!).Count > 0)
            {
                uint mask = 0;
                // (the Owned values another operand keeps, through a borrow or an address: not handed over here)
                var through = new HashSet<Node>();
                foreach (var a in n.A) foreach (var kv in Keep(a)) if (kv != a) through.Add(kv);
                var seen = new HashSet<Node>();
                for (int k = 0; k < n.A.Length; k++)
                {
                    var a = n.A[k];
                    if (!IsRef(a)) continue;
                    int p = ParamOf(n, k);
                    if (p >= 32) continue;
                    // (only a count the caller holds, once: not a borrow, a field's or an element's load, a literal)
                    bool owned = Owned(a) && !IsTrivial(a) && a.Op is not (Opc.LdFld or Opc.LdSFld or Opc.LdElem or Opc.LdInd or Opc.LdObj) && !through.Contains(a) && seen.Add(a);
                    if (Signatures.CallRule(_ctx, n, k, !liveAfter.Contains(a), owned) == ArgConv.HandOver) mask |= 1u << p;
                }
                v = Signatures.ChooseVariant(_ctx, n, mask);
                // (an owned entry for parameters that are not there, or a callee outside the solution: the entry)
                if (v.Kind == VariantKind.Owned && !_ctx.Solution.Covers((MethodDesc)n.X!)) v = Variant.Entry;
            }
            // (a borrowed result needs the borrowed-return entry, and that entry needs a borrowed result)
            if (IsForwardingAs(n)) { }
            else if (n.HasValue && IsRef(n) && n.Op == Opc.Call)
            {
                bool borrowed = KindOf(n) == OwnKind.Guaranteed;
                if (borrowed && v.Kind != VariantKind.BorrowReturn) Flip(n);
                else if (!borrowed && v.Kind == VariantKind.BorrowReturn) v = Variant.Entry;
            }
            else if (v.Kind == VariantKind.BorrowReturn) v = Variant.Entry;
            _variant[n] = v;
        }

        // ---- keepers, caller side (7.4)

        /// <summary>After a direct call whose callee leaves its returned address's replaceable object to its callers (ReloadPath):
        /// the chain read again, from the call's operand, a base of the result (Ownership.ExtraBases, before the analysis,
        /// so the borrow decision sees the result's whole life).</summary>
        void InsertReloads()
        {
            if (!Pipeline.Planned || s_noReload || s_noReplaceableKeep) return;
            foreach (var b in _body.Blocks)
                for (int i = 0; i < b.Code.Count; i++)
                {
                    var n = b.Code[i];
                    if (n.Op != Opc.Call || n.Sub != (byte)CallKind.Direct || n.X is not MethodDesc c || !ReturnsAddress(c)) continue;
                    if (n.Kind != VK.Ptr && !Ownership.ByRefLike(n)) continue;
                    if (ReloadPath(_ctx.Solution, c) is not { } path || path.Arg >= n.A.Length) { Ownership.ExtraBases.Remove(n); continue; }
                    Node cur = n.A[path.Arg];
                    if (cur.Kind is not (VK.Ref or VK.Ptr)) continue;
                    foreach (var f in path.Steps)
                    {
                        var x = new Node { Op = Opc.LdFld, Kind = VK.Ref, SType = StackType.ObjRef, Type = f.FieldType, X = f, A = [cur], Block = b, Id = _body.NextId(), ILOffset = n.ILOffset };
                        MarkInserted(x);
                        b.Code.Insert(++i, x);
                        cur = x;
                    }
                    Ownership.ExtraBases.AddOrUpdate(n, [cur]);
                    (_reloads ??= new())[n] = cur;
                }
        }

        Dictionary<Node, Node>? _reloads;

        void InsertTakes()
        {
            if (_keeper is not { } kc) return;
            foreach (var b in _body.Blocks)
                for (int i = 0; i < b.Code.Count; i++)
                {
                    var n = b.Code[i];
                    int at = i;
                    var outs = OutTakes(n);
                    if (!NeedsTake(_ctx, n, _variant.GetValueOrDefault(n)) || TakeFields(n) is not { } paths) paths = null;
                    if (paths == null && outs == null) continue;
                    // (the out parameters' takes come after the result's, parameters descending: the callee held them first)
                    if (outs != null)
                        foreach (var (k, q, opaths) in outs)
                        {
                            Node holder = q ?? n;
                            foreach (var path in Enumerable.Reverse(opaths))
                            {
                                Node addr = holder;
                                // (inserted after the result's takes, which go right after the call below)
                                var loads = AddressLoads(_body, holder, path, b);
                                foreach (var x in loads) { _byId[x.Id] = x; addr = x; }
                                var t = TakeNode(kc, addr, b);
                                (_pendingOut ??= []).AddRange(loads);
                                _pendingOut.Add(t);
                                if (q == null) { _takes ??= new(); if (!_takes.TryGetValue(n, out var tl0)) _takes[n] = tl0 = []; tl0.Add(t); }
                                else if (Ownership.ByRefLikeLocal(_body, q) is var slot && slot >= 0) (_outTakes ??= []).Add((t, slot));
                                Takes++;
                                if (s_takeDump) lock (s_takeCallees) { var key = "(out " + k + ") " + (n.X?.ToString() ?? n.Op.ToString()) + (_ctx.FinalRound ? "" : " (not final)"); s_takeCallees[key] = s_takeCallees.GetValueOrDefault(key) + 1; }
                            }
                        }
                    if (paths == null) { InsertPendingOut(b, ref i); continue; }
                    // (the addresses in the reverse order of the callee's holds: a take matches only the newest)
                    var each = paths.Count == 0 ? [null] : Enumerable.Reverse(paths).ToList();
                    foreach (var path in each)
                    {
                        Node addr = n;
                        if (path != null)
                            foreach (var x in AddressLoads(_body, n, path, b)) { b.Code.Insert(++i, x); _byId[x.Id] = x; addr = x; }
                        var t = TakeNode(kc, addr, b);
                        b.Code.Insert(++i, t);
                        _takes ??= new();
                        if (!_takes.TryGetValue(n, out var tl)) _takes[n] = tl = [];
                        tl.Add(t);
                        Takes++;
                    }
                    InsertPendingOut(b, ref i);
                    if (s_takeDump && paths != null) lock (s_takeCallees) { var key = (n.X?.ToString() ?? n.Op.ToString()) + (_ctx.FinalRound ? "" : " (not final)"); s_takeCallees[key] = s_takeCallees.GetValueOrDefault(key) + 1; }
                }
        }

        Dictionary<Node, List<Node>>? _takes;
        /// <summary>The out parameters' takes of a byref-like local's address (the local's bases from there on), and the
        /// nodes of the call being handled still to insert.</summary>
        List<(Node Take, int Slot)>? _outTakes;
        List<Node>? _pendingOut;

        HashSet<Node>? _outTakeSet;
        bool IsOutTake(Node x) => _outTakes != null && (_outTakeSet ??= _outTakes.Select(t => t.Take).ToHashSet()).Contains(x);

        Node TakeNode((MethodDesc Hold, MethodDesc Take) kc, Node addr, Block b)
        {
            var t = new Node
            {
                Op = Opc.Call, Sub = (byte)CallKind.Direct, Kind = VK.Ref, SType = StackType.ObjRef, Type = _ctx.Method.Context.GetWellKnownType(WellKnownType.Object),
                X = kc.Take, A = [addr], Block = b, Id = _body.NextId(),
            };
            MarkInserted(t);
            _byId[t.Id] = t;
            _kind[t] = OwnKind.Owned;
            _variant[t] = Variant.Entry;
            return t;
        }

        /// <summary>The type of calli operand k (the function pointer last; an instance signature's this first, not an out parameter here).</summary>
        static TypeDesc? SigParam(MethodSignature ms, int k)
        {
            if (!ms.IsStatic) k--;
            return k >= 0 && k < ms.Length ? ms[k] : null;
        }

        void InsertPendingOut(Block b, ref int i)
        {
            if (_pendingOut == null) return;
            foreach (var x in _pendingOut) b.Code.Insert(++i, x);
            _pendingOut = null;
        }

        /// <summary>The out parameters a call's callee may hold keepers of (OutKeeps), descending: the operand's index, the
        /// pointer (null: a constructor's new value, the call's own result) and its addresses. A target not known here
        /// (calli, a delegate) may hold every out parameter of its signature.</summary>
        List<(int K, Node? Q, List<FieldDesc[]> Paths)>? OutTakes(Node n)
        {
            if (n.Op is not (Opc.Call or Opc.CallI or Opc.NewObj) || IsInserted(n) || s_noReplaceableKeep) return null;
            var sol = _ctx.Solution;
            IEnumerable<int> ps;
            MethodDesc? sig = n.X as MethodDesc;
            if (n.Op == Opc.CallI || sig != null && sig.OwningType.IsDelegate && sig.GetName() == "Invoke")
            {
                if (n.X is not MethodDesc && n.X is not MethodSignature) return null;
                var all = new List<int>();
                for (int k = 0; k < n.A.Length; k++)
                {
                    TypeDesc? pt = n.X is MethodSignature ms ? SigParam(ms, k) : ParamType(sig!, Signatures.ParamOf(n, k));
                    if (OutParam(pt)) all.Add(n.Op == Opc.NewObj ? k + 1 : k);
                }
                ps = all;
            }
            else if (sig == null) return null;
            else if (n.Op == Opc.NewObj || n.Sub == (byte)CallKind.Direct) ps = OutKeeps(sol, sig);
            else ps = CalleeOutKeeps(sol, sig);
            List<(int, Node?, List<FieldDesc[]>)>? r = null;
            foreach (int p in ps.Distinct().OrderByDescending(x => x))
            {
                Node? q; TypeDesc? pointee;
                if (n.Op == Opc.NewObj)
                {
                    if (p == 0) { if (!Ownership.ByRefLike(n)) continue; q = null; pointee = n.Type; }
                    else { if (p - 1 >= n.A.Length) continue; q = n.A[p - 1]; pointee = sig != null && ParamType(sig, p) is ByRefType bt ? bt.ParameterType : null; }
                }
                else
                {
                    if (p >= n.A.Length) continue;
                    q = n.A[p];
                    pointee = n.X is MethodSignature ms2 ? (SigParam(ms2, p) as ByRefType)?.ParameterType : ParamType(sig!, p) is ByRefType bt2 ? bt2.ParameterType : null;
                }
                if (q != null && q.Kind != VK.Ptr) continue;
                if (TakeFields(pointee) is not { Count: > 0 } paths) continue;
                (r ??= []).Add((p, q, paths));
            }
            return r;
        }

        /// <summary>A keeper's take is a base of its call's result, but not at the take itself or at the read of the
        /// result's address it takes with (those come before it is made); nor is any value at its own definition.</summary>
        bool Skip(Node k, Node user) => k == user || IsInserted(user) && IsInserted(k) && k.X == _keeper?.Take;

        // ---- bases (Ownership.FindBases, with phis followed and keepers added)

        void FindBases()
        {
            var varBases = new Dictionary<int, HashSet<Node>>();
            // (an out parameter's take after a call given a local's address: a base of the local from there on, 7.4)
            if (_outTakes != null)
                foreach (var (t, slot) in _outTakes) { if (!varBases.TryGetValue(slot, out var set)) varBases[slot] = set = []; set.Add(t); }
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (var b in _body.Blocks)
                {
                    // (7.3: a phi of addresses has its inputs' bases)
                    foreach (var phi in b.Phis)
                    {
                        if (IsRef(phi)) continue;
                        List<Node>? l = null;
                        foreach (var a in phi.A) if (_bases.TryGetValue(a, out var ab)) (l ??= []).AddRange(ab);
                        if (l != null) changed |= SetBases(phi, l);
                    }
                    foreach (var n in b.Code)
                    {
                        List<Node>? l = null;
                        foreach (var (slot, x) in Ownership.ByRefLikeLocalWrites(_body, n))
                        {
                            if (IsInserted(n)) break;
                            IEnumerable<Node> kept = IsRef(x) ? (IsTrivial(x) ? [] : [x]) : _bases.TryGetValue(x, out var xb) ? xb : [];
                            foreach (var y in kept)
                            {
                                if (!varBases.TryGetValue(slot, out var set)) varBases[slot] = set = [];
                                changed |= set.Add(y);
                            }
                        }
                        if (n.Op == Opc.VarSt && n.A.Length > 0 && _bases.TryGetValue(n.A[0], out var sb))
                        {
                            if (!varBases.TryGetValue((int)n.I, out var set)) varBases[(int)n.I] = set = [];
                            foreach (var x in sb) changed |= set.Add(x);
                            continue;
                        }
                        // (only what a store that can reach here put in the variable: a value made on another path is
                        // not in it, and a release of it here would release a value never made, BigInteger's span ctor)
                        // (an out parameter's take is not a base of a read before it in its own block: the call's own
                        // operand, the address it is taken with)
                        if (n.Op is Opc.LocA or Opc.VarLd) { if (varBases.TryGetValue((int)n.I, out var vb)) l = vb.Where(x => (x.Block == null || Reaches(x.Block, b)) && !(x.Block == b && IsOutTake(x) && b.Code.IndexOf(x) > b.Code.IndexOf(n))).OrderBy(x => x.Id).ToList(); }
                        else if (Ownership.Derives(n) && !IsInserted(n))
                            foreach (var a in n.A)
                            {
                                // (a struct with references is a base too: a span made from an ArraySegment points into
                                // the array the segment holds; the naive plan followed references only)
                                if (IsRef(a) && !IsTrivial(a)) (l ??= []).Add(a);
                                else if (_bases.TryGetValue(a, out var ab)) (l ??= []).AddRange(ab);
                            }
                        if (_takes != null && _takes.TryGetValue(n, out var t)) (l ??= []).AddRange(t);
                        if (_reloads != null && _reloads.TryGetValue(n, out var rl)) (l ??= []).Add(rl);
                        if (l == null) continue;
                        changed |= SetBases(n, l);
                    }
                }
            }
        }

        // the blocks from which a block can be reached (control flow, a finally's end to its leave targets, a try's
        // blocks to its handlers)
        Dictionary<Block, HashSet<Block>>? _reachedFrom;
        Dictionary<Block, List<Block>>? _flowPreds;
        bool Reaches(Block from, Block to)
        {
            if (from == to) return true;
            _reachedFrom ??= [];
            if (!_reachedFrom.TryGetValue(to, out var set))
            {
                if (_flowPreds == null)
                {
                    _flowPreds = _body.Blocks.ToDictionary(x => x, _ => new List<Block>());
                    var ends = Ownership.FinallyEnds(_body);
                    foreach (var x in _body.Blocks)
                        foreach (var s in x.Succs.Concat(ends.GetValueOrDefault(x) ?? []).Concat(Ownership.ExceptionSuccs(x)))
                            if (_flowPreds.TryGetValue(s, out var ps)) ps.Add(x);
                }
                set = [];
                var work = new Stack<Block>(); work.Push(to);
                while (work.Count > 0) foreach (var p in _flowPreds.GetValueOrDefault(work.Pop()) ?? []) if (set.Add(p)) work.Push(p);
                _reachedFrom[to] = set;
            }
            return set.Contains(from);
        }

        bool SetBases(Node n, List<Node> l)
        {
            var d = l.Distinct().ToList();
            if (_bases.TryGetValue(n, out var old) && old.Count == d.Count && old.ToHashSet().SetEquals(d)) return false;
            if (old != null) d = old.Concat(d).Distinct().ToList();
            _bases[n] = d;
            return true;
        }

        // ---- liveness (Ownership.Liveness over the Owned values, through Keep)

        void Liveness()
        {
            var ends = Ownership.FinallyEnds(_body);
            foreach (var b in _body.Blocks) { _liveIn[b] = []; _liveOut[b] = []; }
            var exc = _body.Blocks.ToDictionary(b => b, b => Ownership.ExceptionSuccs(b).ToList());
            var keepOf = new Dictionary<Node, List<Node>>();
            List<Node> K(Node a) => keepOf.TryGetValue(a, out var l) ? l : keepOf[a] = Keep(a).ToList();
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int bi = _body.Blocks.Count - 1; bi >= 0; bi--)
                {
                    var b = _body.Blocks[bi];
                    var outSet = new HashSet<Node>();
                    foreach (var s in b.Succs.Concat(ends.GetValueOrDefault(b) ?? []).Concat(exc[b]))
                    {
                        foreach (var v in _liveIn[s]) outSet.Add(v);
                        if (b.Succs.Contains(s))
                        {
                            int pi = s.Preds.IndexOf(b);
                            if (pi >= 0) foreach (var phi in s.Phis) foreach (var k in K(phi.A[pi])) outSet.Add(k);
                        }
                    }
                    var live = new HashSet<Node>(outSet);
                    for (int i = b.Code.Count - 1; i >= 0; i--)
                    {
                        var n = b.Code[i];
                        live.Remove(n);
                        foreach (var a in n.A) foreach (var k in K(a)) if (!Skip(k, n)) live.Add(k);
                    }
                    foreach (var phi in b.Phis) live.Remove(phi);
                    if (!outSet.SetEquals(_liveOut[b])) { _liveOut[b] = outSet; changed = true; }
                    if (!live.SetEquals(_liveIn[b])) { _liveIn[b] = live; changed = true; }
                }
            }
        }

        // ---- insertion (Ownership.Insert, by kind)

        Node Count(Opc op, Node v, Block b, RcCategory c)
        {
            var n = new Node { Op = op, Kind = VK.Void, A = [v], Block = b, Id = _body.NextId(), ILOffset = -1 };
            _cat[n] = c;
            return n;
        }

        /// <summary>Operand j of n takes a count (a store of it); a return in a borrowed-return entry takes none.</summary>
        bool Consumes(Node n, int j) => Ownership.Consumes(n, j) && !(n.Op == Opc.Ret && _ctx.Entry.Kind == VariantKind.BorrowReturn);

        void Insert(Block b)
        {
            var live = new HashSet<Node>(_liveOut[b]);
            if (b.Succs.Distinct().Count() == 1 && b.Succs[0].Phis.Count > 0)
            {
                var s = b.Succs[0];
                int pi = s.Preds.IndexOf(b);
                var liveOn = new HashSet<Node>(_liveIn[s]);
                foreach (var phi in s.Phis)
                {
                    var v = phi.A[pi];
                    // (a null or a literal gives the phi a count it never needs: no retain on the edge, shift 2's arm
                    // counts. IL2WASM_NO_ARM_COUNTS=1: retained as before)
                    if (IsRef(v) && IsTrivial(v) && Owned(phi) && !s_noArmCounts) { _phiMoves.Add((phi, pi)); continue; }
                    // (IL2WASM_TAKES_BREAK=1: an arm-counted phi's borrowed input is not counted either, so the store holds
                    // a count nobody took: the negative tests' use after free)
                    if (Moves.Break && IsRef(v) && _armPhis.Contains(phi) && KindOf(v) == OwnKind.Guaranteed) { _phiMoves.Add((phi, pi)); continue; }
                    if (!IsRef(v) || !Owned(v) || !Owned(phi)) continue;
                    if (!liveOn.Contains(v)) { _phiMoves.Add((phi, pi)); liveOn.Add(v); }
                }
                // (what a phi copies lives through the copy: a value counted again is released at the successor's
                // entry if nothing else needs it there; a moved one is consumed by the copy)
                foreach (var phi in s.Phis) live.UnionWith(Keep(phi.A[pi]));
            }
            var code = b.Code;
            var output = new List<Node>(code.Count * 2);
            // (the releases a node's operands get at their last use wait until the node's value has been used: until
            // the last node of the block its value reaches through the nodes that use it, so the expression it is part
            // of is complete. A release can run a finalizer, and the code a finalizer runs must not see a statement
            // half done: in `id = task.Id` the task's last use is get_Id, and its exception holder's finalizer raised
            // UnobservedTaskException before the store to id. Never past a terminator)
            var settle = new int[code.Count];
            for (int i = code.Count - 1; i >= 0; i--)
            {
                var n = code[i];
                settle[i] = i;
                if (n.IsTerminator || n.Kind == VK.Void) continue;
                for (int j = i + 1; j < code.Count; j++)
                    if (!code[j].IsTerminator && System.Array.IndexOf(code[j].A, n) >= 0) settle[i] = System.Math.Max(settle[i], settle[j]);
            }
            var afters = new List<Node>[code.Count];
            var befores = new List<Node>[code.Count];
            for (int i = code.Count - 1; i >= 0; i--)
            {
                var n = code[i];
                var after = new List<Node>();
                var before = new List<Node>();
                if (Owned(n) && !live.Contains(n) && !n.IsTerminator)
                    after.Add(Count(Opc.Release, n, b, n.Op is Opc.Call or Opc.NewObj or Opc.CallI ? RcCategory.Result : RcCategory.Generic));
                live.Remove(n);
                bool call = n.Op is Opc.Call or Opc.NewObj or Opc.CallI && !IsInserted(n);
                var variant = _variant.GetValueOrDefault(n);
                ArgConv[]? conv = call ? new ArgConv[n.A.Length] : null;
                // (the Owned values the operands keep through a borrow or an address: not moved at this operation)
                var through = new HashSet<Node>();
                foreach (var a in n.A) foreach (var k in Keep(a)) if (k != a && !Skip(k, n)) through.Add(k);
                List<Node>? kept = null;
                var seen = new HashSet<Node>();
                for (int k = 0; k < n.A.Length; k++)
                {
                    var v = n.A[k];
                    if (!IsRef(v) || !seen.Add(v)) continue;
                    var kind = KindOf(v);
                    if (kind == OwnKind.Trivial)
                    {
                        // (nothing to count: a store of a literal or null takes no retain)
                        for (int j = k; j < n.A.Length; j++) if (n.A[j] == v && Consumes(n, j)) n.Moves |= 1u << j;
                        continue;
                    }
                    bool lastUse = kind == OwnKind.Owned && !live.Contains(v);
                    // (kept through another operand, a borrow or an address of it: released after, never moved in)
                    bool movable = lastUse && !through.Contains(v);
                    bool moved = false;
                    for (int j = k; j < n.A.Length; j++)
                    {
                        if (n.A[j] != v) continue;
                        if (call && conv != null)
                        {
                            bool owns = DirectSite(n) && Owns(variant, ParamOf(n, j));
                            if (owns && movable && !moved) { conv[j] = ArgConv.HandOver; n.Moves |= 1u << j; moved = true; }
                            else conv[j] = owns ? ArgConv.KeepAlive : ArgConv.Lend;
                            continue;
                        }
                        if (!Consumes(n, j) || kind != OwnKind.Owned) continue;
                        if (movable && !moved) { n.Moves |= 1u << j; moved = true; }
                    }
                    if (lastUse && !moved)
                    {
                        // (a return in a borrowed-return entry: the value must be a borrow; an Owned one cannot be
                        // released before the return that reads it, so it is left to the verifier to reject)
                        if (n.Op == Opc.Ret) _keeps.Add(v);
                        else after.Add(Count(Opc.Release, v, b, call ? RcCategory.ArgAfterCall : RcCategory.Generic));
                    }
                    // (a borrow's root is not live yet here: the loop below gives it its release at this, its last use)
                    if (kind == OwnKind.Owned) live.Add(v);
                }
                // (a borrow's root and an address's objects: their last use is this one too)
                for (int k = 0; k < n.A.Length; k++)
                {
                    var a = n.A[k];
                    foreach (var v in Keep(a))
                    {
                        // (a keeper taken after a call is a base of the call's result, but not of its own take)
                        if (v == a || Skip(v, n) || !seen.Add(v)) continue;
                        if (!live.Contains(v))
                        {
                            if (n.Op == Opc.Ret && !IsRef(a) && KeepCase(v, a)) (kept ??= []).Add(v);
                            else (n.IsTerminator ? before : after).Add(Count(Opc.Release, v, b, RcCategory.Generic));
                        }
                        live.Add(v);
                    }
                }
                // (an address into an object read from a place its holder may write again: held for the caller too, 7.4)
                if (kept == null && n.Op == Opc.Ret && n.A.Length == 1 && !IsRef(n.A[0]) && _bases.TryGetValue(n.A[0], out var rb)
                    && ReloadPath(_ctx.Solution, _ctx.Method) == null && rb.Any(x => x.Kind == VK.Ref && Replaceable(_ctx.Solution, x))) kept = [];
                // (a function that holds its out parameters' addresses holds its returned ones on every return: the caller's takes match one for one)
                if (kept == null && _outKeeps.Length > 0 && n.Op == Opc.Ret && n.A.Length == 1 && !IsRef(n.A[0])) kept = [];
                if (kept != null) Keeper(n, kept, b, before);
                if (n.Op == Opc.Ret && _outKeeps.Length > 0) OutHolds(b, before);
                if (conv != null) _args[n] = conv;
                afters[i] = after;
                befores[i] = before;
            }
            var waiting = new List<Node>?[code.Count];
            for (int i = 0; i < code.Count; i++)
            {
                if (settle[i] == i) continue;
                // (the node's own value, unused, goes at once; its operands' wait)
                var n = code[i];
                (waiting[settle[i]] ??= []).AddRange(afters[i].Where(r => r.A[0] != n));
                afters[i] = afters[i].Where(r => r.A[0] == n).ToList();
            }
            var inOrder = new List<Node>(code.Count * 2);
            for (int i = 0; i < code.Count; i++)
            {
                inOrder.AddRange(befores[i]);
                inOrder.Add(code[i]);
                inOrder.AddRange(afters[i]);
                if (waiting[i] is { } w) inOrder.AddRange(w);
            }
            // at the block's entry: what a predecessor (or, for a handler, its try) may hold that is dead here
            var dead = new HashSet<Node>();
            foreach (var p in b.Preds) foreach (var v in _liveOut[p]) dead.Add(v);
            bool handler = false;
            if (b.Preds.Count == 0 && b != _body.Blocks[0])
                foreach (var r in _body.Regions)
                    // (a filter's entry releases nothing of its try: the try's values are the handler's to release when
                    // the filter takes the exception, the function's cleanup when it does not; a filter releasing them
                    // here released them twice, and, as a function of its own, released the frame base)
                    if (r.Entry == b && r.IsHandler && r.Kind != RegionKind.Filter)
                    {
                        handler = true;
                        foreach (var tb in Ownership.BlocksWithin(r.Try!).Concat(r.Filter != null && r.Filter != r ? Ownership.BlocksWithin(r.Filter) : []))
                        {
                            foreach (var v in _liveIn[tb]) dead.Add(v);
                            foreach (var n in tb.Phis.Concat(tb.Code)) if (Owned(n)) dead.Add(n);
                        }
                    }
            dead.ExceptWith(_liveIn[b]);
            foreach (var phi in b.Phis) dead.Remove(phi);
            // (a phi nothing uses: its count, moved or copied in, goes at once; the naive plan left it, a leak per pass)
            foreach (var phi in b.Phis) if (Owned(phi) && !live.Contains(phi)) dead.Add(phi);
            foreach (var v in dead.OrderBy(v => v.Id)) output.Add(Count(Opc.Release, v, b, handler ? RcCategory.Unwind : RcCategory.Generic));
            output.Reverse();
            output.AddRange(inOrder);
            // (a handler's caught value comes first, before what its entry releases)
            int cv = output.FindIndex(n => n.Op == Opc.CatchVal);
            if (cv > 0) { var c = output[cv]; output.RemoveAt(cv); output.Insert(0, c); }
            code.Clear();
            code.AddRange(output);
        }

        /// <summary>A returned address's object that only this function holds (it made it, a call gave it, the caller
        /// handed it over): released here, the caller would get freed memory (Ownership.cs's keep).</summary>
        bool KeepCase(Node v, Node addr)
        {
            if (addr.Kind == VK.Ptr && addr.Type is not ByRefType) return false;
            // (a parameter handed over is this function's alone; one counted on entry, the naive convention, its caller holds too)
            if (v.Op == Opc.Arg) return _conv != null;
            // (a read along the chain callers reload: ReloadPath proved nothing this function does writes it, so the
            // field still holds the object at the return)
            if (OnReloadChain(v)) return false;
            return !HeldElsewhere(v, new HashSet<Node>());
        }

        bool OnReloadChain(Node v)
        {
            if (ReloadPath(_ctx.Solution, _ctx.Method) is not { } path) return false;
            for (int i = path.Steps.Length - 1; i >= 0; i--)
            {
                if (v.Op != Opc.LdFld || v.A.Length != 1 || !Equals(v.X, path.Steps[i])) return false;
                v = v.A[0];
            }
            return v.Op == Opc.Arg && v.I == path.Arg;
        }

        static bool HeldElsewhere(Node v, HashSet<Node> seen)
        {
            if (Ownership.HeldElsewhere(v)) return true;
            if (v.Op == Opc.Phi && seen.Add(v)) return v.A.All(a => !IsRef(a) || IsTrivial(a) || HeldElsewhere(a, seen));
            return false;
        }

        /// <summary>The keeper (7.4): the object the returned address points into goes to the caller (Rt.ReturnKeepers.Hold
        /// counts it, found from the address itself, until the caller's ReturnKeepers.Take), then this function's own counts go
        /// as usual: one hold per return, whichever of the bases it turns out to be; where the protocol does not reach,
        /// the naive keep.</summary>
        void Keeper(Node ret, List<Node> kept, Block b, List<Node> before)
        {
            var a = ret.A[0];
            var paths = TakeFields(a);
            if (!_mayKeep || _keeper is not { } kc || paths == null)
            {
                foreach (var v in kept) { _keeps.Add(v); MissedKeepers++; }
                if (s_stats) lock (s_missed) s_missed.Add(_ctx.Method + (_keeper == null ? " (no keeper calls)" : !_mayKeep ? " (not MayKeep)" : " (no address field)"));
                return;
            }
            // (in the order they run, before the return: the hold, then the releases)
            var hold = new List<Node>();
            // (a byref-like struct with several addresses: one hold each, in field order)
            if (paths.Count > 1)
            {
                foreach (var path in paths)
                {
                    var loads = AddressLoads(_body, a, path, b);
                    hold.AddRange(loads);
                    var hp = new Node { Op = Opc.Call, Sub = (byte)CallKind.Direct, Kind = VK.Void, X = kc.Hold, A = [loads[^1]], Block = b, Id = _body.NextId(), ILOffset = -1 };
                    MarkInserted(hp);
                    hold.Add(hp);
                }
                before.InsertRange(0, hold);
                foreach (var v in kept) before.Add(Count(Opc.Release, v, b, RcCategory.Generic));
                Keepers++;
                return;
            }
            Node addr = a;
            if (paths.Count == 1)
            {
                var loads = AddressLoads(_body, a, paths[0], b);
                hold.AddRange(loads);
                addr = loads[^1];
            }
            // (one kept base, a reference: its own count is moved into the hold, which keeps it when the address points
            // into it; no count is taken and none let go: HoldFrom)
            if (kept.Count == 1 && kept[0].Kind == VK.Ref && HoldFromCall(_ctx.Method.Context) is { } hf)
            {
                var hm = new Node { Op = Opc.Call, Sub = (byte)CallKind.Direct, Kind = VK.Void, X = hf, A = [addr, kept[0]], Block = b, Id = _body.NextId(), ILOffset = -1, Moves = 1u << 1 };
                MarkInserted(hm);
                hold.Add(hm);
                before.InsertRange(0, hold);
                Keepers++; MovedKeepers++;
                return;
            }
            var h = new Node { Op = Opc.Call, Sub = (byte)CallKind.Direct, Kind = VK.Void, X = kc.Hold, A = [addr], Block = b, Id = _body.NextId(), ILOffset = -1 };
            MarkInserted(h);
            hold.Add(h);
            before.InsertRange(0, hold);
            foreach (var v in kept) before.Add(Count(Opc.Release, v, b, RcCategory.Generic));
            Keepers++;
        }

        /// <summary>The out parameters' keepers (7.4, OutKeeps): before the return's own holds, each address in what an out
        /// parameter points to is held, parameters ascending, addresses in field order.</summary>
        void OutHolds(Block b, List<Node> before)
        {
            if (_keeper is not { } kc) return;
            var hold = new List<Node>();
            foreach (int i in _outKeeps)
            {
                var p = _body.Args.FirstOrDefault(a => a.I == i);
                if (p == null || p.Type is not ByRefType bt || TakeFields(bt.ParameterType) is not { } paths) continue;
                foreach (var path in paths)
                {
                    var loads = AddressLoads(_body, p, path, b);
                    hold.AddRange(loads);
                    var h = new Node { Op = Opc.Call, Sub = (byte)CallKind.Direct, Kind = VK.Void, X = kc.Hold, A = [loads[^1]], Block = b, Id = _body.NextId(), ILOffset = -1 };
                    MarkInserted(h);
                    hold.Add(h);
                }
            }
            before.InsertRange(0, hold);
            if (hold.Count > 0) Keepers++;
        }

        void EntryRetains()
        {
            // (a method outside the solution: its parameters are counted on entry, right after each one)
            if (_conv != null) return;
            var entry = _body.Blocks[0];
            foreach (var a in _body.Args)
                if (IsRef(a) && Owned(a)) entry.Code.Insert(entry.Code.IndexOf(a) + 1, Count(Opc.Retain, a, entry, RcCategory.Naive));
        }

        /// <summary>The reference variables never read whose stores hold no count of their own (IL2WASM_NO_DEAD_VARS=1:
        /// none): a store of a lent parameter into a variable nothing reads keeps nothing alive the caller does not.</summary>
        void DeadVars(HashSet<int> dead)
        {
            if (s_noDeadVars) return;
            var read = new HashSet<int>();
            var stored = new Dictionary<int, bool>();
            foreach (var b in _body.Blocks)
                foreach (var n in b.Phis.Concat(b.Code))
                {
                    if (n.Op is Opc.VarLd or Opc.LocA) read.Add((int)n.I);
                    else if (n.Op == Opc.VarSt && n.A.Length > 0)
                    {
                        int slot = (int)n.I;
                        // (a lent parameter lives through the call: what the pinned address points into stays; a borrow of a
                        // field could flip while the raw pointer, which no borrow tracks, is still in use)
                        var x = n.A[0];
                        bool borrowed = x.Kind == VK.Ref && (n.Moves & 1) == 0 && (IsTrivial(x) || KindOf(x) == OwnKind.Trivial || x.Op == Opc.Arg && KindOf(x) == OwnKind.Guaranteed);
                        stored[slot] = (stored.TryGetValue(slot, out var all) ? all : true) && borrowed;
                    }
                }
            foreach (var (slot, borrowedOnly) in stored)
                if (borrowedOnly && !read.Contains(slot) && slot < _body.Vars.Count && _body.Vars[slot].Kind == VK.Ref && _body.Vars[slot].ArgIndex < 0) dead.Add(slot);
        }

        MethodPlan Result()
        {
            var counted = new List<Node>();
            foreach (var b in _body.Blocks)
            {
                foreach (var n in b.Phis) if (IsRef(n) && KindOf(n) != OwnKind.Guaranteed) counted.Add(n);
                foreach (var n in b.Code) if (IsRef(n) && KindOf(n) != OwnKind.Guaranteed) counted.Add(n);
            }
            var plan = new MethodPlan(_body, counted, _phiMoves, _bases) { Entry = _ctx.Entry };
            DeadVars(plan.DeadVars);
            foreach (var (n, k) in _kind)
                plan.Own[n] = k switch { OwnKind.Guaranteed => OwnFact.Borrowed(_path[n]), OwnKind.Trivial => OwnFact.Trivial, _ => OwnFact.Owned };
            foreach (var (n, c) in _args) plan.Args[n] = c;
            foreach (var (n, v) in _variant) if (v != Variant.Entry) plan.Callees[n] = v;
            foreach (var (n, c) in _cat) plan.Categories[n] = c;
            // (5.3's Init: a store into an object only this code knows, whose field is still null)
            foreach (var n in _init) plan.Stores[n] = StoreKind.Init;
            // (2.4's takes: the load keeps the slot's count, the overwrite releases nothing)
            foreach (var (l, s2) in _slotTakes) { plan.Loads[l] = LoadKind.Take; plan.Stores[s2] = StoreKind.InitAfterTake; }
            // (2.3's FrameOwned: an object nothing outside this frame can reach)
            foreach (var n in FrameObjects.Find(_ctx)) plan.Allocs[n] = AllocKind.FrameOwned;
            if (_keeps.Count > 0) KnownKeeps.AddOrUpdate(_body, _keeps);
            else KnownKeeps.Remove(_body);
            return plan;
        }
    }
}
