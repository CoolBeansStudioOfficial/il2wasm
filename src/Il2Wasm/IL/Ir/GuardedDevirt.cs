#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Ir;

/// <summary>
/// Guarded devirtualization, NativeAOT's whole-program devirtualization in a form that tolerates late imports. A virtual or
/// interface call whose receiver the solver places among a few classes (at most MaxTargets) becomes a chain of exact type
/// tests, each class's implementation called directly, and the original call, the dispatch through the stub, as the last
/// case:
/// <code>
///   if (TypeIs C1 r) r.C1.m() else if (TypeIs C2 r) r.C2.m() else ... else r.m()   // the last as it was
/// </code>
/// A type constructed after the solve (a late import) takes the last case, so the answer is the same as before; null takes it
/// too, and throws there. The direct calls are the inliner's like any (Inline.cs): small implementations go into the
/// loop, as NativeAOT's do, in place of two calls (the stub, then the implementation). Only calls of a number or nothing
/// are rewritten (the join's phi of a number needs no counts), whose arguments are numbers and objects (no struct), outside
/// filters, where every implementation is a method with a body small enough that the inliner will take it (a call that
/// stays a call gains the stub's call, but grows the code). IL2WASM_NO_GUARDED_DEVIRT=1: none.
/// </summary>
static class GuardedDevirt
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_NO_GUARDED_DEVIRT") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_GUARDED_DEVIRT_TRACE") == "1";
    public const int MaxTargets = 4;
    const int MaxSitesPerBody = 16;

    /// <summary>IL2WASM_NO_ARM_MERGE=1: each call its own chain, as the first version did.</summary>
    static readonly bool s_noMerge = Environment.GetEnvironmentVariable("IL2WASM_NO_ARM_MERGE") == "1";
    public static int Sites, Merged;
    /// <summary>The classes tested before the call that is the last case (the node itself: a copy of it elsewhere has no entry, and is the stub's call).</summary>
    public static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Node, TypeDesc[]> Tested = new();

    /// <summary>IL2WASM_NO_STATIC_DEVIRT=1: a call on a fixed static's object stays a dispatch (FixedStatics).</summary>
    static readonly bool s_noStaticDevirt = Environment.GetEnvironmentVariable("IL2WASM_NO_STATIC_DEVIRT") == "1";
    public static int StaticSites;

    /// <summary>A virtual or interface call whose receiver is the load of a static readonly field that holds one object fixed at
    /// compile time (its type's initializer ran at compile time, the object is the module's data, nothing writes the field:
    /// <paramref name="fixedStatic"/>, the compiler's answer) is a direct call of that object's class's method, as NativeAOT's
    /// devirtualization of a known receiver (EqualityComparer&lt;T&gt;.Default.Equals for a known T). The call keeps its null check
    /// (Ovf), so a field that held null would throw where the dispatch would. Unlike the guarded form this needs no test: the
    /// object is one object, whatever a late import constructs.</summary>
    static void FixedStatics(Body body, ProgramSolution sol, Func<FieldDesc, TypeDesc?> fixedStatic)
    {
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op != Opc.Call || (CallKind)n.Sub == CallKind.Direct || n.X is not MethodDesc m || n.A.Length == 0 || n.I != 0) continue;
                var recv = n.A[0];
                while (recv.Op is Opc.CastClass && recv.A.Length > 0) recv = recv.A[0];
                var f = recv.Op == Opc.LdSFld ? recv.X as FieldDesc
                    : recv.Op == Opc.Call && (CallKind)recv.Sub == CallKind.Direct && recv.A.Length == 0 && recv.X is MethodDesc g ? StaticGetterField(g) : null;
                if (f == null || fixedStatic(f) is not { } t) continue;
                if (t.IsValueType || t.IsCanonicalSubtype(CanonicalFormKind.Any) || m.HasInstantiation) continue;
                if (sol.GuardImpl(t, m) is not { } impl || impl.IsAbstract || impl.HasInstantiation || impl.OwningType.IsInterface) continue;
                // (the receiver is that object, never null: no null check, and the inliner may take a callee that does not read this)
                n.X = impl; n.Sub = (byte)CallKind.Direct; n.Ovf = false; n.NonNullThis = true;
                StaticSites++;
                if (s_trace) Console.Error.WriteLine($"static devirt: {body.Method}: {m} on {f} -> {impl}");
            }
    }

    /// <summary>The static field a parameterless static method returns and does nothing else with (its IL is `ldsfld f; ret`, a
    /// property getter such as EqualityComparer&lt;T&gt;.Default), or null.</summary>
    static FieldDesc? StaticGetterField(MethodDesc g)
    {
        if (!g.Signature.IsStatic || g.Signature.Length != 0 || g.HasInstantiation || g.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em) return null;
        if (Internal.IL.EcmaMethodIL.Create(em) is not { } il) return null;
        var bytes = il.GetILBytes();
        if (bytes.Length != 6 || bytes[0] != 0x7E || bytes[5] != 0x2A) return null;
        int token = BitConverter.ToInt32(bytes, 1);
        var mil = g != em ? new Internal.IL.InstantiatedMethodIL(g, il) : (Internal.IL.MethodIL)il;
        return mil.GetObject(token) is FieldDesc { IsStatic: true } sf ? sf : null;
    }

    public static void Run(Body body, ProgramSolution? sol, Func<FieldDesc, TypeDesc?>? fixedStatic = null)
    {
        if (sol != null && fixedStatic != null && !s_noStaticDevirt) FixedStatics(body, sol, fixedStatic);
        if (s_off || sol == null || !sol.Covers(body.Method)) return;
        int done = 0;
        // (the blocks in a loop of this body: a site there is guarded; elsewhere only where a second call merges in, unless IL2WASM_GUARDED_DEVIRT_ALL=1)
        var inLoop = s_all ? null : LoopBlocks(body);
        // (the blocks as they were, and the tail of each block that was split: it may hold more sites)
        var work = new Queue<Block>(body.Blocks);
        while (work.Count > 0 && done < MaxSitesPerBody)
        {
            var b = work.Dequeue();
            if (InFilter(b.Region)) continue;
            for (int k = 0; k < b.Code.Count; k++)
            {
                var n = b.Code[k];
                if (n.Op != Opc.Call || n.IsTerminator || (CallKind)n.Sub == CallKind.Direct || n.A.Length == 0 || n.A[0].Kind != VK.Ref) continue;
                if (!Eligible(n)) continue;
                if (sol.GuardTargets(body.Method, n, MaxTargets) is not { Count: > 0 } targets) continue;
                if (!targets.All(t => Usable(t.Type, t.Impl))) continue;
                int kb = s_noMerge ? -1 : FindPartner(body, sol, b, k, n, targets);
                if (inLoop != null && kb < 0 && !inLoop.Contains(b)) continue;
                var join = Rewrite(body, sol, b, k, kb, targets);
                if (inLoop != null && inLoop.Contains(b)) inLoop.Add(join);
                done++;
                Sites++;
                if (kb >= 0) Merged++;
                if (s_trace) Console.Error.WriteLine($"guarded devirt: {body.Method}: {n.X}{(kb >= 0 ? " and a second call on the same receiver" : "")} over {string.Join(", ", targets.Select(t => t.Type))}");
                work.Enqueue(join);
                break;
            }
        }
        if (done > 0) Renumber(body);
    }

    /// <summary>IL2WASM_GUARDED_DEVIRT_ALL=1: every site, not only those in a loop (or merged).</summary>
    static readonly bool s_all = Environment.GetEnvironmentVariable("IL2WASM_GUARDED_DEVIRT_ALL") == "1";

    /// <summary>The blocks on a cycle (a loop's body): the strongly connected components of more than one block, or of one that jumps to itself (Tarjan, iterative).</summary>
    static HashSet<Block> LoopBlocks(Body body)
    {
        var res = new HashSet<Block>();
        var index = new Dictionary<Block, int>(); var low = new Dictionary<Block, int>();
        var onStack = new HashSet<Block>(); var stack = new Stack<Block>();
        int next = 0;
        foreach (var root in body.Blocks)
        {
            if (index.ContainsKey(root)) continue;
            var work = new Stack<(Block b, int i)>();
            work.Push((root, 0));
            index[root] = low[root] = next++; stack.Push(root); onStack.Add(root);
            while (work.Count > 0)
            {
                var (b, i) = work.Pop();
                if (i < b.Succs.Count)
                {
                    work.Push((b, i + 1));
                    var w = b.Succs[i];
                    if (!index.ContainsKey(w)) { index[w] = low[w] = next++; stack.Push(w); onStack.Add(w); work.Push((w, 0)); }
                    else if (onStack.Contains(w)) low[b] = Math.Min(low[b], index[w]);
                }
                else
                {
                    if (low[b] == index[b])
                    {
                        var comp = new List<Block>();
                        Block x;
                        do { x = stack.Pop(); onStack.Remove(x); comp.Add(x); } while (!ReferenceEquals(x, b));
                        if (comp.Count > 1 || b.Succs.Contains(b)) foreach (var c in comp) res.Add(c);
                    }
                    if (work.Count > 0) { var parent = work.Peek().b; low[parent] = Math.Min(low[parent], low[b]); }
                }
            }
        }
        return res;
    }

    static bool InFilter(Region? r)
    {
        for (; r != null; r = r.Parent) if (r.Kind == RegionKind.Filter) return true;
        return false;
    }

    /// <summary>A call whose result and arguments the rewrite can copy: nothing or a number back, no struct in.</summary>
    static bool Eligible(Node n)
    {
        if (n.Kind is not (VK.Void or VK.I32 or VK.I64 or VK.F32 or VK.F64)) return false;
        foreach (var a in n.A) if (a.Kind is VK.Struct or VK.Ptr) return false;
        return n.X is MethodDesc m && !m.OwningType.IsValueType;
    }

    /// <summary>A class an exact test can name and whose method the inliner will take: a plain class (not a value type, an array,
    /// a delegate, an open type) with a method of an IL body no longer than the inliner's budget allows.</summary>
    static bool Usable(TypeDesc t, MethodDesc impl)
    {
        if (t.IsValueType || t.IsArray || t.IsPointer || t.IsByRef || t.IsInterface || t.IsGenericParameter || t.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        if (t is MetadataType { IsAbstract: true }) return false;
        if (impl.IsAbstract || impl.IsPInvoke || impl.IsInternalCall || impl.IsNoInlining) return false;
        if (impl.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em) return false;
        int limit = em.IsAggressiveInlining ? 2 * Inline.Budget : Inline.Budget;
        if (Internal.IL.EcmaMethodIL.Create(em) is not { } il) return false;
        return il.GetILBytes().Length <= 6 * limit;
    }

    /// <summary>The arm merge: a second virtual call in the same block, on the same receiver (the same node, or the same element of
    /// the same array that the first call cannot write), over only the first call's classes, with only plain value operations
    /// between the two. Returns the index of the second call in `b`, or -1. The code from the first call to the second is then
    /// copied into each arm of the one chain, both calls direct there, and kept as it was in the last case; a value of it that the
    /// code after uses is a phi at the join (RyuJIT's guarded devirtualization chains the same way: the class is known after the
    /// first test, so the second needs none). IL2WASM_NO_ARM_MERGE=1: none.</summary>
    static int FindPartner(Body body, ProgramSolution sol, Block b, int k, Node a, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> targets)
    {
        var recv = a.A[0];
        // (the slots of locals written from where the first receiver was made up to the second call: a read of one before and after is not the same value)
        var stored = new HashSet<long>();
        int from = b.Code.IndexOf(recv); if (from < 0) from = k;
        for (int j = from; j < k; j++) if (b.Code[j].Op == Opc.VarSt) stored.Add(b.Code[j].I);
        for (int j = k + 1; j < b.Code.Count && j - k <= MaxBetween; j++)
        {
            var x = b.Code[j];
            if (x.Op == Opc.Call && x.A.Length > 0 && (CallKind)x.Sub != CallKind.Direct && x.A[0].Kind == VK.Ref && Eligible(x) && x.X is MethodDesc mb)
            {
                if (!SameReceiver(body, sol, a, recv, x.A[0], stored)) { if (s_trace) Console.Error.WriteLine("  no partner: receiver differs " + x.A[0].Op + " " + recv.Op); return -1; }
                // (every class of the first call answers the second slot with a method the inliner will take)
                foreach (var (t, _) in targets)
                    if (sol.GuardImpl(t, mb) is not { } impl || !Usable(t, impl)) { if (s_trace) Console.Error.WriteLine("  no partner: impl not usable"); return -1; }
                return j;
            }
            // (between the two: operations that read and compute, nothing that writes, throws, or calls)
            if (x.Op == Opc.VarSt && x.A.Length == 1 && x.A[0].Kind != VK.Struct) { stored.Add(x.I); continue; }
            if (x.IsTerminator || x.Op is not (Opc.Const or Opc.Arg or Opc.Bin or Opc.Un or Opc.Cmp or Opc.Conv or Opc.Select or Opc.LdNull or Opc.LdLen or Opc.LdElem or Opc.LdFld or Opc.VarLd) || x.Volatile || x.Ovf || x.Kind == VK.Struct)
                { if (s_trace) Console.Error.WriteLine("  no partner: between " + x.Op); return -1; }
        }
        return -1;
    }
    const int MaxBetween = 12;

    /// <summary>The same value: one node, or reads of one local (not written between), the same constant or argument.</summary>
    static bool SameValue(Node x, Node y, HashSet<long> stored) =>
        ReferenceEquals(x, y)
        || x.Op == Opc.VarLd && y.Op == Opc.VarLd && x.I == y.I && x.Kind == y.Kind && x.Kind != VK.Struct && !stored.Contains(x.I)
        || x.Op == Opc.Const && y.Op == Opc.Const && x.I == y.I && x.D.Equals(y.D) && x.Kind == y.Kind
        || x.Op == Opc.Arg && y.Op == Opc.Arg && x.I == y.I && x.Kind == y.Kind;

    static bool SameReceiver(Body body, ProgramSolution sol, Node call, Node r1, Node r2, HashSet<long> stored)
    {
        if (SameValue(r1, r2, stored)) return true;
        // (two loads of one element, the array and the index the same values, and nothing the first call runs writes elements of its type)
        if (r1.Op != Opc.LdElem || r2.Op != Opc.LdElem || r1.A.Length != 2 || r2.A.Length != 2 || r1.Kind != VK.Ref || r2.Kind != VK.Ref) return false;
        if (!SameValue(r1.A[0], r2.A[0], stored) || !SameValue(r1.A[1], r2.A[1], stored)) return false;
        if (r1.A[0].Type is not ArrayType at) return false;
        var pb = ProgramBorrows.Of(sol);
        var eff = pb.CallEffects(call, true, body.Method);
        return !pb.Aliases([MemKey.Elem(at.ElementType)]).Hits(eff);
    }


    static Node Copy(Body body, Node x, Block into) => new Node
    {
        Op = x.Op, Kind = x.Kind, SType = x.SType, Type = x.Type, A = (Node[])x.A.Clone(), X = x.X, I = x.I, D = x.D, Sub = x.Sub, Ovf = x.Ovf, Unsigned = x.Unsigned,
        Small = x.Small, Volatile = x.Volatile, NonNullThis = x.NonNullThis, Block = into, Id = body.NextId(), ILOffset = x.ILOffset, Inl = x.Inl,
    };

    /// <summary>b's code from k (the call) to kb (its partner, -1: none) goes into each arm with direct calls, and stays as it was as the last case.</summary>
    /// <summary>IL2WASM_NO_CONST_ARMS=1: implementations that return a constant are direct calls in a chain like any.</summary>
    static readonly bool s_noConstArms = Environment.GetEnvironmentVariable("IL2WASM_NO_CONST_ARMS") == "1";
    public static int ConstArmSites;

    /// <summary>The constant a method returns and does nothing else (its IL is one ldc.i4 or ldc.i8, then ret: `public override int
    /// Sides => 4`), or null.</summary>
    static long? ConstantReturn(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em || em.IsNoInlining || em.IsSynchronized) return null;
        if (Internal.IL.EcmaMethodIL.Create(em) is not { } il) return null;
        var b = il.GetILBytes();
        if (b.Length == 0 || b[^1] != 0x2A) return null;
        int n = b.Length - 1;
        long? v = (n, b[0]) switch
        {
            (1, >= 0x15 and <= 0x1E) => b[0] - 0x16,           // ldc.i4.m1 .. ldc.i4.8
            (2, 0x1F) => (sbyte)b[1],                          // ldc.i4.s
            (5, 0x20) => BitConverter.ToInt32(b, 1),           // ldc.i4
            (9, 0x21) => BitConverter.ToInt64(b, 1),           // ldc.i8
            _ => null,
        };
        return v;
    }

    /// <summary>The call's every class runs a method that returns a constant (and nothing else): the value is then a select over the exact
    /// tests, with no branch for the processor to guess, as LLVM makes NativeAOT's devirtualized call; a null receiver or a class not
    /// tested (a late import) takes the call as it was. Only a call of nothing but a number back (no partner merged).</summary>
    static Block? ConstArms(Body body, Block b, int k, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> targets)
    {
        var call = b.Code[k];
        if (s_noConstArms || call.Kind is not (VK.I32 or VK.I64) || !UsedValue(body, call)) return null;
        var values = new long[targets.Count];
        for (int i = 0; i < targets.Count; i++)
        {
            if (ConstantReturn(targets[i].Impl) is not { } cv) return null;
            values[i] = call.Kind == VK.I32 ? (int)cv : cv;
        }
        var recv = call.A[0];
        Node New(Opc op, VK kind, Block at, params Node[] a) => new() { Op = op, Kind = kind, SType = kind == VK.I64 ? StackType.Int64 : kind == VK.I32 ? StackType.Int32 : StackType.None, A = a, Block = at, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
        var join = NewBlock(body, b);
        var tail = b.Code.GetRange(k + 1, b.Code.Count - k - 1);
        b.Code.RemoveRange(k, b.Code.Count - k);
        foreach (var x in tail) { x.Block = join; join.Code.Add(x); }
        foreach (var s in b.Succs) { for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == b) s.Preds[i] = join; join.Succs.Add(s); }
        b.Succs.Clear();
        var sel = NewBlock(body, b);
        var fall = NewBlock(body, b);
        var lnull = New(Opc.LdNull, VK.Ref, b); lnull.SType = StackType.ObjRef;
        var nonNull = New(Opc.Cmp, VK.I32, b, recv, lnull); nonNull.Sub = (byte)CmpOp.Ne;
        b.Code.Add(lnull); b.Code.Add(nonNull); b.Code.Add(New(Opc.BrIf, VK.Void, b, nonNull));
        Link(b, sel); Link(b, fall);
        // (the tests, their union, and the value: the last class's constant unless an earlier test holds)
        var tests = new Node[targets.Count];
        for (int i = 0; i < targets.Count; i++) { tests[i] = New(Opc.TypeIs, VK.I32, sel, recv); tests[i].X = targets[i].Type; tests[i].I = 1; sel.Code.Add(tests[i]); }
        Node any = tests[0];
        for (int i = 1; i < tests.Length; i++) { var or = New(Opc.Bin, VK.I32, sel, any, tests[i]); or.Sub = (byte)BinOp.Or; sel.Code.Add(or); any = or; }
        Node Const(long v) { var c = New(Opc.Const, call.Kind, sel); c.I = v; sel.Code.Add(c); return c; }
        Node value = Const(values[^1]);
        for (int i = targets.Count - 2; i >= 0; i--)
        {
            var s = New(Opc.Select, call.Kind, sel, tests[i], Const(values[i]), value);
            s.Type = call.Type;
            sel.Code.Add(s); value = s;
        }
        sel.Code.Add(New(Opc.BrIf, VK.Void, sel, any));
        Link(sel, join); Link(sel, fall);
        // the call as it was: null, or a class not tested
        Tested.AddOrUpdate(call, targets.Select(t => t.Type).ToArray());
        call.Block = fall; fall.Code.Add(call);
        fall.Code.Add(New(Opc.Br, VK.Void, fall));
        Link(fall, join);
        var phi = new Node { Op = Opc.Phi, Kind = call.Kind, SType = call.SType, Type = call.Type, A = [value, call], Block = join, Id = body.NextId(), ILOffset = call.ILOffset };
        join.Phis.Add(phi);
        var phiSet = new HashSet<Node> { phi };
        var map = new Dictionary<Node, Node> { [call] = phi };
        foreach (var blk in body.Blocks)
        {
            if (blk == fall) continue;
            foreach (var x in blk.Phis) if (!phiSet.Contains(x)) Rewire(x, map);
            foreach (var x in blk.Code) Rewire(x, map);
        }
        int at = body.Blocks.IndexOf(b) + 1;
        foreach (var x in new[] { sel, fall, join }) { body.Blocks.Remove(x); body.Blocks.Insert(at++, x); }
        ConstArmSites++;
        return join;
    }

    static bool UsedValue(Body body, Node v)
    {
        foreach (var blk in body.Blocks)
        {
            foreach (var x in blk.Phis) if (Array.IndexOf(x.A, v) >= 0) return true;
            foreach (var x in blk.Code) if (Array.IndexOf(x.A, v) >= 0) return true;
        }
        return false;
    }

    static Block Rewrite(Body body, ProgramSolution sol, Block b, int k, int kb, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> targets)
    {
        if (kb < 0 && ConstArms(body, b, k, targets) is { } cj) return cj;
        var call = b.Code[k];
        var recv = call.A[0];
        int last = kb >= 0 ? kb : k;
        var second = kb >= 0 ? b.Code[kb] : null;
        var recv2 = second?.A[0];
        int n = targets.Count;
        // the segment: the calls and what lies between them; it stays, whole, in the last case; the tail moves to the join
        var join = NewBlock(body, b);
        var seg = b.Code.GetRange(k, last - k + 1);
        var tail = b.Code.GetRange(last + 1, b.Code.Count - last - 1);
        b.Code.RemoveRange(k, b.Code.Count - k);
        foreach (var x in tail) { x.Block = join; join.Code.Add(x); }
        foreach (var s in b.Succs) { for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == b) s.Preds[i] = join; join.Succs.Add(s); }
        b.Succs.Clear();

        // (null first, once: it takes the fallback, whose dispatch throws; then the exact tests need only the header's type id)
        var nullTest = new Node { Op = Opc.Cmp, Kind = VK.I32, SType = StackType.Int32, Sub = (byte)CmpOp.Ne, A = [recv, new Node { Op = Opc.LdNull, Kind = VK.Ref, SType = StackType.ObjRef, Block = b, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl }], Block = b, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
        b.Code.Add(nullTest.A[1]); b.Code.Add(nullTest);
        b.Code.Add(new Node { Op = Opc.BrIf, Kind = VK.Void, A = [nullTest], Block = b, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
        var tests = new List<Block>();
        for (int i = 0; i < n; i++) tests.Add(NewBlock(body, b));
        var direct = new List<Block>();
        var fall = NewBlock(body, b);
        Link(b, tests[0]); Link(b, fall);
        // (the value of each segment node that has one, per arm: its phi's inputs)
        var armValues = new Dictionary<Node, List<Node>>();
        foreach (var x in seg) if (x.HasValue) armValues[x] = new List<Node>();
        var segSet = new HashSet<Node>(seg);
        for (int i = 0; i < n; i++)
        {
            var t = tests[i];
            var cond = new Node { Op = Opc.TypeIs, Kind = VK.I32, SType = StackType.Int32, A = [recv], X = targets[i].Type, I = 1, Block = t, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
            t.Code.Add(cond);
            var d = NewBlock(body, b);
            direct.Add(d);
            // the arm: the segment copied, the receiver's class known: both calls direct
            var map = new Dictionary<Node, Node>();
            foreach (var x in seg)
            {
                if (recv2 != null && ReferenceEquals(x, recv2) && !ReferenceEquals(recv2, recv)) { map[x] = recv; armValues[x].Add(recv); continue; }
                var c = Copy(body, x, d);
                for (int j = 0; j < c.A.Length; j++) if (map.TryGetValue(c.A[j], out var m)) c.A[j] = m;
                if (ReferenceEquals(x, call)) { c.X = targets[i].Impl; c.Sub = (byte)CallKind.Direct; c.NonNullThis = true; }
                else if (second != null && ReferenceEquals(x, second)) { c.X = sol.GuardImpl(targets[i].Type, (MethodDesc)second.X!)!; c.Sub = (byte)CallKind.Direct; c.NonNullThis = true; }
                map[x] = c;
                d.Code.Add(c);
                if (x.HasValue) armValues[x].Add(c);
            }
            d.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = d, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
            var next = i + 1 < n ? tests[i + 1] : fall;
            t.Code.Add(new Node { Op = Opc.BrIf, Kind = VK.Void, A = [cond], Block = t, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
            Link(t, d); Link(t, next);
            Link(d, join);
        }
        // the segment as it was: the last case
        var testedTypes = targets.Select(t => t.Type).ToArray();
        Tested.AddOrUpdate(call, testedTypes);
        if (second != null) Tested.AddOrUpdate(second, testedTypes);
        foreach (var x in seg) { x.Block = fall; fall.Code.Add(x); }
        fall.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = fall, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
        Link(fall, join);

        // a value of the segment that the code outside uses is a phi at the join: the arms' copies, then the original
        // (the join's preds are the arms in order, then the fallback: Link added them so)
        var phis = new Dictionary<Node, Node>();
        foreach (var x in seg)
        {
            if (!x.HasValue || !UsedOutside(body, x, segSet)) continue;
            var ins = armValues[x].Append(x).ToArray();
            var phi = new Node { Op = Opc.Phi, Kind = x.Kind, SType = x.SType, Type = x.Type, A = ins, Block = join, Id = body.NextId(), ILOffset = x.ILOffset };
            join.Phis.Add(phi);
            phis[x] = phi;
        }
        if (phis.Count > 0)
        {
            var phiSet = new HashSet<Node>(phis.Values);
            var armSet = new HashSet<Block>(direct) { fall };
            foreach (var blk in body.Blocks)
            {
                if (armSet.Contains(blk)) continue;
                foreach (var x in blk.Phis) if (!phiSet.Contains(x)) Rewire(x, phis);
                foreach (var x in blk.Code) Rewire(x, phis);
            }
        }
        // (the new blocks, in order after b: tests, directs, the fallback, the join)
        int at = body.Blocks.IndexOf(b) + 1;
        foreach (var x in tests.Concat(direct).Append(fall).Append(join)) { body.Blocks.Remove(x); body.Blocks.Insert(at++, x); }
        return join;
    }

    /// <summary>A node of the segment is used by something that is not in the segment (the phis, the code after, other blocks).</summary>
    static bool UsedOutside(Body body, Node v, HashSet<Node> seg)
    {
        foreach (var blk in body.Blocks)
        {
            foreach (var x in blk.Phis) if (Array.IndexOf(x.A, v) >= 0) return true;
            foreach (var x in blk.Code) if (!seg.Contains(x) && Array.IndexOf(x.A, v) >= 0 && !IsArmNode(x, v)) return true;
        }
        return false;
    }

    // (the arms' copies refer to copies, not to the original; the new test blocks to the receiver only)
    static bool IsArmNode(Node x, Node v) => false;

    static void Rewire(Node x, Dictionary<Node, Node> phis)
    {
        for (int i = 0; i < x.A.Length; i++) if (phis.TryGetValue(x.A[i], out var p) && !ReferenceEquals(x, p)) x.A[i] = p;
    }

    static Block NewBlock(Body body, Block like)
    {
        var nb = new Block { Region = like.Region, ILStart = like.ILStart };
        body.Blocks.Add(nb);
        like.Region.Blocks.Add(nb);
        return nb;
    }

    static void Link(Block from, Block to) { from.Succs.Add(to); to.Preds.Add(from); }

    static void Renumber(Body body) { for (int i = 0; i < body.Blocks.Count; i++) body.Blocks[i].Id = i; }
}
