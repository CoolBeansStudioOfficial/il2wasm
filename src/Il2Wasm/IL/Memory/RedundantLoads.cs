#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>
/// Redundant load elimination in the IR, after RyuJIT's value numbering, scoped to the loads of fields and statics. A load of a field
/// of an object (or of a static) that an earlier load of the same field of the same object value (the same SSA node) already
/// made, with no write between that may touch the field, is that earlier value:
/// <code>
///   a = list._size; ... (no store of _size, no call that may write it) ... b = list._size     →     b is a
/// </code>
/// "May write" is the borrows' alias facts (Memory/Borrows.cs): a store of the field, of a slot or element a field's address may
/// reach, a call whose targets' Mods (and what its releases may run) hit the field's key, a static constructor the node may start;
/// an address store or a block operation hits every key. The available loads flow forward over the blocks in reverse postorder,
/// the set at a block the loads every predecessor has made (the same node); a block with a predecessor not seen yet (a loop's head,
/// whose back edge comes later), in another exception region, or with none starts with nothing. Inlining leaves such pairs where one
/// callee's `this` reads meet another's (List's `Count`, then its indexer's `_size` and `_items`), and with one load the null
/// checks and bounds of the second are those of the first (NullFacts). Volatile loads, struct values, thread statics and the
/// fields of a class with explicit layout (fields that overlap) are left;
/// a program that can start a thread is left alone. A release the plan puts between two loads may run a finalizer that writes the
/// field: not a write here, as .NET's JIT does not take it for one (a finalizer runs when it likes). Returns the number of loads
/// taken out; the plan of the body is then stale. IL2WASM_NO_REDUNDANT_LOADS=1: none.
/// </summary>
public static class RedundantLoads
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_NO_REDUNDANT_LOADS") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_REDUNDANT_LOADS_TRACE") == "1";
    /// <summary>IL2WASM_REDUNDANT_LOADS_ADDRESSED=1 (a diagnostic): no load of a field whose address the body takes is merged.</summary>
    static readonly bool s_skipAddressed = Environment.GetEnvironmentVariable("IL2WASM_REDUNDANT_LOADS_ADDRESSED") == "1";
    public static int Total; static int s_taken;
    static readonly int s_limit = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_REDUNDANT_LOADS_LIMIT"), out var lim) ? lim : -1;

    readonly record struct LKey(Opc Op, object X, Node? Base);

    public static int Run(PlanContext ctx, MethodPlan plan)
    {
        if (s_off || ctx.Threaded || ctx.Summary is not { } summary) return 0;
        var body = ctx.Body;
        if (body.Blocks.Count == 0) return 0;
        var sol = ctx.Solution;
        var pb = ProgramBorrows.Of(sol);
        var intrinsics = new HashSet<MethodDesc>(summary.Intrinsics);
        // (the intrinsics of the methods inlined into the body too: their summaries are not this method's)
        foreach (var c in Inline.InlinedInto(plan)) if (sol.Summary(c) is { } cs) intrinsics.UnionWith(cs.Intrinsics);
        var order = ReversePostOrder(body);
        var rank = new Dictionary<Block, int>();
        for (int i = 0; i < order.Count; i++) rank[order[i]] = i;
        var outs = new Dictionary<Block, Dictionary<LKey, Node>>();
        var repl = new Dictionary<Node, Node>();
        var aliasOf = new Dictionary<MemKey, AliasSet>();
        AliasSet Alias(MemKey k) => aliasOf.TryGetValue(k, out var a) ? a : aliasOf[k] = pb.Aliases([k]);
        MemKey KeyOf(LKey k) => k.Op == Opc.LdSFld ? MemKey.Static((FieldDesc)k.X) : MemKey.Field((FieldDesc)k.X);
        // (a field or static whose address this body takes: the address goes to a call or is stored, and a write through it reaches the field
        // under another key (Volatile.Write<T> of a reference type writes through a reinterpreted ref, under its helper's field), so no load of it is merged)
        var addressed = new HashSet<FieldDesc>();
        foreach (var b in body.Blocks) foreach (var n in b.Code) if (n.Op is Opc.LdFldA or Opc.LdSFldA && n.X is FieldDesc af) addressed.Add(af);
        int removed = 0;

        foreach (var b in order)
        {
            Dictionary<LKey, Node> avail;
            if (b == order[0] || b.Preds.Count == 0) avail = [];
            else
            {
                avail = [];
                bool first = true, none = false;
                foreach (var p in b.Preds)
                {
                    if (!outs.TryGetValue(p, out var po) || p.Region != b.Region || !rank.TryGetValue(p, out int rp) || rp >= rank[b]) { none = true; break; }
                    if (first) { avail = new Dictionary<LKey, Node>(po); first = false; }
                    else foreach (var k in avail.Keys.ToList()) if (!po.TryGetValue(k, out var v) || v != avail[k]) avail.Remove(k);
                }
                if (none) avail = [];
            }
            void KillAll() => avail.Clear();
            void Kill(MemKey written) { foreach (var k in avail.Keys.ToList()) if (Alias(KeyOf(k)).Hits(written)) avail.Remove(k); }
            // (each key the call may write, asked of the alias set one by one: its ids are those interned when it was made, a slot key made since is not among them)
            void KillSet(KeySet s) { if (s.IsEmpty) return; if (s.Wild) { avail.Clear(); return; } foreach (int id in s.Keys.Items.ToArray()) { var mk = sol.Keys[id]; if (mk.Kind == KeyKind.Var) continue; Kill(mk); } }

            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                for (int j = 0; j < n.A.Length; j++) while (repl.TryGetValue(n.A[j], out var r)) n.A[j] = r;
                // (what the node may start: a static constructor)
                if (n.Op is Opc.LdSFld or Opc.LdSFldA or Opc.StSFld or Opc.Call or Opc.NewObj)
                    KillSet(pb.CctorEffects(ctx.Method, n));
                switch (n.Op)
                {
                    case Opc.LdFld or Opc.LdSFld when n.X is FieldDesc f && n.Kind != VK.Struct && !n.Volatile && !(s_skipAddressed && addressed.Contains(f)) && !f.IsThreadStatic && !f.HasRva && !f.IsLiteral
                        // (a field of a class with explicit layout may share bytes with its others: a store of another field is a
                        // write of it that its key does not show)
                        && f.OwningType is not MetadataType { IsExplicitLayout: true }
                        && (n.Op == Opc.LdSFld ? f.IsStatic && !IsRuntimeState(f) : !f.IsStatic && n.A.Length > 0 && n.A[0].Kind == VK.Ref):
                    {
                        var key = new LKey(n.Op, f, n.Op == Opc.LdFld ? n.A[0] : null);
                        if (avail.TryGetValue(key, out var earlier) && earlier.Kind == n.Kind && (s_limit < 0 || System.Threading.Interlocked.Increment(ref s_taken) <= s_limit))
                        {
                            repl[n] = earlier;
                            b.Code.RemoveAt(i--);
                            removed++;
                            if (s_trace) Console.Error.WriteLine($"redundant load: {ctx.Method}: {f}");
                        }
                        else avail[key] = n;
                        break;
                    }
                    case Opc.LdFld or Opc.LdSFld when n.Volatile:
                        KillAll();
                        break;
                    case Opc.StFld when n.X is FieldDesc sf: Kill(MemKey.Field(sf)); break;
                    case Opc.StSFld when n.X is FieldDesc ss: Kill(MemKey.Static(ss)); break;
                    case Opc.StElem:
                        Kill(n.A[0].Type is ArrayType sat ? MemKey.Elem(sat.ElementType) : MemKey.Slot(n.A.Length > 2 && n.A[2].Type is { } et ? et : ctx.Method.Context.GetWellKnownType(WellKnownType.Object)));
                        break;
                    case Opc.Call or Opc.NewObj or Opc.CallI:
                        if (n.Op == Opc.Call && n.X is MethodDesc bm && !Borrows.NoRawBlock && IntrinsicSignatures.IsRawBlockWrite(bm) && n.A.Length > 0 && MethodSummary.WritesNoReferences(n.A[0]))
                        { foreach (var pk in MethodSummary.WrittenKeys(n.A[0])) Kill(pk); break; }
                        if (n.Op == Opc.Call && n.X is MethodDesc cm && (intrinsics.Contains(cm) || IntrinsicSignatures.Known(cm))) { KillAll(); break; }
                        KillSet(pb.CallEffects(n, true, ctx.Method));
                        break;
                    case Opc.StInd or Opc.InitObj or Opc.CpBlk or Opc.InitBlk or Opc.Intrinsic or Opc.InitArray or Opc.VarSt:
                        // (a write through an address, a block operation: any key)
                        if (n.Op != Opc.VarSt) KillAll();
                        break;
                }
            }
            outs[b] = avail;
        }
        if (removed == 0) return 0;
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) for (int j = 0; j < n.A.Length; j++) while (repl.TryGetValue(n.A[j], out var r)) n.A[j] = r;
            foreach (var n in b.Code) for (int j = 0; j < n.A.Length; j++) while (repl.TryGetValue(n.A[j], out var r)) n.A[j] = r;
        }
        System.Threading.Interlocked.Add(ref Total, removed);
        return removed;
    }

    /// <summary>A static of Il2Wasm.Runtime.Rt (or a class nested in it): the allocator's own state (the bytes allocated, the
    /// collection-stress count, the generation table), which every allocation writes. An allocation is a NewObj, NewArr or Box
    /// here, not a call whose effects this pass sees, so a load of such a static is never merged: inlined, two GC.CollectionCount
    /// or GC.GetAllocatedBytesForCurrentThread reads around a `new` were one value (NetWasm's collects-at-every-allocation probe).</summary>
    static bool IsRuntimeState(FieldDesc f)
    {
        if (f.OwningType is not MetadataType t || t.Module != t.Context.SystemModule) return false;
        while (t.ContainingType is MetadataType ct) t = ct;
        return t.GetName() == "Rt" && t.GetNamespace() == "Il2Wasm.Runtime";
    }

    static List<Block> ReversePostOrder(Body body)
    {
        var seen = new HashSet<Block>();
        var post = new List<Block>();
        var stack = new Stack<(Block b, int i)>();
        var entry = body.Blocks[0];
        seen.Add(entry);
        stack.Push((entry, 0));
        while (stack.Count > 0)
        {
            var (b, i) = stack.Pop();
            if (i < b.Succs.Count)
            {
                stack.Push((b, i + 1));
                var s = b.Succs[i];
                if (seen.Add(s)) stack.Push((s, 0));
            }
            else post.Add(b);
        }
        post.Reverse();
        return post;
    }
}
