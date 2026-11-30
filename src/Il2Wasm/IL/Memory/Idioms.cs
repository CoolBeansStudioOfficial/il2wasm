#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Idiom rules (docs/IDIOMS.md): shapes of IL whose meaning under a tracing collector would be lost under
/// counting, rewritten in the body as the importer makes it, before any analysis sees it, so every later pass (the
/// solver, the plan, the inliner) treats the result as ordinary code. A rule matches the shape of the operations and
/// the types the BCL's weak-handle API names, never a method of a library by its name.
///
/// <b>Weak targets.</b> A fresh object (a newobj of this method) whose last strong use is the weak-handle
/// constructor or setter that takes it (WeakReference(T), WeakReference&lt;T&gt;(T), SetTarget, GCHandle.Alloc with
/// Weak or WeakTrackResurrection) lives, under a collector, until the next collection. Code is written to that:
/// <c>while (true) { if (r.TryGetTarget(out x)) return x; CompareExchange(ref r, new WeakReference&lt;T&gt;(new T()), old); }</c>
/// (System.Xml.Linq's XNamespace) reads the target in the next iteration and finds it. Under counting the object dies
/// at the constructor and the loop never ends. The rule keeps one extra count on it, in a variable of the method that
/// the importer's variables machinery already holds, released at the first of: the next weak-target read of the
/// method (right after it: the read has taken what it reads), the end of the iteration of the innermost enclosing loop
/// whose body has no such read, the method's exit (the variables are released there, on exceptional exits too).</summary>
public static class Idioms
{
    /// <summary>IL2WASM_NO_WEAK_IDIOM=1: the rule off.</summary>
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_NO_WEAK_IDIOM") == "1";
    /// <summary>IL2WASM_WEAK_IDIOM_BREAK=1 (the rule's break twin): the count is released at once, as with no rule, to see
    /// the tests that need it fail.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2WASM_WEAK_IDIOM_BREAK") == "1";

    /// <summary>Counters for the report (all bodies of the process).</summary>
    public static int Sites;

    /// <summary>Rewrites the body (at the end of the importer's run).</summary>
    public static void Apply(Body body)
    {
        if (!s_noBulkIdiom) BulkCopies(body);
        if (!s_noSpanKeepers) SpanKeepers(body);
        if (s_off) return;
        List<(Block b, int at, Node fresh)>? sites = null;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
                if (WeakTarget(b.Code[i]) is { } f && IsLastUse(body, b, i, f)) (sites ??= []).Add((b, i, f));
        if (sites == null) return;
        var reads = new List<(Block b, Node n)>();
        foreach (var b in body.Blocks) foreach (var n in b.Code) if (ReadsWeakTarget(n)) reads.Add((b, n));
        var loops = Loops(body);
        var keepAlive = KeepAlive(body.Method.Context);
        // (inserted from the back of each block, so the positions found stay right: the sites by position, last first)
        var inserts = new Dictionary<Block, List<(int at, Node[] nodes)>>();
        void Insert(Block b, int at, params Node[] nodes) { if (!inserts.TryGetValue(b, out var l)) inserts[b] = l = []; l.Add((at, nodes)); }
        var siteOrder = 0;
        foreach (var (b, at, fresh) in sites)
        {
            siteOrder++;
            Sites++;
            var site = b.Code[at];
            int slot = body.Vars.Count;
            body.Vars.Add(new Var { Kind = VK.Ref, Type = fresh.Type ?? site.Type! });
            // the variable holds the object from the constructor on
            Insert(b, at + 1, Store(body, b, site, slot, fresh));
            if (s_break) { Insert(b, at + 1, Release(body, b, site, slot, keepAlive)); continue; }
            foreach (var (rb, rn) in reads) Insert(rb, rb.Code.IndexOf(rn) + 1, Release(body, rb, rn, slot, keepAlive));
            // (the innermost loop of the site; with no read in its body, each of its latches lets go of the object)
            var loop = loops.Where(l => l.Body.Contains(b)).OrderBy(l => l.Body.Count).FirstOrDefault();
            if (loop != null && !reads.Any(r => loop.Body.Contains(r.b)))
                foreach (var latch in loop.Latches)
                    Insert(latch, latch.Code.Count - 1, Release(body, latch, latch.Code[^1], slot, keepAlive));
        }
        foreach (var (b, list) in inserts)
        {
            // (several insertions at one position keep the order they were made in)
            foreach (var (at, nodes) in list.Select((x, i) => (x, i)).OrderByDescending(p => p.x.at).ThenByDescending(p => p.i).Select(p => p.x))
                b.Code.InsertRange(at, nodes);
        }
    }

    // ------------------------------------------------------------------ spans over arrays made in a loop

    /// <summary>IL2WASM_NO_SPAN_KEEPERS=1: the rule off.</summary>
    static readonly bool s_noSpanKeepers = Environment.GetEnvironmentVariable("IL2WASM_NO_SPAN_KEEPERS") == "1";

    /// <summary><b>A span variable over an array made in a loop.</b> `span = new int[n]` in a loop body (Number.NumberToStringFormat grows its group
    /// buffer so: `Span&lt;int&gt; d = stackalloc int[4]; ... if (full) { var bigger = new int[2 * d.Length]; d.CopyTo(bigger); d = bigger; }`). The span
    /// variable holds no count, its array's count is the node's: and in a loop the node is one value for every iteration's array, so the array of
    /// the iteration before is let go where the node is made (it is dead there, as the node), before the copy that still reads it through the
    /// variable. The rule keeps each such array in a variable of its own (a counted store releases the one it held), so the old array lives until the
    /// variable names the new one.</summary>
    static void SpanKeepers(Body body)
    {
        List<Loop>? loops = null;
        Dictionary<int, int>? keeperOf = null;
        foreach (var b in body.Blocks)
        {
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.VarSt || n.A.Length == 0 || !Ownership.ByRefLike(n.A[0])) continue;
                if (Ownership.RootOf(n.A[0]) is not { Kind: VK.Ref } root || root.Op is not (Opc.NewArr or Opc.NewObj or Opc.Call)) continue;
                loops ??= Loops(body);
                if (!loops.Any(l => l.Body.Contains(b) && l.Body.Contains(root.Block))) continue;
                keeperOf ??= [];
                int slot = (int)n.I;
                if (!keeperOf.TryGetValue(slot, out int keeper))
                {
                    keeper = body.Vars.Count;
                    body.Vars.Add(new Var { Kind = VK.Ref, Type = root.Type ?? body.Method.Context.GetWellKnownType(WellKnownType.Object) });
                    keeperOf[slot] = keeper;
                }
                var st = Store(body, b, n, keeper, root);
                b.Code.InsertRange(i + 1, st);
                i += st.Length;
            }
        }
    }

    // ------------------------------------------------------------------ bulk copies

    /// <summary>IL2WASM_NO_BULK_IDIOM=1: the bulk-copy rule off.</summary>
    static readonly bool s_noBulkIdiom = Environment.GetEnvironmentVariable("IL2WASM_NO_BULK_IDIOM") == "1";

    /// <summary><b>Bulk copies.</b> The runtime copies an object whole between Rt.BulkEnter and Rt.BulkExit (MemberwiseClone: the
    /// bytes through Rt.AddressOf(o), then Rt.RetainContents counting the references the copy now holds). Until the count
    /// is taken the copy's references are the original's alone, so the original must live to BulkExit: its last use as an
    /// object is the AddressOf, and an owned entry (the object handed over) would release it there, and its contents
    /// with it, and RetainContents would count freed objects. The rule keeps each object whose address the region takes
    /// alive to the region's end, with the call GC.KeepAlive makes.</summary>
    static void BulkCopies(Body body)
    {
        // (one region to a body: its blocks are the enter's, then whatever the code between branches over, then the exit's)
        Block? enterB = null, exitB = null;
        int enterAt = -1, exitAt = -1, enters = 0, exits = 0;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                if (IsRt(b.Code[i], "BulkEnter")) { enters++; enterB = b; enterAt = i; }
                else if (IsRt(b.Code[i], "BulkExit")) { exits++; exitB = b; exitAt = i; }
            }
        if (enters != 1 || exits != 1 || enterB == null || exitB == null) return;
        var objs = new List<Node>();
        for (int i = enterAt + 1; i < enterB.Code.Count; i++)
            if (IsRt(enterB.Code[i], "AddressOf") && enterB.Code[i].A.Length == 1 && enterB.Code[i].A[0] is { Kind: VK.Ref } o
                && (o.Op == Opc.Arg || o.Block == enterB) && !objs.Contains(o)) objs.Add(o);
        if (objs.Count == 0) return;
        var keepAlive = KeepAlive(body.Method.Context);
        var calls = new List<Node>();
        foreach (var o in objs)
        {
            var call = New(body, exitB, exitB.Code[exitAt], Opc.Call, VK.Void, StackType.None, null, o);
            call.X = keepAlive; call.Sub = (byte)CallKind.Direct;
            calls.Add(call);
        }
        exitB.Code.InsertRange(exitAt + 1, calls);
    }

    static bool IsRt(Node n, string name) => n.Op == Opc.Call && n.X is MethodDesc m && m.GetName() == name
        && m.OwningType is MetadataType t && t.GetName() == "Rt" && t.GetNamespace() == "Il2Wasm.Runtime";

    // ------------------------------------------------------------------ the shape

    static bool IsWeakType(TypeDesc t) => t.GetTypeDefinition() is MetadataType m && m.GetNamespace() == "System" && m.GetName() is "WeakReference" or "WeakReference`1";
    static bool IsHandleType(TypeDesc t) => t is MetadataType m && m.GetNamespace() == "System.Runtime.InteropServices" && m.GetName() == "GCHandle";

    /// <summary>The fresh object a weak-handle constructor or setter takes (a newobj of a class), or null.</summary>
    static Node? WeakTarget(Node n)
    {
        if (n.X is not MethodDesc m) return null;
        Node? a = null;
        if (n.Op == Opc.NewObj && IsWeakType(m.OwningType) && n.A.Length >= 1) a = n.A[0];
        else if (n.Op == Opc.Call && IsWeakType(m.OwningType) && m.GetName() == "SetTarget" && n.A.Length == 2) a = n.A[1];
        else if (n.Op == Opc.Call && IsHandleType(m.OwningType) && m.GetName() == "Alloc" && n.A.Length == 2 && n.A[1] is { Op: Opc.Const, I: 0 or 1 }) a = n.A[0];
        return a is { Op: Opc.NewObj, Kind: VK.Ref } && a.Type is { IsValueType: false } ? a : null;
    }

    /// <summary>A read of a weak handle's target: TryGetTarget, Target (WeakReference, WeakReference&lt;T&gt;, GCHandle).</summary>
    static bool ReadsWeakTarget(Node n) =>
        n.Op == Opc.Call && n.X is MethodDesc m && (IsWeakType(m.OwningType) || IsHandleType(m.OwningType)) && m.GetName() is "TryGetTarget" or "get_Target";

    /// <summary>The weak-handle operation at code[at] is the last use of the object: its other uses are before it in the
    /// block, and no phi takes it.</summary>
    static bool IsLastUse(Body body, Block b, int at, Node fresh)
    {
        if (fresh.Block != b) return false;
        int born = b.Code.IndexOf(fresh);
        if (born < 0 || born >= at) return false;
        foreach (var x in body.Blocks)
        {
            foreach (var p in x.Phis) if (p.A.Contains(fresh)) return false;
            for (int i = 0; i < x.Code.Count; i++)
            {
                if (!x.Code[i].A.Contains(fresh)) continue;
                if (x != b || i > at) return false;
                // (the same weak-handle operation twice, or one use after it that is the site's own)
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ nodes

    static Node New(Body body, Block b, Node near, Opc op, VK kind, StackType st, TypeDesc? t, params Node[] a) =>
        new() { Op = op, Kind = kind, SType = st, Type = t, A = a, Block = b, Id = body.NextId(), ILOffset = near.ILOffset };

    static Node[] Store(Body body, Block b, Node near, int slot, Node value)
    {
        var st = New(body, b, near, Opc.VarSt, VK.Void, StackType.None, null, value);
        st.I = slot;
        return [st];
    }

    /// <summary>The variable read (a use, so it is counted), kept alive to a call that observes lifetimes, and set to null.</summary>
    static Node[] Release(Body body, Block b, Node near, int slot, MethodDesc keepAlive)
    {
        var type = body.Vars[slot].Type;
        var ld = New(body, b, near, Opc.VarLd, VK.Ref, StackType.ObjRef, type);
        ld.I = slot;
        var call = New(body, b, near, Opc.Call, VK.Void, StackType.None, null, ld);
        call.X = keepAlive; call.Sub = (byte)CallKind.Direct;
        var nul = New(body, b, near, Opc.LdNull, VK.Ref, StackType.ObjRef, body.Method.Context.GetWellKnownType(WellKnownType.Object));
        var st = New(body, b, near, Opc.VarSt, VK.Void, StackType.None, null, nul);
        st.I = slot;
        return [ld, call, nul, st];
    }

    static MethodDesc KeepAlive(TypeSystemContext ctx)
    {
        var t = ctx.SystemModule.GetType("System"u8, "GC"u8, throwIfNotFound: true);
        return t.GetMethods().First(m => m.GetName() == "KeepAlive");
    }

    // ------------------------------------------------------------------ loops

    sealed class Loop
    {
        public Block Header = null!;
        public readonly HashSet<Block> Body = [];
        public readonly List<Block> Latches = [];
    }

    /// <summary>The natural loops of the body's graph (a back edge: an edge to a block on the depth-first path).</summary>
    static List<Loop> Loops(Body body)
    {
        var loops = new Dictionary<Block, Loop>();
        var state = new Dictionary<Block, int>(); // 1: on the path, 2: done
        var stack = new Stack<(Block b, int next)>();
        if (body.Blocks.Count == 0) return [];
        stack.Push((body.Blocks[0], 0)); state[body.Blocks[0]] = 1;
        while (stack.Count > 0)
        {
            var (b, next) = stack.Pop();
            if (next < b.Succs.Count)
            {
                stack.Push((b, next + 1));
                var s = b.Succs[next];
                if (!state.TryGetValue(s, out int st)) { state[s] = 1; stack.Push((s, 0)); }
                else if (st == 1)
                {
                    if (!loops.TryGetValue(s, out var loop)) loops[s] = loop = new Loop { Header = s };
                    if (!loop.Latches.Contains(b)) loop.Latches.Add(b);
                }
            }
            else state[b] = 2;
        }
        foreach (var l in loops.Values)
        {
            l.Body.Add(l.Header);
            var work = new Stack<Block>();
            foreach (var latch in l.Latches) if (l.Body.Add(latch)) work.Push(latch);
            while (work.Count > 0)
                foreach (var p in work.Pop().Preds)
                    if (l.Body.Add(p)) work.Push(p);
        }
        return loops.Values.ToList();
    }
}
