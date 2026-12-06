#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>The handoff proof's input from the ownership side (docs/design/SHIFT-3.md 2.3, 2.5). Shift 2's inference implements it
/// when it lands (TakeAt forwards to OwnerFacts.TakeOverwrite); until then <see cref="InterimOwnership"/> does, over the IR as it is.</summary>
public interface IOwnershipFacts
{
    /// <summary>The callee takes the argument's count (moved in): every call passes, for this parameter, the last use of an object no
    /// slot holds.</summary>
    bool ConsumesParam(MethodDesc m, int index);
    /// <summary>The call's argument (operand index) is the last use of an object no slot holds, and the frame makes no other use of it
    /// after the call.</summary>
    bool UniqueLastUse(MethodDesc m, Node call, int arg);
    /// <summary>Every return of the callee gives an object the callee made (or got unique) and nothing else refers to.</summary>
    bool IsFreshResult(MethodDesc callee);
    /// <summary>The store that clears the slot `load` read (the same address, null), with nothing between that could see the slot or
    /// the value: `load` is a take. Null: not a take.</summary>
    Node? TakeAt(MethodDesc m, Node load);
}

/// <summary>The interim ownership facts (until shift 2's inference implements <see cref="IOwnershipFacts"/>; this class is deleted
/// then). Sound and simple, over the bodies the solve holds:
/// <list type="bullet">
/// <item>a take: a load of a reference field or element, then in the same straight line of code (a branch into a block with one
/// predecessor is followed) a store of null, or of a variable just initialized to default, to the same base node and index node, with
/// nothing between but arithmetic, frame variables and loads of other slots (Queue.Dequeue, Stack.Pop);</item>
/// <item>a unique value at a consumer (a store, or an argument of a call): a new object, a fresh-result call, or a parameter every call
/// passes unique; the frame uses it before the consumer only as the base of its own fields and elements, and neither it nor anything
/// loaded from it is used after the consumer (nor is the consumer run again with it, around a loop or in a handler).</item>
/// </list></summary>
public sealed class InterimOwnership : IOwnershipFacts
{
    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2WASM_OWNERSHIP_WHY") is { Length: > 0 } w ? w : null;
    readonly ProgramSolution _sol;
    internal InterimOwnership(ProgramSolution sol) { _sol = sol; }

    internal sealed class BodyInfo
    {
        public required Body Body;
        Dictionary<Node, List<Node>>? _users;
        Dictionary<Node, int>? _pos;
        /// <summary>Each node's users (made on first use: most methods' are never asked).</summary>
        public Dictionary<Node, List<Node>> Users
        {
            get
            {
                if (_users != null) return _users;
                var users = new Dictionary<Node, List<Node>>();
                foreach (var bl in Body.Blocks)
                    foreach (var n in bl.Phis.Concat(bl.Code))
                        foreach (var a in n.A)
                        {
                            if (!users.TryGetValue(a, out var l)) users[a] = l = [];
                            l.Add(n);
                        }
                return _users = users;
            }
        }
        /// <summary>A node's index in its block's code (phis: -1).</summary>
        public Dictionary<Node, int> Pos
        {
            get
            {
                if (_pos != null) return _pos;
                var pos = new Dictionary<Node, int>();
                foreach (var bl in Body.Blocks)
                {
                    foreach (var n in bl.Phis) pos[n] = -1;
                    for (int i = 0; i < bl.Code.Count; i++) pos[bl.Code[i]] = i;
                }
                return _pos = pos;
            }
        }
    }

    readonly Dictionary<MethodDesc, BodyInfo?> _bodies = new();

    /// <summary>Some method is opaque (<see cref="Opaque"/>): a caller the proof cannot see, so no parameter is passed unique.</summary>
    internal bool AnyUnheld { get { if (_callers == null) BuildCallers(); return _anyUnheld; } }

    /// <summary>A method the solve summarized whose body neither it holds nor BodyOf gives again (lowering took it, an earlier phase
    /// let it go) though it does something: it could call, store or load anything, unseen. One without a body that does nothing the
    /// summary shows (an extern, an intrinsic, a substituted stub) is not: the IR calls it as it calls an intrinsic.</summary>
    internal bool Opaque(MethodDesc m)
    {
        if (_sol.Summary(m) is not { } s || Info(m) != null) return false;
        Body? b = null;
        try { b = _sol.BodyOf?.Invoke(m); } catch { b = null; }
        return b != null || s.Calls.Count > 0 || s.FieldStores.Count > 0 || s.StaticsWritten.Count > 0 || s.Intrinsics.Count > 0;
    }

    /// <summary>The body the solve holds for the method, with its users (null: none; the method is then not known to the proof).</summary>
    internal BodyInfo? Info(MethodDesc m)
    {
        if (_bodies.TryGetValue(m, out var r)) return r;
        Body? b = null;
        try { b = _sol.HeldBody(m); } catch { b = null; }
        if (b == null) return _bodies[m] = null;
        var info = new BodyInfo { Body = b };
        return _bodies[m] = info;
    }

    // ---- callers (for parameters passed unique)

    Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>>? _callers;
    readonly HashSet<MethodDesc> _addressTaken = [];
    bool _anyUnheld;

    void BuildCallers()
    {
        _callers = new();
        foreach (var m in _sol.Methods.Items)
        {
            if (_sol.Summary(m) is { } s)
            {
                foreach (var d in s.Delegates) _addressTaken.Add(d.Target);
                foreach (var fp in s.FunctionPointers) _addressTaken.Add(fp);
            }
            if (Info(m) is not { } info)
            {
                // (a method with a body the solve does not hold could call anything; one without a body (an intrinsic, an extern, a
                // stub) calls nothing the IR shows)
                if (Opaque(m)) _anyUnheld = true;
                continue;
            }
            foreach (var bl in info.Body.Blocks)
                foreach (var n in bl.Code)
                {
                    if (n.Op is Opc.LdFtn or Opc.LdVirtFtn && n.X is MethodDesc fm) _addressTaken.Add(fm);
                    if (n.Op is Opc.Call or Opc.NewObj && n.X is MethodDesc cm && (n.Op == Opc.NewObj || n.Sub == (byte)CallKind.Direct))
                    {
                        if (!_callers.TryGetValue(cm, out var l)) _callers[cm] = l = [];
                        l.Add((m, n));
                    }
                }
        }
    }

    // ---- takes

    static bool IsLoadOfRef(Node n) => n.Op is Opc.LdElem or Opc.LdFld && n.Kind == VK.Ref && n.A.Length > 0 && n.A[0].Kind == VK.Ref;

    public Node? TakeAt(MethodDesc m, Node load)
    {
        if (!IsLoadOfRef(load) || Info(m) is not { } info || !info.Pos.TryGetValue(load, out int pos) || pos < 0) return null;
        var walked = new HashSet<Node>();
        bool Same(Node n) => load.Op == Opc.LdElem
            ? n.Op == Opc.StElem && n.A.Length > 2 && SameValue(n.A[0], load.A[0], 0) && n.A[1] == load.A[1]
            : n.Op == Opc.StFld && n.A.Length > 1 && SameValue(n.A[0], load.A[0], 0) && Equals(n.X, load.X);
        // (the same object: one node, or two loads of one field of the same object with nothing between them that writes: a reload,
        // which the memory model lets a compiler fold into one load (ECMA-335 I.12.6.4), as `var x = b.Slots[i]; b.Slots[i] = null;` has)
        bool SameValue(Node x, Node y, int depth)
        {
            if (x == y) return true;
            if (depth > 4 || x.Op != Opc.LdFld || y.Op != Opc.LdFld || !Equals(x.X, y.X) || x.A.Length != 1 || y.A.Length != 1) return false;
            if (!SameValue(x.A[0], y.A[0], depth + 1) || x.Block != y.Block && (x.Block != load.Block && y.Block != load.Block)) return false;
            return Quiet(x, load) && Quiet(y, load);
        }
        // (from the node to the load, in its block (or the load's block from its start, when the node is in the block before it, which
        // flows only into it), nothing writes memory or runs code)
        bool Quiet(Node from, Node to)
        {
            if (walked.Contains(from)) return true;
            if (!info.Pos.TryGetValue(from, out int fp) || fp < 0) return false;
            if (from.Block != to.Block)
            {
                if (to.Block.Preds.Count != 1 || to.Block.Preds[0] != from.Block || from.Block.Succs.Count != 1) return false;
                for (int k = fp + 1; k < from.Block.Code.Count; k++) if (!QuietOp(from.Block.Code[k])) return false;
                fp = -1;
            }
            int tp = info.Pos[to];
            for (int k = fp + 1; k < tp && k < to.Block.Code.Count; k++) if (!QuietOp(to.Block.Code[k])) return false;
            return true;
        }
        static bool QuietOp(Node n) => n.Op is Opc.Const or Opc.Cmp or Opc.Bin or Opc.Un or Opc.Conv or Opc.LdNull or Opc.LocA or Opc.VarLd or Opc.VarSt
            or Opc.Select or Opc.LdFld or Opc.LdElem or Opc.LdLen or Opc.Retain or Opc.Br;
        bool OtherLoadOfKey(Node n) => load.Op == Opc.LdElem
            ? n.Op is Opc.LdElem or Opc.LdElemA
            : n.Op is Opc.LdFld or Opc.LdFldA && n.X is FieldDesc f && load.X is FieldDesc lf && f.GetTypicalFieldDefinition() == lf.GetTypicalFieldDefinition();
        var inits = new HashSet<long>();
        var block = load.Block;
        int i = pos + 1;
        for (int steps = 0; steps < 64; steps++)
        {
            if (i >= block.Code.Count) return null;
            var n = block.Code[i++];
            walked.Add(n);
            if (Same(n))
            {
                var v = n.A[^1];
                bool isNull = v.Op == Opc.LdNull || v.Op == Opc.Const && v.Kind == VK.Ref && v.I == 0 || v.Op == Opc.VarLd && inits.Contains(v.I);
                return isNull && Array.IndexOf(n.A, load) < 0 ? n : null;
            }
            if (Array.IndexOf(n.A, load) >= 0 || OtherLoadOfKey(n)) return null;
            switch (n.Op)
            {
                case Opc.Const: case Opc.Cmp: case Opc.Bin: case Opc.Un: case Opc.Conv: case Opc.LdNull: case Opc.LocA: case Opc.VarLd: case Opc.Select:
                    break;
                case Opc.InitObj when n.A.Length == 1 && n.A[0].Op == Opc.LocA:
                    inits.Add(n.A[0].I); break;
                case Opc.VarSt:
                    inits.Remove(n.I); break;
                case Opc.LdFld when n.Kind != VK.Ref || n.A.Length == 0 || n.A[0].Kind != VK.Ref:
                    break;
                case Opc.LdFld when load.Op == Opc.LdElem: // (a reload of the array's field, for the store: reads only)
                    break;
                case Opc.Br when block.Succs.Count == 1 && block.Succs[0].Preds.Count == 1 && block.Succs[0].Region == block.Region && block.Succs[0].Phis.Count == 0:
                    block = block.Succs[0]; i = 0; break;
                default:
                    return null;
            }
        }
        return null;
    }

    // ---- unique values

    readonly Dictionary<MethodDesc, bool> _fresh = new();
    readonly Dictionary<(MethodDesc, int), bool> _passed = new();

    public bool IsFreshResult(MethodDesc callee)
    {
        if (_fresh.TryGetValue(callee, out bool r)) return r;
        _fresh[callee] = false; // (a recursive return: not fresh)
        r = false;
        if (Info(callee) is { } info && !callee.Signature.ReturnType.IsValueType)
        {
            bool any = false;
            r = true;
            foreach (var b in info.Body.Blocks)
                if (b.Term is { Op: Opc.Ret } ret && ret.A.Length == 1)
                {
                    var v = ret.A[0];
                    if (v.Op == Opc.LdNull) continue;
                    any = true;
                    if (!Source(callee, info, v) || !FrameOk(info, v, ret)) { r = false; break; }
                }
            r &= any;
        }
        return _fresh[callee] = r;
    }

    public bool ConsumesParam(MethodDesc m, int index)
    {
        if (_passed.TryGetValue((m, index), out bool r)) return r;
        _passed[(m, index)] = false; // (a recursive pass: not unique)
        if (_callers == null) BuildCallers();
        // (only direct calls the IR shows: not virtual, not an entry point, not called through an address or a delegate, not a
        // constructor, which reflection and Activator run with arguments the IR does not show)
        r = !m.IsVirtual && !m.IsConstructor && !_anyUnheld && !_addressTaken.Contains(m) && _sol.ExternalRoots is { } roots && !roots.Contains(m)
            && _callers!.TryGetValue(m, out var sites) && sites.Count > 0;
        if (r)
            foreach (var (caller, call) in _callers![m])
            {
                int k = call.Op == Opc.NewObj ? index - 1 : index;
                if (k < 0 || k >= call.A.Length) { r = false; break; }
                var a = call.A[k];
                if (a.Op == Opc.LdNull) continue;
                if (call.A.Count(x => x == a) != 1 || !UniqueLastUse(caller, call, k))
                {
                    if (s_why != null && m.ToString()!.Contains(s_why)) Console.Error.WriteLine("handoff:   " + a.Op + " v" + a.Id + " at v" + call.Id + " in " + caller + (Info(caller) is { } ci && Source(caller, ci, a) ? ": used in the frame after" : ": no unique source"));
                    r = false; break;
                }
            }
        if (!r && s_why != null && m.ToString()!.Contains(s_why)) Console.Error.WriteLine("handoff: parameter " + index + " of " + m + " is not passed unique" + (_anyUnheld ? " (a body not held)" : "")
            + (m.IsVirtual ? " (virtual)" : "") + (_addressTaken.Contains(m) ? " (address taken)" : "") + (_sol.ExternalRoots is { } er && er.Contains(m) ? " (an external root)" : "")
            + (_callers!.TryGetValue(m, out var cs) ? " (" + cs.Count + " calls)" : " (no calls; keys named so: " + string.Join(", ", _callers.Keys.Where(k => k.GetName() == m.GetName() && k.OwningType.GetTypeDefinition() == m.OwningType.GetTypeDefinition()).Select(k => k + (k == m ? "=" : "!=") + (k.Equals(m) ? "eq" : "ne"))) + ")"));
        return _passed[(m, index)] = r;
    }

    public bool UniqueLastUse(MethodDesc m, Node consumer, int arg)
    {
        if (Info(m) is not { } info || arg < 0 || arg >= consumer.A.Length) return false;
        var v = consumer.A[arg];
        if (v.Kind != VK.Ref) return false;
        return Source(m, info, v) && FrameOk(info, v, consumer);
    }

    /// <summary>Where a unique value can come from: a new object or array, a fresh-result call, a parameter every call passes unique.</summary>
    bool Source(MethodDesc m, BodyInfo info, Node v)
    {
        switch (v.Op)
        {
            case Opc.NewObj: case Opc.NewArr: return true;
            case Opc.Arg: return ConsumesParam(m, (int)v.I);
            case Opc.Call when v.X is MethodDesc callee:
                if (v.Sub == (byte)CallKind.Direct) return IsFreshResult(callee);
                return (_sol.CallTargetsOf(m, v.Id) ?? _sol.CallTargets(v)) is { Count: > 0 } ts && ts.All(IsFreshResult);
            default: return false;
        }
    }

    /// <summary>The frame's own uses of v are all before the consumer (and are of v's own fields and elements), and the consumer does not
    /// run again with the same v; the values loaded from v are not used after the consumer either.</summary>
    static bool FrameOk(BodyInfo info, Node v, Node consumer)
    {
        if (!info.Pos.TryGetValue(consumer, out int cpos) || cpos < 0) return false;
        var cb = consumer.Block;
        var defBlock = v.Op == Opc.Arg ? null : v.Block;
        // (the blocks the frame may run after the consumer before v is made again: successors, and the handlers of every try around
        // them, as the consumer may throw)
        var after = new HashSet<Block>();
        var todo = new Stack<Block>();
        void Reach(Block b) { if (b != defBlock && after.Add(b)) todo.Push(b); }
        void Handlers(Block b)
        {
            for (var r = b.Region; r != null; r = r.Parent)
                if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) { Reach(h.Entry); if (h.Filter != null) Reach(h.Filter.Entry); }
        }
        foreach (var s in cb.Succs) Reach(s);
        Handlers(cb);
        while (todo.Count > 0)
        {
            var b = todo.Pop();
            foreach (var s in b.Succs) Reach(s);
            Handlers(b);
        }
        if (after.Contains(cb)) return false; // (the consumer again with the same v: around a loop, or from a handler)
        bool After(Node u) => u.Block == cb ? info.Pos.TryGetValue(u, out int p) && p > cpos : after.Contains(u.Block);
        // v's own uses: the consumer, and before it only as the base of its fields and elements
        var derived = new Stack<Node>();
        foreach (var u in info.Users.GetValueOrDefault(v) ?? [])
        {
            if (u == consumer) { if (consumer.A.Count(x => x == v) != 1) return false; continue; }
            if (u.Op is Opc.Retain or Opc.Release) continue;
            if (After(u)) return false;
            bool baseUse = u.A.Length > 0 && u.A[0] == v && u.A.Count(x => x == v) == 1
                && u.Op is Opc.LdFld or Opc.StFld or Opc.LdElem or Opc.StElem or Opc.LdLen or Opc.LdFldA or Opc.LdElemA or Opc.CastClass or Opc.IsInst;
            if (!baseUse) return false;
            if (u.HasValue) derived.Push(u);
        }
        // what was loaded from v (and its addresses): not used after the consumer
        var seen = new HashSet<Node>();
        while (derived.Count > 0)
        {
            var d = derived.Pop();
            if (!seen.Add(d)) continue;
            foreach (var u in info.Users.GetValueOrDefault(d) ?? [])
            {
                if (u.Op is Opc.Retain or Opc.Release) continue;
                if (u == consumer || After(u)) return false;
                if (u.HasValue && (u.Op is Opc.LdFld or Opc.LdElem or Opc.LdFldA or Opc.LdElemA or Opc.CastClass or Opc.IsInst or Opc.Phi or Opc.LdInd or Opc.LdObj)) derived.Push(u);
                else if (u.HasValue && u.Kind is VK.Ref or VK.Ptr) derived.Push(u);
            }
        }
        return true;
    }
}

/// <summary>The handoff proof (docs/design/SHIFT-3.md 2.3). A handoff key is a slot key (the elements of arrays, or an instance field
/// of a reference type) of a set of container tokens H such that, over every body the solve holds:
/// <list type="number">
/// <item>every load of the key from a container of H is a take (<see cref="IOwnershipFacts.TakeAt"/>);</item>
/// <item>every store of a value that is not null into it is a put of a unique value (<see cref="IOwnershipFacts.UniqueLastUse"/>);</item>
/// <item>a block move out of a container of H (Array.Copy, the moves of Rt.MoveRotated and Rt.MoveRange) has a new array of H for its
/// destination, and its source is dropped right after (the field it came from is stored the destination, nothing reads it again);</item>
/// <item>no address of a slot of a container of H is taken, and no container of H reaches an intrinsic, an indirect call or a method
/// whose body the solve does not hold (any of which could read or write its slots unseen);</item>
/// <item>every site of the key has its containers all in H or none in H (one lowering serves them all): the sets are narrowed to a
/// fixed point.</item>
/// </list>
/// The thread escape (Memory/Threads.cs) then treats the key's values in a Shared container of H as Sendable when their tokens are
/// stored only uniquely (<see cref="UniquelyStored"/>). A program with a body the solve does not hold among its methods has no handoff
/// key (a late method could touch any slot). IL2WASM_NO_HANDOFF=1: no handoff key. IL2WASM_HANDOFF_WHY=text: why the keys of the
/// containers whose token name contains the text are not handoff keys.</summary>
public sealed class Handoff
{
    internal static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_HANDOFF") == "1";
    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2WASM_HANDOFF_WHY") is { Length: > 0 } w ? w : null;
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_IL_THREADS_TRACE") == "1";
    static readonly string? s_whySite = Environment.GetEnvironmentVariable("IL2WASM_HANDOFF_SITES") is { Length: > 0 } ws ? ws : null;

    readonly ProgramSolution _sol;
    readonly IOwnershipFacts _own;
    readonly InterimOwnership _interim;
    /// <summary>The element key's id in <see cref="_keys"/> (a field key is its typical definition).</summary>
    static readonly object ElemKey = "elements";

    /// <summary>One site of a key: a load, a store, an address or a block move, with its containers (null: Top).</summary>
    sealed record Access(MethodDesc M, Node N, int Kind, IdSet? Base, TypeDesc? BaseType, IdSet? Dst = null);
    const int Load = 0, Store = 1, Address = 2, Move = 3;

    readonly Dictionary<object, List<Access>> _keys = new();
    /// <summary>Tokens that reach what could read or write their slots unseen (every key fails for them).</summary>
    readonly HashSet<int> _raw = [];
    readonly List<TypeDesc> _rawTop = [];
    /// <summary>The stores of references, for <see cref="UniquelyStored"/>: the value's tokens (null: Top) and the store.</summary>
    readonly List<(MethodDesc M, Node N, int Arg, IdSet? Value, TypeDesc? Type)> _stores = [];
    readonly Dictionary<object, HashSet<int>> _handoff = new();
    /// <summary>The block copies (a move entry's call): a copy that is not a proven move stores every element of its source again.</summary>
    readonly List<(MethodDesc M, Node N, IdSet? Src, TypeDesc? SrcType)> _copies = [];
    // (by node id: lowering's body is the one the solve held, or the same one imported again (IL2WASM_MEM_REIMPORT=1), whose
    // nodes have the same ids)
    readonly Dictionary<(MethodDesc, int), HandoffOp> _ops = new();
    readonly Dictionary<(MethodDesc, int), int> _clears = new();
    bool _built, _noKeys;
    readonly Dictionary<int, bool> _unique = new();

    internal Handoff(ProgramSolution sol, IOwnershipFacts? own = null)
    {
        _sol = sol;
        _interim = new InterimOwnership(sol);
        _own = own ?? _interim;
    }

    internal string Name(int t) => _sol.TokenName(t) is var n && n != "?" ? n : _sol.TokenType(t) + " at site #" + t;

    void Why(int tok, string s) { if (s_why != null && Name(tok).Contains(s_why)) Console.Error.WriteLine("handoff: " + Name(tok) + ": " + s); }

    IdSet? Tokens(MethodDesc m, Node n) => _sol.TryTokensOfNode(m, n.Id, out var s) ? s : null;

    /// <summary>The methods a block move runs (their own intrinsics act on the arrays the move was given): the copy's entry points.</summary>
    static bool IsMoveEntry(MethodDesc m, out int src, out int dst)
    {
        src = dst = -1;
        if (m.OwningType is not MetadataType t) return false;
        string name = m.GetName();
        if (t.GetNamespace() == "System" && t.GetName() == "Array" && name is "Copy" or "CopyImpl" or "FastCopy" or "ConstrainedCopy" && m.Signature.IsStatic)
        {
            if (m.Signature.Length >= 5) { src = 0; dst = 2; return true; }
            if (m.Signature.Length == 3) { src = 0; dst = 1; return true; }
            return false;
        }
        if (t.GetNamespace() == "Il2Wasm.Runtime" && t.GetName() == "Rt" && name is "MoveRotated" or "MoveRange") { src = 0; dst = 2; return true; }
        return false;
    }

    HashSet<MethodDesc>? _moveCone;

    /// <summary>The methods a block move's entry points can run (by the call graph): their intrinsics are the move's.</summary>
    HashSet<MethodDesc> MoveCone()
    {
        if (_moveCone != null) return _moveCone;
        var cone = new HashSet<MethodDesc>();
        var q = new Queue<MethodDesc>();
        foreach (var m in _sol.Methods.Items) if (IsMoveEntry(m, out _, out _) && cone.Add(m)) q.Enqueue(m);
        while (q.Count > 0)
        {
            var m = q.Dequeue();
            if (_sol.Summary(m) is not { } s) continue;
            // (the copy's own classes: Array's and Buffer's overlays; the runtime's are Trusted anyway, and what else a copy calls, an
            // exception's constructor, is an ordinary method)
            foreach (var c in s.Calls)
                if (c.OwningType is MetadataType ct && ct.Module == ct.Context.SystemModule && ct.GetNamespace() == "System" && ct.GetName() is "Array" or "Buffer" && cone.Add(c)) q.Enqueue(c);
        }
        return _moveCone = cone;
    }

    /// <summary>The runtime boundary (docs/TRUST-BOUNDARY.md): the runtime's own classes (Il2Wasm.Runtime: Boundary/*.cs, Runtime.cs),
    /// and Interlocked, whose reference operations compare and store references by their addresses and never read the referents'
    /// slots. Their bodies act only on the objects and addresses they are given, as the operation that called them says (a clear
    /// clears, a copy copies, a count counts): their own intrinsics are not raw for the proof, and a call into them from outside is
    /// raw by its signature (<see cref="RawCallee"/>), as a call of an intrinsic is. Generated code calls them as part of lowering an
    /// IR operation the index already has (a store's unlink, a load's retain). By name, a contract of this repository's files.</summary>
    static bool Trusted(MethodDesc m)
    {
        if (m.OwningType is not MetadataType t || t.Module != t.Context.SystemModule) return false;
        while (t.ContainingType is MetadataType ct) t = ct;
        return t.GetNamespace() == "Il2Wasm.Runtime" || t.GetNamespace() == "System.Threading" && t.GetName() == "Interlocked";
    }

    readonly Dictionary<(MethodDesc, int), bool> _storesParam = new();
    /// <summary>A boundary method stores its parameter p (or what a cast or a phi of it gives) into memory: an IR store of it, a boundary
    /// method it passes it to that stores it, an intrinsic that writes it through an address (Interlocked's exchanges).</summary>
    bool StoresParam(MethodDesc c, int p)
    {
        if (_storesParam.TryGetValue((c, p), out bool r)) return r;
        _storesParam[(c, p)] = false;
        r = false;
        if (IntrinsicSignatures.Known(c)) r = IntrinsicSignatures.Of(c).Writes is IntrinsicWrites.RefSlot or IntrinsicWrites.Wild && p > 0;
        else if (_interim.Info(c) is not { } info) r = true;
        else if (p < info.Body.Args.Length)
        {
            var seen = new HashSet<Node>();
            var todo = new Stack<Node>();
            todo.Push(info.Body.Args[p]);
            while (todo.Count > 0 && !r)
            {
                var v = todo.Pop();
                if (!seen.Add(v)) continue;
                foreach (var u in info.Users.GetValueOrDefault(v) ?? [])
                {
                    switch (u.Op)
                    {
                        case Opc.CastClass: case Opc.IsInst: case Opc.Phi: todo.Push(u); break;
                        case Opc.VarSt:
                            foreach (var b in info.Body.Blocks) foreach (var ld in b.Code) if (ld.Op == Opc.VarLd && ld.I == u.I) todo.Push(ld);
                            break;
                        case Opc.StElem or Opc.StFld or Opc.StSFld or Opc.StInd when u.A.Length > 0 && u.A[^1] == v: r = true; break;
                        case Opc.Call or Opc.NewObj when u.X is MethodDesc cc:
                            for (int k = 0; k < u.A.Length && !r; k++)
                                if (u.A[k] == v && (!Trusted(cc) && _interim.Info(cc) == null ? !IntrinsicSignatures.Known(cc) || IntrinsicSignatures.Of(cc).Writes is IntrinsicWrites.RefSlot or IntrinsicWrites.Wild : Trusted(cc) && StoresParam(cc, u.Op == Opc.NewObj ? k + 1 : k)))
                                    r = true;
                            break;
                        case Opc.Ret: break;
                    }
                    if (r) break;
                }
            }
        }
        return _storesParam[(c, p)] = r;
    }

    readonly Dictionary<MethodDesc, bool> _rawCallee = new();
    bool RawCallee(MethodDesc c)
    {
        if (_rawCallee.TryGetValue(c, out bool r)) return r;
        // (an address into the object: a byref or a pointer, such as GetArrayDataReference's or GetRawData's. A number it gives (a hash,
        // a type id, Rt.AddressOf's address as a value) is read as memory only by Mem's loads and stores, which only the runtime
        // boundary and il2wasm's own overlays of Array and Buffer use (in the move cone): the contract stated on Trusted)
        bool gives = Kinds.Of(c.Signature.ReturnType) == VK.Ptr;
        // (an intrinsic: its table entry; another method: a stub with no effects writes nothing, anything else may)
        // (an intrinsic: by its table entry, a write through an address or of raw memory (TypeTable, NoReferences and None write no
        // reference slot); a boundary method with a body: an element clear (Array.Clear's ClearCounted: the contract of
        // Solver.ClearsElements), whatever else it writes being an object's header, a count or the runtime's own tables; a stub
        // without a body: its summary)
        bool writes = c.IsConstructor && c.OwningType.IsObject ? false
            : IntrinsicSignatures.Known(c) ? IntrinsicSignatures.Of(c).Writes is IntrinsicWrites.Wild or IntrinsicWrites.RefSlot or IntrinsicWrites.Chars
            : Trusted(c) && _interim.Info(c) != null ? c.GetName() is "ClearCounted" or "ClearElements"
            : _sol.Summary(c) is not { } s || s.FieldStores.Count > 0 || s.StaticsWritten.Count > 0 || s.Intrinsics.Count > 0 || s.Calls.Count > 0;
        _rawWrites[c] = writes;
        return _rawCallee[c] = gives || writes;
    }

    readonly Dictionary<MethodDesc, bool> _rawWrites = new();
    /// <summary>The raw callee may write program memory (not only give back an address).</summary>
    bool RawWrites(MethodDesc c) { RawCallee(c); return _rawWrites[c]; }

    /// <summary>The address a call gives (GetRawData's, GetArrayDataReference's) is used in m only to read numbers: loads of a kind
    /// that is no reference, through address arithmetic, phis, locals and reinterpretations (a call that gives an address and writes
    /// nothing, Unsafe.As's or Unsafe.Add's). Reading an object's bits that are no slot cannot take, put or keep a slot's value, so
    /// such a call is no raw access for the proof (Enum.Equals compares two boxes' raw data so).</summary>
    bool AddressReadsNumbers(MethodDesc m, Node call)
    {
        if (_interim.Info(m) is not { } info) return false;
        var seen = new HashSet<Node>();
        var todo = new Stack<Node>();
        todo.Push(call);
        while (todo.Count > 0)
        {
            var v = todo.Pop();
            if (!seen.Add(v)) continue;
            foreach (var u in info.Users.GetValueOrDefault(v) ?? [])
                switch (u.Op)
                {
                    case Opc.LdInd when u.Kind != VK.Ref: break;
                    case Opc.Cmp: break;
                    case Opc.Bin or Opc.Conv or Opc.Phi or Opc.Select: todo.Push(u); break;
                    case Opc.VarSt:
                        foreach (var b in info.Body.Blocks) foreach (var ld in b.Code) if (ld.Op == Opc.VarLd && ld.I == u.I) todo.Push(ld);
                        break;
                    case Opc.Call when u.X is MethodDesc c && u.Sub == (byte)CallKind.Direct && Kinds.Of(c.Signature.ReturnType) == VK.Ptr
                                       && (_interim.Info(c) == null || Trusted(c)) && !RawWrites(c):
                        todo.Push(u); break;
                    default: return false;
                }
        }
        return true;
    }

    readonly HashSet<int> _kept = [];
    readonly HashSet<TypeDesc> _keptTop = [];
    readonly Dictionary<(MethodDesc, int), bool> _keptParam = new();

    /// <summary>A number an intrinsic made of a reference (its address: Rt.AddressOf; or any other number of it, taken alike) is kept
    /// where another thread can find it: stored to memory (a raw store's value, a field, a static, an element), returned, or given to
    /// a method that keeps that parameter so. A weak handle's slot (GCHandle), the weak slots' map (WeakSlots), a dependent handle and
    /// ObjectMarks keep their targets so: whoever reads the handle back can count the object while its holder does, so such an object
    /// is no unique value (docs/TRUST-BOUNDARY.md, handoff's contract). By the stores, not by the names.</summary>
    bool NumberKept(MethodDesc m, Node num, int depth = 0)
    {
        if (_interim.Info(m) is not { } info) return true;
        var seen = new HashSet<Node>();
        var todo = new Stack<Node>();
        todo.Push(num);
        while (todo.Count > 0)
        {
            var v = todo.Pop();
            if (!seen.Add(v)) continue;
            foreach (var u in info.Users.GetValueOrDefault(v) ?? [])
                switch (u.Op)
                {
                    case Opc.Bin or Opc.Conv or Opc.Phi or Opc.Select: todo.Push(u); break;
                    case Opc.VarSt:
                        foreach (var b in info.Body.Blocks) foreach (var ld in b.Code) if (ld.Op == Opc.VarLd && ld.I == u.I) todo.Push(ld);
                        break;
                    case Opc.StFld or Opc.StSFld or Opc.StElem or Opc.StInd when u.A.Length > 0 && u.A[^1] == v: return true;
                    case Opc.Ret: return true;
                    case Opc.Call or Opc.NewObj when u.X is MethodDesc c:
                        for (int k = 0; k < u.A.Length; k++)
                        {
                            if (u.A[k] != v) continue;
                            int p = u.Op == Opc.NewObj ? k + 1 : k;
                            if (IntrinsicSignatures.Known(c)) { if (k > 0 && IntrinsicSignatures.Of(c).Writes != IntrinsicWrites.None) return true; }
                            else if (u.Op == Opc.Call && u.Sub != (byte)CallKind.Direct) return true;
                            else if (_interim.Info(c) == null) { if (_sol.Summary(c) is not { } su || su.FieldStores.Count > 0 || su.StaticsWritten.Count > 0 || su.Intrinsics.Count > 0 || su.Calls.Count > 0) return true; }
                            else if (ParamNumberKept(c, p, depth + 1)) return true;
                        }
                        break;
                    case Opc.Intrinsic or Opc.CallI: return true;
                }
        }
        return false;
    }

    bool ParamNumberKept(MethodDesc c, int p, int depth)
    {
        if (_keptParam.TryGetValue((c, p), out bool r)) return r;
        if (depth > 16 || _interim.Info(c) is not { } info || p >= info.Body.Args.Length) return true;
        _keptParam[(c, p)] = false;
        return _keptParam[(c, p)] = NumberKept(c, info.Body.Args[p], depth);
    }

    /// <summary>An intrinsic that makes a number of a reference argument (Rt.AddressOf, Rt.TypeIdOf: its table entry writes nothing and
    /// it gives an integer): the argument is kept if the number is (<see cref="NumberKept"/>).</summary>
    /// <para>Rt.Share(o) is the runtime's own declaration that o is kept where another thread reads it back (GCHandle's and
    /// DependentHandle's stores call it before they store; section 4.5): its argument is kept, by its tokens or, without a set, every
    /// object of its type. A number kept is a reference kept for the objects of the argument's known tokens; one with no token set
    /// (Monitor's lock table, keyed by the address of any object locked: a key never read back as a reference) is no evidence alone.</para>
    void Keeps(MethodDesc m, Node n, MethodDesc callee)
    {
        bool share = callee.GetName() == "Share" && callee.OwningType is MetadataType st && st.GetName() == "Rt" && st.GetNamespace() == "Il2Wasm.Runtime";
        if (!share && (!IntrinsicSignatures.Known(callee) || Kinds.Of(callee.Signature.ReturnType) is not (VK.I32 or VK.I64))) return;
        bool any = false;
        foreach (var a in n.A) any |= a.Kind == VK.Ref;
        if (!any || !share && !NumberKept(m, n)) return;
        foreach (var a in n.A)
        {
            if (a.Kind != VK.Ref) continue;
            if (Tokens(m, a) is { } ids) { foreach (int t in ids.Items) if (_kept.Add(t)) Why(t, "kept " + (share ? "(Rt.Share)" : "by its number at " + callee) + " in " + m); }
            else if (share && a.Type != null) { _keptTop.Add(a.Type); if (s_why != null) Console.Error.WriteLine("handoff: kept Top of " + a.Type + " (Rt.Share) in " + m); }
        }
    }

    void Raw(MethodDesc m, Node a, Node at)
    {
        if (a.Kind != VK.Ref) return;
        if (Tokens(m, a) is { } ids) { foreach (int t in ids.Items) if (_raw.Add(t)) Why(t, "raw at " + at.Op + " " + at.X + " in " + m); }
        else if (a.Type != null) { _rawTop.Add(a.Type); if (s_why != null) Console.Error.WriteLine("handoff: raw Top of " + a.Type + " at " + at.Op + " " + at.X + " in " + m); }
    }

    void Add(object key, Access a)
    {
        if (s_whySite != null && a.M.ToString()!.Contains(s_whySite))
            Console.Error.WriteLine("handoff: site " + a.N.Op + " v" + a.N.Id + " in " + a.M + ": containers " + (a.Base is { } bs ? string.Join(", ", bs.Items.ToArray().Select(t => Name(t))) : _sol.TryTokensOfNode(a.M, a.N.A[0].Id, out _) ? "Top" : "no set"));
        if (!_keys.TryGetValue(key, out var l)) _keys[key] = l = [];
        l.Add(a);
    }

    static readonly bool s_time = Environment.GetEnvironmentVariable("IL2WASM_HANDOFF_TIME") == "1";
    void Build()
    {
        _built = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cone = MoveCone();
        if (s_time) Console.Error.WriteLine($"handoff-time: cone {sw.ElapsedMilliseconds} ms");
        foreach (var m in _sol.Methods.Items)
        {
            if (_sol.Summary(m) == null) continue;
            if (_interim.Info(m) is not { } info)
            {
                // (a method with no body: an extern, an intrinsic or a substituted stub, which the IR calls as it calls an intrinsic: its
                // arguments are raw, below. A method with a body the solve does not hold could touch any slot: no handoff key)
                if (!_interim.Opaque(m)) continue;
                if (s_trace && !_noKeys) Console.Error.WriteLine("handoff: no body held for " + m + ": no handoff key");
                _noKeys = true; continue;
            }
            bool inCone = cone.Contains(m) || Trusted(m);
            bool trusted = inCone; // (the boundary's and the copies' own stores store what their callers give: counted at the calls)
            foreach (var b in info.Body.Blocks)
                foreach (var n in b.Code)
                {
                    switch (n.Op)
                    {
                        case Opc.LdElem when n.Kind == VK.Ref:
                            Add(ElemKey, new Access(m, n, Load, Tokens(m, n.A[0]), n.A[0].Type)); break;
                        case Opc.StElem when n.A.Length > 2 && n.A[2].Kind == VK.Ref:
                            Add(ElemKey, new Access(m, n, Store, Tokens(m, n.A[0]), n.A[0].Type));
                            if (!trusted) _stores.Add((m, n, 2, Tokens(m, n.A[2]), n.A[2].Type));
                            break;
                        case Opc.LdElemA:
                            Add(ElemKey, new Access(m, n, Address, Tokens(m, n.A[0]), n.A[0].Type)); break;
                        case Opc.LdFld when n.Kind == VK.Ref && n.A.Length > 0 && n.A[0].Kind == VK.Ref && n.X is FieldDesc lf:
                            Add(lf.GetTypicalFieldDefinition(), new Access(m, n, Load, Tokens(m, n.A[0]), n.A[0].Type)); break;
                        case Opc.StFld when n.A.Length > 1 && n.A[1].Kind == VK.Ref && n.X is FieldDesc sf:
                            if (n.A[0].Kind == VK.Ref) Add(sf.GetTypicalFieldDefinition(), new Access(m, n, Store, Tokens(m, n.A[0]), n.A[0].Type));
                            if (!trusted) _stores.Add((m, n, 1, Tokens(m, n.A[1]), n.A[1].Type));
                            break;
                        case Opc.LdFldA when n.A.Length > 0 && n.A[0].Kind == VK.Ref && n.X is FieldDesc af:
                            Add(af.GetTypicalFieldDefinition(), new Access(m, n, Address, Tokens(m, n.A[0]), n.A[0].Type)); break;
                        case Opc.StSFld when n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                            if (!trusted) _stores.Add((m, n, 0, Tokens(m, n.A[0]), n.A[0].Type));
                            break;
                        case Opc.StInd when n.A.Length > 1 && n.A[1].Kind == VK.Ref:
                            if (!trusted) _stores.Add((m, n, 1, Tokens(m, n.A[1]), n.A[1].Type));
                            break;
                        case Opc.Intrinsic: case Opc.CallI:
                            if (!inCone) foreach (var a in n.A) Raw(m, a, n);
                            break;
                        case Opc.Call or Opc.NewObj when n.X is MethodDesc callee:
                        {
                            if (!inCone && IsMoveEntry(callee, out int si, out int di) && n.Op == Opc.Call)
                            {
                                // (a block move: its source's and destination's tokens, linked; the other operands are numbers)
                                Add(ElemKey, new Access(m, n, Move, Tokens(m, n.A[si]), n.A[si].Type, Tokens(m, n.A[di])));
                                _copies.Add((m, n, Tokens(m, n.A[si]), n.A[si].Type));
                                for (int i = 0; i < n.A.Length; i++) if (i != si && i != di) Raw(m, n.A[i], n);
                                break;
                            }
                            if (!inCone) Keeps(m, n, callee);
                            // (a call into the runtime boundary that stores a reference it is given: a store of each reference argument)
                            if (!trusted && Trusted(callee))
                                for (int i = 0; i < n.A.Length; i++)
                                    if (n.A[i].Kind == VK.Ref && StoresParam(callee, n.Op == Opc.NewObj ? i + 1 : i)) _stores.Add((m, n, i, Tokens(m, n.A[i]), n.A[i].Type));
                            if (inCone) break;
                            // (a call into a body the solve holds is no escape: that body's own sites are in the index, with the
                            // containers its parameters are given. A method without a body (an intrinsic, an extern, a stub) is raw
                            // for a reference it is given when it may write program memory, or gives back a number or an address,
                            // which could be the reference's own address: Rt.AddressOf, ArrayData, ClearCounted. Counting it,
                            // naming its type or casting it is not)
                            bool raw = n.Op == Opc.Call && n.Sub != (byte)CallKind.Direct
                                ? (_sol.CallTargetsOf(m, n.Id) ?? _sol.CallTargets(n)) is { Count: > 0 } ts && ts.Any(t => (_interim.Info(t) == null || Trusted(t) || cone.Contains(t)) && RawCallee(t))
                                : (_interim.Info(callee) == null || Trusted(callee) || cone.Contains(callee)) && RawCallee(callee)
                                  && (RawWrites(callee) || !AddressReadsNumbers(m, n));
                            if (raw) foreach (var a in n.A) Raw(m, a, n);
                            break;
                        }
                    }
                }
        }
        if (s_time) Console.Error.WriteLine($"handoff-time: index {sw.ElapsedMilliseconds} ms");
        if (_noKeys) return;
        foreach (var (key, accesses) in _keys) Solve(key, accesses);
        if (s_time) Console.Error.WriteLine($"handoff-time: keys {sw.ElapsedMilliseconds} ms ({_keys.Count} keys)");
    }

    bool CastsTo(int t, TypeDesc? declared) => declared == null || _sol.TokenType(t).CanCastTo(declared);

    void Solve(object key, List<Access> accesses)
    {
        // the candidates: every container token a site of the key names
        var h = new HashSet<int>();
        foreach (var a in accesses)
        {
            if (a.Base is { } ids) foreach (int t in ids.Items) h.Add(t);
            if (a.Dst is { } d) foreach (int t in d.Items) h.Add(t);
        }
        void Fail(IdSet? set, TypeDesc? declared, string why)
        {
            if (set is { } ids) { foreach (int t in ids.Items) if (h.Remove(t)) Why(t, why); }
            else foreach (int t in h.ToArray()) if (CastsTo(t, declared)) { h.Remove(t); Why(t, why + " (a container the solve does not know)"); }
        }
        foreach (int t in h.ToArray()) if (_raw.Contains(t) || _rawTop.Any(rt => CastsTo(t, rt))) { h.Remove(t); Why(t, "reaches an intrinsic, an indirect call or a method without a body"); }
        // (a key of a field the reflection can read or write: not a handoff key)
        if (key is FieldDesc && _reflectsFields) { foreach (int t in h) Why(t, "fields are read by reflection"); h.Clear(); }
        foreach (var a in accesses)
            if (a.Kind == Load)
            {
                if (_own.TakeAt(a.M, a.N) is not { } clear) Fail(a.Base, a.BaseType, "a load that is not a take in " + a.M);
                else { _clears[(a.M, a.N.Id)] = clear.Id; _clearStores.Add((a.M, clear)); }
            }
        foreach (var a in accesses)
        {
            switch (a.Kind)
            {
                case Store:
                {
                    var v = a.N.A[^1];
                    if (v.Op == Opc.LdNull || IsClear(a)) break;
                    if (!_own.UniqueLastUse(a.M, a.N, a.N.A.Length - 1)) Fail(a.Base, a.BaseType, "a store of a value that is not unique in " + a.M);
                    break;
                }
                case Address:
                    Fail(a.Base, a.BaseType, "an address of a slot in " + a.M); break;
                case Move:
                    if (!MoveOk(a)) { Fail(a.Base, a.BaseType, "a block move whose source is not dropped right after in " + a.M); Fail(a.Dst, null, "a block move's destination in " + a.M); }
                    break;
            }
        }
        // one lowering per site: a site's containers are all in H or none
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var a in accesses)
            {
                if (a.Kind == Address) continue;
                bool any = Intersects(a.Base, a.BaseType, h) || a.Dst is { } dd && Intersects(dd, null, h);
                if (!any) continue;
                bool all = Within(a.Base, h) && (a.Dst is not { } d2 || Within(d2, h));
                if (all) continue;
                int before = h.Count;
                Fail(a.Base, a.BaseType, "a site in " + a.M + " that also serves containers that are not handoff containers");
                if (a.Dst is { } d3) Fail(d3, null, "a block move in " + a.M + " that also serves containers that are not handoff containers");
                changed |= h.Count != before;
            }
        }
        if (h.Count == 0) return;
        _handoff[key] = h;
        foreach (var a in accesses)
        {
            if (!Intersects(a.Base, a.BaseType, h)) continue;
            var op = a.Kind switch { Load => HandoffOp.Take, Store => IsClear(a) ? HandoffOp.None : HandoffOp.Put, Move => HandoffOp.MoveTake, _ => HandoffOp.None };
            if (op != HandoffOp.None) _ops[(a.M, a.N.Id)] = op;
        }
        if (s_trace) Console.Error.WriteLine("handoff: key " + (key is FieldDesc f ? f.ToString() : "elements") + ": " + string.Join(", ", h.Select(t => Name(t))));
    }

    bool? _reflectsFieldsMemo;
    bool _reflectsFields => _reflectsFieldsMemo ??= _sol.Methods.Items.Any(m => m.GetName() is "GetValue" or "SetValue" or "GetValueDirect" or "SetValueDirect" && m.OwningType is MetadataType mt && mt.GetNamespace() == "System.Reflection");

    readonly HashSet<(MethodDesc, Node)> _clearStores = [];
    bool IsClear(Access a) => _clearStores.Contains((a.M, a.N));

    bool Intersects(IdSet? set, TypeDesc? declared, HashSet<int> h)
    {
        if (set is { } ids) { foreach (int t in ids.Items) if (h.Contains(t)) return true; return false; }
        foreach (int t in h) if (CastsTo(t, declared)) return true;
        return false;
    }

    static bool Within(IdSet? set, HashSet<int> h)
    {
        if (set is not { } ids) return false;
        foreach (int t in ids.Items) if (!h.Contains(t)) return false;
        return true;
    }

    /// <summary>A block move out of a container dropped right after: the source is a load of a field of an object, read only by block
    /// moves and lengths before the field is stored the destination (a new array of the method), and not read after that store.</summary>
    bool MoveOk(Access a)
    {
        if (_interim.Info(a.M) is not { } info) return false;
        IsMoveEntry((MethodDesc)a.N.X!, out int si, out int di);
        var src = a.N.A[si];
        var dst = a.N.A[di];
        if (dst.Op != Opc.NewArr || src.Op != Opc.LdFld || src.X is not FieldDesc f) return false;
        // (the field's store of the destination, on the same object)
        Node? drop = null;
        foreach (var u in info.Users.GetValueOrDefault(dst) ?? [])
            if (u.Op == Opc.StFld && u.A.Length > 1 && u.A[1] == dst && u.A[0] == src.A[0] && Equals(u.X, f)) drop = u;
        if (drop == null) return false;
        // every load of the field on that object in the method: read only by moves and lengths, and not after the drop
        foreach (var bl in info.Body.Blocks)
            foreach (var n in bl.Code)
            {
                if (n.Op != Opc.LdFld || n.A.Length == 0 || n.A[0] != src.A[0] || !Equals(n.X, f)) continue;
                if (Reaches(info, drop, n)) return false;
                foreach (var u in info.Users.GetValueOrDefault(n) ?? [])
                    if (!(u.Op is Opc.LdLen or Opc.Retain or Opc.Release || u.Op == Opc.Call && u.X is MethodDesc um && IsMoveEntry(um, out int s2, out _) && u.A[s2] == n && u.A.Count(x => x == n) == 1)) return false;
            }
        return true;
    }

    /// <summary>The node may run after the store (later in its block, or in a block reachable from it).</summary>
    static bool Reaches(InterimOwnership.BodyInfo info, Node from, Node to)
    {
        if (from.Block == to.Block && info.Pos[to] > info.Pos[from]) return true;
        var seen = new HashSet<Block>();
        var todo = new Stack<Block>(from.Block.Succs);
        while (todo.Count > 0)
        {
            var b = todo.Pop();
            if (!seen.Add(b)) continue;
            if (b == to.Block) return true;
            foreach (var s in b.Succs) todo.Push(s);
        }
        return false;
    }

    // ---- what the thread escape asks

    /// <summary>The key's slots of this container token are a handoff key's.</summary>
    internal bool IsHandoff(int container, MemKey k)
    {
        if (!_built) Build();
        if (_noKeys) return false;
        object key = k.Kind == KeyKind.Elem ? ElemKey : k.Kind == KeyKind.Field && k.Target is FieldDesc f ? f.GetTypicalFieldDefinition() : "";
        return _handoff.TryGetValue(key, out var h) && h.Contains(container);
    }

    /// <summary>Every store of a reference that may be one of this token's objects is the last use of a unique value, and the token
    /// reaches nothing that could keep it unseen: at every moment at most one slot, or one frame, holds each of its objects.</summary>
    /// <summary>ThreadEscape.Freeze: the index and every key's proof made now (lowering only reads them).</summary>
    internal void Freeze() { if (!_built) Build(); }

    /// <summary>The proof was made without some method's body (lowering had taken it: the escape was built after lowering began), so it
    /// could prove nothing: no key, or no parameter consumed.</summary>
    internal bool Blind { get { if (!_built) Build(); return _noKeys || _interim.AnyUnheld; } }

    internal bool UniquelyStored(int tok)
    {
        if (!_built) Build();
        if (_noKeys) return false;
        if (_unique.TryGetValue(tok, out bool r)) return r;
        r = !_raw.Contains(tok) && !_rawTop.Any(t => CastsTo(tok, t));
        if (!r) Why(tok, "not uniquely stored: reaches an intrinsic, an indirect call or a method without a body");
        if (r && (_kept.Contains(tok) || _keptTop.Any(t => CastsTo(tok, t)))) { r = false; Why(tok, "not uniquely stored: kept by the runtime boundary (a handle, a mark, a table)"); }
        if (r)
            foreach (var (m, n, src, srcType) in _copies)
            {
                if (_ops.TryGetValue((m, n.Id), out var op) && op == HandoffOp.MoveTake) continue;
                if (ElementsMayHold(src, srcType, tok)) { r = false; Why(tok, "not uniquely stored: a block copy in " + m); break; }
            }
        if (r)
            foreach (var (m, n, arg, value, type) in _stores)
            {
                bool may = value is { } ids ? ids.Items.Contains(tok) : type != null && CastsTo(tok, type);
                if (!may || n.A[arg].Op == Opc.LdNull || _clearStores.Contains((m, n))) continue;
                if (!_own.UniqueLastUse(m, n, arg)) { r = false; Why(tok, "not uniquely stored: a store in " + m + " of " + n.A[arg].Op); break; }
            }
        return _unique[tok] = r;
    }

    /// <summary>An element of an array of these tokens (null: of the static type's arrays) may be one of tok's objects.</summary>
    bool ElementsMayHold(IdSet? arrays, TypeDesc? arrayType, int tok)
    {
        var tt = _sol.TokenType(tok);
        if (arrays is not { } ids)
            return arrayType is not ArrayType at || at.ElementType.IsValueType == false && tt.CanCastTo(at.ElementType) || at.ElementType.IsValueType && false;
        foreach (int a in ids.Items)
        {
            if (_sol.TokenType(a) is not ArrayType aat || aat.ElementType.IsValueType || !tt.CanCastTo(aat.ElementType)) continue;
            var eh = _sol.TokSlotHolds(a, MemKey.Elem(aat.ElementType), out var sh) ? sh : _sol.TokElementsHoldExact(aat.ElementType);
            if (eh is not { } es || es.Items.Contains(tok)) return true;
        }
        return false;
    }

    /// <summary>The handoff operation at a site; None where the site's containers are not handoff containers, or none is shared.</summary>
    internal HandoffOp OpAt(MethodDesc m, Node site, Func<int, ThreadClass> classOf)
    {
        if (!_built || _noKeys || !_ops.TryGetValue((m, site.Id), out var op)) return HandoffOp.None;
        // (a site whose containers are all unshared: the plain load and store)
        var b = site.Op == Opc.Call ? site.A[IsMoveEntry((MethodDesc)site.X!, out int si, out _) ? si : 0] : site.A[0];
        if (Tokens(m, b) is { } ids && !ids.Items.ToArray().Any(t => classOf(t) == ThreadClass.Shared)) return HandoffOp.None;
        return op;
    }

    /// <summary>The clearing store of a take.</summary>
    internal int? ClearIdOf(MethodDesc m, Node take) => _clears.TryGetValue((m, take.Id), out int c) ? c : null;

    /// <summary>The node after the take, in its block or the straight line of single-predecessor blocks it falls into (where a take's
    /// clear is), that the predicate picks.</summary>
    internal static Node? After(Node take, Func<Node, bool> pick)
    {
        var block = take.Block;
        int i = block.Code.IndexOf(take) + 1;
        if (i <= 0) return null;
        for (int steps = 0; steps < 256; steps++)
        {
            if (i >= block.Code.Count)
            {
                if (block.Succs.Count != 1 || block.Succs[0].Preds.Count != 1) return null;
                block = block.Succs[0]; i = 0; continue;
            }
            var n = block.Code[i++];
            if (pick(n)) return n;
        }
        return null;
    }

    internal int KeyCount => _handoff.Count;
}
