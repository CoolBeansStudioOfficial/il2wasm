#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Shift 2's moves (docs/design/SHIFT-2.md 2.4, 3.2, 5.3): takes, planned by Plan.cs, lowered by
/// FunctionLowering.Plan.cs, checked by Verify.cs (check 10).
///
/// A take is a counted load L of a slot (a static, a field of a container value, an element at an index value) whose
/// slot is overwritten by a store S2 before anything can see the slot again: L's value holds the slot's count
/// (MethodPlan.Loads[L] = Take: no retain) and S2 releases nothing (Stores[S2] = InitAfterTake). Between L and S2 the
/// slot points at an object whose count L holds, so nothing there may read the slot, call anything, or throw: on an
/// exception the slot would keep an object the unwinding releases (a use after free). That is the window rule
/// (<see cref="Window"/>): every operation strictly between L and S2, in one block, is one that cannot throw, or a store
/// of L into a fresh object at an initializing store; S2 itself cannot throw (the same container value, index value or
/// static as L, which did not throw; an element store of null only).
///
/// Frames bigdrop's push-front (`it = new Item { Next = s_world, ... }; ...; s_world = it`) has calls, allocations and
/// bounds checks between the load and the overwrite, so <see cref="Prepare"/> first makes such a window: for a borrowed
/// load L whose only use is a store S1 `F.g = L` into an object F made in this body and not yet escaped, and an
/// overwrite S2 of L's slot that every path from S1 reaches with no write of the slot's key between (stores, callees'
/// Mods and release effects), S1 moves to just before S2 and stores a new load L' of the same slot. L' cannot throw
/// where L did not and nothing wrote the slot; L stays where it was (its null check, bounds check and class
/// initialization keep their place), with no use. F is unreachable until S2, so nothing can observe the move.
///
/// The shape's detection is the core's (BodyOwners.TakeOverwrite); while the core answers Top (its stub, or
/// IL2WASM_NO_OWNERS=1), <see cref="Find"/> detects it locally with the window rule alone. Takes on a slot another
/// thread may reach are not planned (R3, 5.7).
///
/// Switches: IL2WASM_NO_TAKES=1: no take and no rewrite (the plan as before). IL2WASM_TAKES_BREAK=1, the negative tests'
/// switch: no rewrite and no window rule (a load overwritten later on its line is a take whatever is between: a throw
/// between frees what the slot still holds), the line followed through a conditional branch's first target (an
/// overwrite on one path only), and the take's load still takes its count (one count too many: a leak at exit).</summary>
public static class Moves
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_TAKES") == "1";
    public static readonly bool Break = Environment.GetEnvironmentVariable("IL2WASM_TAKES_BREAK") == "1";

    /// <summary>Counters for IL2WASM_PLAN_STATS (all plans of the process).</summary>
    public static int Rewrites, Found;

    /// <summary>IL2WASM_TAKES_TRACE=1: each take found, and each load with an overwrite that is not one with the reason, on
    /// stderr (the final round's plans).</summary>
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_TAKES_TRACE") == "1";
    static void Trace(PlanContext ctx, Node l, string what) { if (s_trace) Console.Error.WriteLine($"takes: {ctx.Method} {l.Op} #{l.Id} {l.X}: {what}"); }

    // ------------------------------------------------------------------ slots

    /// <summary>A counted load of a heap slot a take can move out of.</summary>
    internal static bool IsSlotLoad(Node n) => n.Kind == VK.Ref && n.Op switch
    {
        Opc.LdSFld => n.X is FieldDesc f && !f.IsLiteral && !f.HasRva,
        Opc.LdFld => n.A.Length == 1 && n.A[0].Kind == VK.Ref && n.X is FieldDesc,
        Opc.LdElem => n.A.Length == 2,
        _ => false,
    };

    /// <summary>The store writes the slot the load read: the same static, the same field of the same container value, the
    /// same element (array value and index value) of a reference element type.</summary>
    internal static bool SameSlot(Node load, Node store) => load.Op switch
    {
        Opc.LdSFld => store.Op == Opc.StSFld && store.X == load.X && store.A.Length == 1,
        Opc.LdFld => store.Op == Opc.StFld && store.X == load.X && store.A.Length == 2 && store.A[0] == load.A[0],
        Opc.LdElem => store.Op == Opc.StElem && store.A.Length == 3 && store.A[0] == load.A[0] && SameValue(store.A[1], load.A[1])
            && store.A[2].Kind == VK.Ref,
        _ => false,
    };

    /// <summary>Two index values are equal: the same node, equal constants, or a field read that gives what the last store of
    /// that field of the same object in its block put there (`_items[--_size]` then `_items[_size] = null`).</summary>
    internal static bool SameValue(Node a, Node b) =>
        a == b || a.Op == Opc.Const && b.Op == Opc.Const && a.Kind == b.Kind && a.I == b.I || Forwarded(b) == a || Forwarded(a) == b;

    static Node? Forwarded(Node b)
    {
        if (b.Op != Opc.LdFld || b.Kind == VK.Ref || b.Kind == VK.Struct || b.Volatile || b.A.Length != 1 || b.Block == null) return null;
        var code = b.Block.Code;
        for (int k = code.IndexOf(b) - 1; k >= 0; k--)
        {
            var n = code[k];
            if (n.Op == Opc.StFld && n.X == b.X) return n.A[0] == b.A[0] ? n.A[1] : null;
            if (n.Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.StInd or Opc.CpBlk or Opc.InitBlk || n.Op == Opc.InitObj && n.A[0].Op != Opc.LocA || n.Op == Opc.LdFldA && n.X == b.X) return null;
        }
        return null;
    }

    /// <summary>The value stored is null: a null, or a variable's read whose last write before it in the window is an
    /// InitObj of the variable's address (`default(T)` of a reference T).</summary>
    static bool KnownNull(Node v, List<Node> before)
    {
        if (Plan.IsTrivial(v)) return v.Op == Opc.LdNull || v.Op == Opc.Const && v.I == 0;
        if (v.Op != Opc.VarLd) return false;
        for (int k = before.Count - 1; k >= 0; k--)
        {
            var n = before[k];
            if (n.Op == Opc.InitObj && n.A[0].Op == Opc.LocA && n.A[0].I == v.I) return true;
            if (n.Op is Opc.VarSt or Opc.LocA && n.I == v.I) { if (n.Op == Opc.LocA && k + 1 < before.Count && before[k + 1].Op == Opc.InitObj && before[k + 1].A[0] == n) continue; return false; }
        }
        return false;
    }

    /// <summary>The operations after the load in program order along its straight line: the rest of its block, then, while
    /// the block ends in an unconditional branch to a block it alone enters (same try region, no phi), that block.</summary>
    internal static IEnumerable<Node> After(Node load)
    {
        var b = load.Block;
        int k = b.Code.IndexOf(load) + 1;
        for (int guard = 0; guard < 16; guard++)
        {
            for (; k < b.Code.Count; k++) yield return b.Code[k];
            // (IL2WASM_TAKES_BREAK=1: through a conditional branch's first target too, and into a join)
            if (b.Code.Count == 0 || b.Succs.Count == 0 || !(b.Code[^1].Op == Opc.Br && b.Succs.Count == 1 || Break && b.Code[^1].Op == Opc.BrIf)) yield break;
            var s = b.Succs[0];
            if (!Break && s.Preds.Count != 1 || s.Phis.Count > 0 || s.Region != b.Region || s == load.Block) yield break;
            b = s; k = 0;
        }
    }

    /// <summary>The operation may read the slot's key (a load or an address of the same static, field or element type).</summary>
    static bool ReadsKey(Node load, Node n) => load.Op switch
    {
        Opc.LdSFld => n.Op is Opc.LdSFld or Opc.LdSFldA && n.X == load.X,
        Opc.LdFld => n.Op is Opc.LdFld or Opc.LdFldA && n.X == load.X,
        Opc.LdElem => n.Op is Opc.LdElem or Opc.LdElemA && (n.Kind == VK.Ref || n.Op == Opc.LdElemA),
        _ => true,
    };

    /// <summary>The operation may write the slot's key directly (a store of the same static or field, any reference element
    /// store for an element key, any store through an address).</summary>
    static bool WritesKey(Node load, Node n) => n.Op switch
    {
        Opc.StSFld => load.Op == Opc.LdSFld && n.X == load.X,
        Opc.StFld => load.Op == Opc.LdFld && n.X == load.X,
        Opc.StElem => load.Op == Opc.LdElem && n.A.Length == 3 && n.A[2].Kind is VK.Ref or VK.Struct,
        Opc.InitObj => n.A.Length == 0 || n.A[0].Op != Opc.LocA,
        Opc.StInd or Opc.CpBlk or Opc.InitBlk => true,
        Opc.LdObj => false,
        _ => false,
    };

    /// <summary>The slot's memory key id (-1: never interned, no summary names it).</summary>
    static int KeyOf(ProgramSolution sol, Node load) => load.Op switch
    {
        Opc.LdSFld => sol.Keys.IdOf(MemKey.Static((FieldDesc)load.X!)),
        Opc.LdFld => sol.Keys.IdOf(MemKey.Field((FieldDesc)load.X!)),
        _ => load.X is TypeDesc et ? sol.Keys.IdOf(MemKey.Elem(et)) : -2,
    };

    static MemKey MemKeyOf(Node load) => load.Op switch
    {
        Opc.LdSFld => MemKey.Static((FieldDesc)load.X!),
        Opc.LdFld => MemKey.Field((FieldDesc)load.X!),
        _ => MemKey.Elem((TypeDesc)load.X!),
    };

    /// <summary>The slot may be reached by another thread (R3): no take there.</summary>
    static bool Shared(PlanContext ctx, Node load)
    {
        if (!ctx.Threaded) return false;
        if (load.Op == Opc.LdElem && load.X is not TypeDesc) return true;
        return ctx.Solution.ThreadEscape.KeyMayBeShared(MemKeyOf(load));
    }

    /// <summary>The store is lowered as a plain counted store: no group link, no part protocol (a take's InitAfterTake and
    /// a move into a fresh object are only defined for those).</summary>
    static bool PlainStore(PlanContext ctx, Node st)
    {
        if (ctx.Solution.GroupFacts is not { } g) return true;
        var a = Adapter(g);
        if (a.Any && a.KindOf(ctx.Method, st) != StoreKind.Plain) return false;
        if (st.Op == Opc.StFld && st.X is FieldDesc f && a.AnyParts && (a.UpOfSlot(f) != null || a.SlotOfUp(f) != null || a.PartListOfSlot(f) != null || a.IsListUp(f))) return false;
        return true;
    }

    static readonly ConditionalWeakTable<GroupFacts, GroupFactsAdapter> s_adapters = new();
    static GroupFactsAdapter Adapter(GroupFacts g) { lock (s_adapters) return s_adapters.GetValue(g, x => new GroupFactsAdapter(x)); }

    // ------------------------------------------------------------------ the window rule

    /// <summary>The operation cannot raise an exception (and runs no code of the program's): constants, arithmetic without a
    /// check, comparisons, a variable's or a parameter's read, an address of a variable, branches. A store, a load of a
    /// field or an element, a call, an allocation may.</summary>
    internal static bool CannotThrow(Node n) => n.Op switch
    {
        Opc.Const or Opc.Arg or Opc.Phi or Opc.Select or Opc.Cmp or Opc.Un or Opc.LdNull or Opc.LdStr or Opc.LdToken or Opc.VarLd
            or Opc.LocA or Opc.SizeOf or Opc.Retain or Opc.LdFtn or Opc.Br or Opc.BrIf or Opc.Switch or Opc.Unreachable => true,
        Opc.InitObj => n.A.Length == 1 && n.A[0].Op == Opc.LocA,
        Opc.Bin => !(n.Ovf || (BinOp)n.Sub is BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn && n.Kind is VK.I32 or VK.I64),
        Opc.Conv => !n.Ovf,
        Opc.VarSt => n.A.Length > 0 && !Ownership.IsRef(n.A[0]),
        _ => false,
    };

    /// <summary>Why the load is not a take with this overwrite (null: it is one): 3.2's check 10 and the planner's rule. The
    /// overwrite comes later in the load's block; every operation strictly between cannot throw, or is a store of the load
    /// into an object made in this body at an initializing store (<paramref name="isInit"/>); nothing between reads the
    /// slot's key; the overwrite cannot throw. Releases between are of other values (the plan's), checked by the verifier's
    /// own flow.</summary>
    internal static string? Window(Node load, Node store, Func<Node, bool> isInit)
    {
        if (!IsSlotLoad(load)) return "not a counted load of a slot";
        if (!SameSlot(load, store)) return "the store writes another slot";
        if (store.A[^1] == load) return "the overwrite stores the loaded value itself";
        var before = new List<Node>();
        // (objects already dereferenced on the way here, in program order: a field read of one cannot fail its null check)
        var deref = new HashSet<Node>();
        foreach (var n in load.Block.Code.TakeWhile(x => x != load).Append(load))
            if (n.Op is Opc.LdFld or Opc.StFld or Opc.LdFldA or Opc.LdElem or Opc.StElem or Opc.LdLen && n.A.Length > 0) deref.Add(n.A[0]);
        foreach (var n in After(load))
        {
            if (n == store)
            {
                // (an element store of anything but null may fail its covariance check)
                if (store.Op == Opc.StElem && !KnownNull(store.A[2], before)) return "an element overwrite of a reference that may fail its type check";
                return null;
            }
            before.Add(n);
            if (n.Op is Opc.Retain or Opc.Release)
            {
                if (n.A.Length > 0 && n.A[0] == load) return "the loaded value is counted in the window";
                // (the plan's own releases of other values: a release may run a destroy or a finalizer that reads the slot)
                if (n.Op == Opc.Release) return $"a release of {n.A[0]} in the window";
                continue;
            }
            if (ReadsKey(load, n)) return $"{n.Op} #{n.Id} reads the slot's key in the window";
            if (WritesKey(load, n)) return $"{n.Op} #{n.Id} writes the slot's key in the window";
            if (CannotThrow(n) && Array.IndexOf(n.A, load) < 0) continue;
            if (n.Op == Opc.StFld && n.A.Length == 2 && n.A[1] == load && n.A[0].Op == Opc.NewObj && n.A[0] != load && isInit(n)) continue;
            // (a field read of the loaded value: its null check fails only when the take moved no object)
            if (n.Op == Opc.LdFld && n.A.Length == 1 && n.A[0] == load && n.Kind != VK.Struct) { deref.Add(load); continue; }
            // (a number read from a field of an object already dereferenced: no check can fail, no count is taken)
            if (n.Op == Opc.LdFld && n.Kind is not (VK.Ref or VK.Struct) && n.A.Length == 1 && n.A[0] != load && (deref.Contains(n.A[0]) || n.A[0].Op == Opc.NewObj)) continue;
            return $"{n.Op} #{n.Id} may throw or uses the loaded value in the window";
        }
        return "the overwrite does not follow the load on its straight line";
    }

    /// <summary>The take's overwrite: the first store of the load's slot on its straight line (null: none before a read of
    /// the slot's key or the line's end).</summary>
    internal static Node? OverwriteOf(Node load, bool stopAtRead = true)
    {
        foreach (var n in After(load))
        {
            if (SameSlot(load, n)) return n;
            if (stopAtRead && ReadsKey(load, n)) return null;
        }
        return null;
    }

    // ------------------------------------------------------------------ the rewrite: making the window

    /// <summary>The re-load and sink of the class comment, before the plan is made (its analyses then see the moved store).
    /// Idempotent: a body already rewritten (Canon re-plans a spliced body) has nothing left to move.</summary>
    public static void Prepare(PlanContext ctx)
    {
        if (Off || Break || !ctx.FinalRound || !Pipeline.Planned) return;
        var body = ctx.Body;
        var uses = Uses(body);
        // (the candidates first: S1 `F.g = L` into an object made here, L a slot load used by S1 alone)
        var cands = new List<Node>();
        foreach (var b in body.Blocks)
            foreach (var s1 in b.Code)
                if (s1.Op == Opc.StFld && s1.A.Length == 2 && s1.A[0].Op == Opc.NewObj && s1.A[0].Block != null && IsSlotLoad(s1.A[1])
                    && s1.A[1].Op != Opc.LdElem && s1.A[1].Block != null && uses.GetValueOrDefault(s1.A[1]) == 1)
                    cands.Add(s1);
        foreach (var s1 in cands)
        {
            var l = s1.A[1];
            if (Shared(ctx, l) || FindOverwrite(ctx, l, s1) is not { } s2) continue;
            var code2 = s2.Block.Code;
            int i2 = code2.IndexOf(s2);
            // (already in place: L right before S1 right before S2)
            if (i2 >= 2 && code2[i2 - 1] == s1 && code2[i2 - 2] == l) continue;
            if (!PlainStore(ctx, s1) || !PlainStore(ctx, s2)) continue;
            var l2 = new Node
            {
                Op = l.Op, Kind = l.Kind, SType = l.SType, Type = l.Type, A = [.. l.A], X = l.X, I = l.I, D = l.D, Sub = l.Sub,
                Small = l.Small, Volatile = l.Volatile, Block = s2.Block, Id = body.NextId(), ILOffset = l.ILOffset, Inl = l.Inl,
            };
            s1.Block.Code.Remove(s1);
            i2 = code2.IndexOf(s2);
            code2.Insert(i2, s1);
            code2.Insert(i2, l2);
            s1.A[1] = l2;
            s1.Block = s2.Block;
            // (L, now unused, goes when it cannot throw nor run a class constructor: a static of a class without one, a
            // field of an object made here)
            if (l.Op == Opc.LdSFld && ((FieldDesc)l.X!).OwningType.GetStaticConstructor() == null || l.Op == Opc.LdFld && l.A[0].Op == Opc.NewObj)
                l.Block.Code.Remove(l);
            System.Threading.Interlocked.Increment(ref Rewrites);
        }
    }

    static Dictionary<Node, int> Uses(Body body)
    {
        var u = new Dictionary<Node, int>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Phis.Concat(b.Code))
                foreach (var a in n.A) u[a] = u.GetValueOrDefault(a) + 1;
        return u;
    }

    /// <summary>The overwrite of L's slot every path from L reaches (normal flow, one try region), with nothing between that
    /// may write the slot's key, read F's field g, or let F escape (S1 aside); null when there is none.</summary>
    static Node? FindOverwrite(PlanContext ctx, Node l, Node s1)
    {
        var f = s1.A[0];
        var g = s1.X;
        var b1 = l.Block;
        var sol = ctx.Solution;
        // (design-lead-2's condition: F is used by no handler of a try around the window, which would read F.g as null
        // while S1 waits at its new place; the window stays in L's region, so these are the tries around it)
        for (var r = b1.Region; r != null; r = r.Parent)
            if (r.Kind == RegionKind.Try)
                foreach (var h in r.Handlers)
                    foreach (var hb in ctx.Body.Blocks)
                        if ((h.Contains(hb.Region) || h.Filter != null && h.Filter.Contains(hb.Region)) && hb.Phis.Concat(hb.Code).Any(n => Array.IndexOf(n.A, f) >= 0)) return null;
        int key = KeyOf(sol, l);
        if (key == -2) return null;
        // (a release in the region (the plan's, made later) may run a destroy or a finalizer: the method's release effects)
        if (ctx.Facts.ReleaseEffects.Hits(key)) return null;
        Node? s2 = null;
        bool Ok(Node n)
        {
            if (n == s1) return true;
            if (n.Op == Opc.Phi && Array.IndexOf(n.A, f) >= 0) return false;
            for (int k = 0; k < n.A.Length; k++)
            {
                if (n.A[k] != f) continue;
                // (F only as the container of its other fields' loads and stores)
                if (k != 0 || n.Op is not (Opc.StFld or Opc.LdFld) || n.X == g) return false;
            }
            if (n.Op is Opc.LdFld or Opc.LdFldA && n.X == g) return false;
            if (WritesKey(l, n)) return false;
            if (n.Op is Opc.Call or Opc.NewObj or Opc.CallI)
            {
                if (n.Op == Opc.CallI || n.X is not MethodDesc m || n.Op == Opc.Call && n.Sub != (byte)CallKind.Direct || !sol.Covers(m)) return false;
                var fx = sol.Facts(m);
                if (fx.Mods.Hits(key) || fx.ReleaseEffects.Hits(key)) return false;
            }
            return true;
        }
        // (the rest of S1's block, then the blocks after it until the overwrite, on every path)
        bool Scan(Block b, int from, out bool found)
        {
            found = false;
            for (int k = from; k < b.Code.Count; k++)
            {
                var n = b.Code[k];
                if (SameSlot(l, n))
                {
                    if (s2 != null && s2 != n) return false;
                    s2 = n; found = true; return true;
                }
                if (!Ok(n)) return false;
            }
            return true;
        }
        if (!Scan(b1, b1.Code.IndexOf(l) + 1, out bool here)) return null;
        if (here) return s2;
        var seen = new HashSet<Block> { b1 };
        var work = new Stack<Block>();
        void Push(Block from)
        {
            foreach (var s in from.Succs) if (seen.Add(s)) work.Push(s);
        }
        if (b1.Term() is not { Op: Opc.Br or Opc.BrIf or Opc.Switch } || b1.Succs.Count == 0) return null;
        Push(b1);
        int budget = 64;
        while (work.Count > 0)
        {
            var b = work.Pop();
            if (--budget < 0 || b == b1 || b.Region != b1.Region || b.Preds.Any(p => !seen.Contains(p))) return null;
            foreach (var phi in b.Phis) if (!Ok(phi)) return null;
            if (!Scan(b, 0, out bool found)) return null;
            if (found) continue;
            if (b.Term() is not { Op: Opc.Br or Opc.BrIf or Opc.Switch } || b.Succs.Count == 0) return null;
            Push(b);
        }
        // (every path ended at the overwrite, and the overwrite's block is entered only from the region)
        return s2 != null && s2.Block.Preds.All(seen.Contains) ? s2 : null;
    }

    static Node? Term(this Block b) => b.Code.Count > 0 && b.Code[^1].IsTerminator ? b.Code[^1] : null;

    // ------------------------------------------------------------------ finding takes

    /// <summary>The takes of a planned body: load to overwrite. The core's shape when it is solved (TakeOverwrite), else
    /// the local detector: a load and the first store of its slot later in its block. Either way the window rule, the
    /// plain store kinds and the thread rule decide.</summary>
    public static Dictionary<Node, Node> Find(PlanContext ctx, Func<Node, bool> isInit)
    {
        var r = new Dictionary<Node, Node>();
        if (Off || !ctx.FinalRound || !Pipeline.Planned) return r;
        var owners = OwnerFacts.Of(ctx.Solution);
        BodyOwners? bo = owners.IsTop ? null : owners.Body(ctx);
        foreach (var b in ctx.Body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                var l = b.Code[i];
                if (!IsSlotLoad(l) || Plan.IsInserted(l) || Shared(ctx, l)) continue;
                var s2 = bo != null ? bo.TakeOverwrite(l) : OverwriteOf(l, stopAtRead: !Break);
                if (s2 == null) { if (s_trace && OverwriteOf(l, false) is { } o) Trace(ctx, l, $"no take: the slot is read before its overwrite #{o.Id}, or the overwrite is off the straight line"); continue; }
                if (!After(l).Contains(s2)) { Trace(ctx, l, $"no take: the overwrite #{s2.Id} is off the straight line"); continue; }
                if (!Break && Window(l, s2, isInit) is { } why) { Trace(ctx, l, "no take: " + why); continue; }
                if (!PlainStore(ctx, s2)) { Trace(ctx, l, "no take: the overwrite is a group or part store"); continue; }
                // (a store of the loaded value in the window must be plain too)
                if (After(l).TakeWhile(n => n != s2).Any(n => n.Op == Opc.StFld && n.A.Length == 2 && n.A[1] == l && !PlainStore(ctx, n))) { Trace(ctx, l, "no take: a group or part store of the value"); continue; }
                Trace(ctx, l, $"take, overwrite #{s2.Id}");
                // (one take per overwrite)
                if (r.ContainsValue(s2)) continue;
                r[l] = s2;
            }
        System.Threading.Interlocked.Add(ref Found, r.Count);
        return r;
    }
}
