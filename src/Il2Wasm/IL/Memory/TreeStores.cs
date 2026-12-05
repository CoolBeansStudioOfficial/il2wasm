#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Tree stores (docs/MEMORY-IR.md 5.2, StoreReason.Tree): a store of a structure a builder call just made, which refers
// only to objects that call made and is referred to by nothing but the call's result, cannot close a cycle.
//
// The builder (ClosedReturn): a method whose every return is null or a "new" object, where, over the method and every
// callee it hands a new object to, a new object is stored only into new objects (it never escapes: not into an old
// object, a static, a frame variable, an exception) and a new object is stored only objects that are new, of a type on
// no cycle of the type graph, or a persistent static's (it refers to nothing old that a cycle could pass). New: an
// allocation of the call (newobj, newarr), the result of a builder, a read out of a new object. So at the builder's
// return the objects its result reaches were all made by the call, and nothing else refers to any of them: only the
// result leads into them.
//
// The store (the site): `c.F = v` or `c[i] = v` where v is a builder call's result whose only use is this store, or a
// parameter that every caller passes such a result for, used at most once on any path, by such a store or such a
// call. Then nothing between the call and the store can have reached into v's structure (v is its only way in, and v
// has no other use), so c, computed without v, is not in it, and v leads to no object outside it: no path from v back
// to c, no cycle through the new reference. (Objects of types on no cycle of the type graph are never on a cycle, so a
// path through one does not count; a persistent object lives as long as the program under .NET too.)
//
// It covers the plain trees: `e.Kids[i] = Build(depth - 1)` in a recursive builder, `node.Children.Add(Build(...))`
// through List<T>'s own stores (its Add's parameter), `parent.Left = Build(...)` on an existing node.
// IL2WASM_NO_TREE_STORES=1 turns it off; IL2WASM_TREE_STORES_BREAK=1 takes every store of a call's result as proven (the
// leak that follows is what the cycles suite sees).
public sealed partial class ProgramSolution
{
    sealed partial class GroupBuilder
    {
        // (a value's state in a builder: Old, made before the call or by code that is no builder; New; Mixed, either;
        // NewRead, read out of a new object through a field or element into which some builder stored an old value: new,
        // or an old object of a type on no cycle or a persistent static's, which a store must treat as both)
        const byte TOld = 0, TNew = 1, TMixed = 2, TNewRead = 3;

        // (the fields and element types into which a builder stored an old value that is not inert: a read of one out of a
        // new object is NewRead. They only grow; a read taken as New before its key was added makes every tree store
        // checked again at the end, RecheckTreeStores)
        readonly HashSet<FieldDesc> _oldIntoFields = new();
        readonly HashSet<TypeDesc> _oldIntoElems = new();
        readonly HashSet<FieldDesc> _readNewFields = new();
        readonly HashSet<TypeDesc> _readNewElems = new();
        bool _treeStale;
        readonly List<(Site S, MethodDesc M, Body B, Node V, int Vi)> _treeSites = [];

        static bool ElemsRelated(TypeDesc a, TypeDesc b) =>
            a == b || a.IsObject || b.IsObject || a.IsInterface || b.IsInterface || a.IsGenericParameter || b.IsGenericParameter || a.IsValueType || b.IsValueType
            || a is ArrayType || b is ArrayType || a.CanCastTo(b) || b.CanCastTo(a);

        bool OldIntoField(FieldDesc f, bool read)
        {
            f = f.GetTypicalFieldDefinition();
            if (_oldIntoFields.Contains(f)) return true;
            if (read) _readNewFields.Add(f);
            return false;
        }

        bool OldIntoElem(TypeDesc? e, bool read)
        {
            if (e == null) return true;
            foreach (var o in _oldIntoElems) if (ElemsRelated(o, e)) return true;
            if (read) _readNewElems.Add(e);
            return false;
        }

        void RecordOldIntoField(FieldDesc f)
        {
            f = f.GetTypicalFieldDefinition();
            if (!_oldIntoFields.Add(f)) return;
            if (_readNewFields.Contains(f)) _treeStale = true;
        }

        void RecordOldIntoElem(TypeDesc? e)
        {
            e ??= _all[0].Context.GetWellKnownType(WellKnownType.Object);
            if (!_oldIntoElems.Add(e)) return;
            foreach (var r in _readNewElems) if (ElemsRelated(r, e)) { _treeStale = true; break; }
        }

        /// <summary>The tree stores found by the bodies' proofs, checked again with the final sets of fields and elements
        /// that hold old values (a read the first check took as New may have been NewRead): a store no longer proven falls
        /// back. Called once, after every body's proofs and before the unproven stores close their hubs.</summary>
        internal void RecheckTreeStores()
        {
            for (int round = 0; _treeStale && _treeSites.Count > 0; round++)
            {
                _treeStale = false;
                _closed.Clear(); _argClosed.Clear(); _closedBodies = 0;
                bool last = round >= 8;
                foreach (var t in _treeSites)
                {
                    if (t.S.Reason != StoreReason.Tree) continue;
                    if (last || !TreeStore(t.M, t.B, t.S.N, t.V, t.Vi)) t.S.Reason = StoreReason.Fallback;
                }
                if (last) break;
            }
        }

        /// <summary>An old value that may go into a new object without making its field or element NewRead: nothing can be
        /// stored into it (null, a string, an array of values, an empty array: a store into one throws first).</summary>
        bool Inert(Node v, int depth = 0)
        {
            if (v.Op == Opc.LdNull || v.Kind != VK.Ref) return true;
            if (v.Type is { IsString: true }) return true;
            if (v.Type is ArrayType { ElementType: var et } && !Il2Wasm.IL.Ir.Kinds.Counted(et)) return true;
            if (depth > 4) return false;
            switch (v.Op)
            {
                case Opc.CastClass or Opc.IsInst when v.A.Length > 0: return Inert(v.A[0], depth + 1);
                case Opc.LdSFld when v.X is FieldDesc f: return EmptyArrayStatic(f);
                case Opc.Call when v.X is MethodDesc cm && v.A.Length == 0 && (CallKind)v.Sub == CallKind.Direct: return ReturnsEmptyArray(cm, depth + 1);
                default: return false;
            }
        }

        readonly Dictionary<FieldDesc, bool> _emptyStatics = new();
        readonly Dictionary<MethodDesc, bool> _emptyReturns = new();

        /// <summary>A persistent static (only its static constructor stores it, once) whose one store is a new array of length 0.</summary>
        bool EmptyArrayStatic(FieldDesc f)
        {
            if (_emptyStatics.TryGetValue(f, out bool r)) return r;
            _emptyStatics[f] = false;
            r = false;
            if (f.IsStatic && f.IsInitOnly && !f.IsThreadStatic && f.FieldType is ArrayType && S.Persistent(f) && f.OwningType.GetStaticConstructor() is { } cctor && S.HeldBody(cctor) is { } body)
            {
                int stores = 0; bool empty = true;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op == Opc.StSFld && n.X is FieldDesc sf && sf == f)
                        {
                            stores++;
                            var v = n.A[^1];
                            if (!(v.Op == Opc.NewArr && v.A.Length == 1 && v.A[0].Op == Opc.Const && v.A[0].I == 0)) empty = false;
                        }
                r = stores == 1 && empty;
            }
            return _emptyStatics[f] = r;
        }

        /// <summary>Every return of the method (no arguments) is an empty array (Array.Empty&lt;T&gt;).</summary>
        bool ReturnsEmptyArray(MethodDesc m, int depth)
        {
            if (_emptyReturns.TryGetValue(m, out bool r)) return r;
            _emptyReturns[m] = false;
            r = false;
            if (m.Signature.ReturnType is ArrayType && S.HeldBody(m) is { } body)
            {
                r = true; bool any = false;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op == Opc.Ret) { any = true; if (n.A.Length != 1 || !Inert(n.A[0], depth)) r = false; }
                r &= any;
            }
            return _emptyReturns[m] = r;
        }

        bool[]? _onCycle;

        /// <summary>A type node lies on a cycle of the whole type graph (no proof applied): objects of a type on none are
        /// never on a cycle of objects.</summary>
        bool OnCycle(int t)
        {
            if (_onCycle == null)
            {
                Components();
                _onCycle = new bool[N];
                for (int i = 0; i < N; i++) _onCycle[i] = _comp.Length > i && _comp[i] >= 0;
                _comp = []; _members.Clear(); _capable.Clear();
            }
            return _onCycle[t];
        }

        readonly Dictionary<TypeDesc, bool> _relevant = new();

        /// <summary>A value of the static type may be an object on a cycle of the type graph.</summary>
        bool Relevant(TypeDesc? t)
        {
            if (t == null) return true;
            if (t.IsValueType || t.IsPointer || t.IsByRef || t.IsFunctionPointer || t.IsString) return false;
            if (_relevant.TryGetValue(t, out bool r)) return r;
            r = false;
            foreach (int i in ConeIds(t)) if (OnCycle(i)) { r = true; break; }
            if (t.IsGenericParameter) r = true;
            return _relevant[t] = r;
        }

        readonly Dictionary<(MethodDesc, ulong), (bool Ok, byte Ret)> _closed = new();
        readonly List<(MethodDesc, ulong)> _closedStack = [];
        bool _closedAssumed;
        int _closedBodies;

        /// <summary>Every return of the method is null or a new object, as the comment at the top says.</summary>
        internal bool ClosedReturn(MethodDesc m)
        {
            if (Groups.NoTreeStores) return false;
            if (m.Signature.ReturnType.IsValueType) return false;
            var (ok, ret) = ClosedBody(m, 0);
            return ok && ret == TNew;
        }

        /// <summary>The method keeps the discipline with the parameters of the mask new (bit i: argument i, this 0 for an
        /// instance method), and what it returns. A call of the method from its own body with the same mask is taken as
        /// keeping it with its result new (an induction over the depth of the calls), kept only when the body then shows
        /// exactly that; any other cycle of calls is taken as not keeping it, so no result rests on an assumption that
        /// was not checked.</summary>
        (bool Ok, byte Ret) ClosedBody(MethodDesc m, ulong mask)
        {
            var key = (m, mask);
            if (_closed.TryGetValue(key, out var r)) return r;
            int at = _closedStack.IndexOf(key);
            if (at >= 0)
            {
                if (at == _closedStack.Count - 1) { _closedAssumed = true; return (true, TNew); }
                return (false, TMixed);
            }
            if (S.HeldBody(m) is not { } body || body.Args.Length > 63 || ++_closedBodies > 4000) return _closed[key] = (false, TMixed);
            bool outer = _closedAssumed;
            _closedAssumed = false;
            _closedStack.Add(key);
            r = new ClosedScan(this, m, body, mask).Run();
            _closedStack.RemoveAt(_closedStack.Count - 1);
            if (_closedAssumed && !(r.Ok && r.Ret == TNew)) r = (false, TMixed);
            _closedAssumed = outer;
            // (a nested result that met a method further out on the stack is false, so it holds whatever that one gives)
            return _closed[key] = r;
        }

        /// <summary>One body's states and checks for ClosedBody.</summary>
        sealed class ClosedScan
        {
            readonly GroupBuilder G;
            readonly MethodDesc M;
            readonly Body B;
            readonly ulong Mask;
            readonly Dictionary<Node, byte> _t = new();

            public ClosedScan(GroupBuilder g, MethodDesc m, Body b, ulong mask) { G = g; M = m; B = b; Mask = mask; }

            static bool IsRefValue(Node n) => n.Kind == VK.Ref;

            byte T(Node n) => n.Kind != VK.Ref ? TOld : _t.TryGetValue(n, out var t) ? t : TOld;

            static byte Join(byte a, byte b) => a == b ? a : TMixed;

            public (bool, byte) Run()
            {
                // (the states, to a fixed point over the phis: a value's state only joins upward, Old or New to Mixed)
                for (int pass = 0; pass < 8; pass++)
                {
                    bool changed = false;
                    foreach (var b in B.Blocks)
                    {
                        foreach (var p in b.Phis)
                        {
                            if (!IsRefValue(p)) continue;
                            byte acc = 255;
                            foreach (var a in p.A)
                            {
                                if (a.Op == Opc.LdNull) continue;
                                if (!IsRefValue(a)) { acc = TMixed; break; }
                                if (!_t.TryGetValue(a, out var ta)) continue;   // (not known yet: the next pass)
                                acc = acc == 255 ? ta : Join(acc, ta);
                            }
                            if (acc == 255) continue;
                            if (!_t.TryGetValue(p, out var old)) { _t[p] = acc; changed = true; }
                            else { var j = Join(old, acc); if (j != old) { _t[p] = j; changed = true; } }
                        }
                        foreach (var n in b.Code)
                        {
                            if (!IsRefValue(n)) continue;
                            byte t = Value(n);
                            if (!_t.TryGetValue(n, out var old)) { _t[n] = t; changed = true; }
                            else if (old != t) { var j = Join(old, t); if (j != old) { _t[n] = j; changed = true; } }
                        }
                    }
                    if (!changed) break;
                    if (pass == 7) { if (Groups.Trace == "2") Console.Error.WriteLine($"groups: no builder {StableKey.Of(M)} mask {Mask}: no fixed point"); return (false, TMixed); }
                }
                // (the checks)
                byte ret = 255;
                foreach (var b in B.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (!Check(n)) { if (Groups.Trace == "2") Console.Error.WriteLine($"groups: no builder {StableKey.Of(M)} mask {Mask}: {n.Op} {n.X} [{string.Join(",", n.A.Select(a => a.Op + ":" + (a.Kind == VK.Ref ? T(a).ToString() : "-")))}]"); return (false, TMixed); }
                        if (n.Op == Opc.Ret && n.A.Length == 1 && n.A[0].Kind == VK.Ref && n.A[0].Op != Opc.LdNull)
                            ret = ret == 255 ? T(n.A[0]) : Join(ret, T(n.A[0]));
                    }
                return (true, ret == 255 ? TOld : ret);
            }

            /// <summary>A reference value's state.</summary>
            byte Value(Node n)
            {
                switch (n.Op)
                {
                    case Opc.Arg: return n.I >= 0 && n.I < 64 && (Mask & (1UL << (int)n.I)) != 0 ? TNew : TOld;
                    case Opc.LdNull or Opc.LdStr or Opc.LdSFld or Opc.CatchVal or Opc.VarLd or Opc.TypeOf or Opc.LdToken: return TOld;
                    case Opc.NewObj when n.Type is { IsValueType: false } && !(n.Type?.IsDelegate ?? false): return TNew;
                    case Opc.NewArr: return TNew;
                    case Opc.LdFld when n.A.Length > 0 && n.A[0].Kind == VK.Ref: return Read(T(n.A[0]), n.X as FieldDesc, null, true);
                    case Opc.LdElem when n.A.Length > 0 && n.A[0].Kind == VK.Ref: return Read(T(n.A[0]), null, ElemOf(n.A[0]), true);
                    case Opc.LdFld when n.A.Length > 0: return AddrState(n.A[0], true);
                    case Opc.LdInd or Opc.LdObj when n.A.Length > 0: return AddrState(n.A[0], true);
                    case Opc.CastClass or Opc.IsInst when n.A.Length > 0: return T(n.A[0]);
                    case Opc.Call when n.X is MethodDesc cm: return CallResult(n, cm);
                    default:
                        foreach (var a in n.A) if (a.Kind == VK.Ref && T(a) != TOld) return TMixed;
                        return TOld;
                }
            }

            static TypeDesc? ElemOf(Node arr) => arr.Type is ArrayType at ? at.ElementType : null;

            /// <summary>What a read out of an object in state c gives, through field f or an element of type e: out of a new
            /// object, New unless some builder stored an old value there (NewRead); out of an old one, Old; else Mixed.</summary>
            byte Read(byte c, FieldDesc? f, TypeDesc? e, bool read)
            {
                if (c == TOld) return TOld;
                if (c != TNew) return TMixed;
                bool old = f != null ? G.OldIntoField(f, read) : G.OldIntoElem(e, read);
                return old ? TNewRead : TNew;
            }

            /// <summary>The state of what is at an address (a field's or element's value, or the struct there): Mixed when
            /// not placed. A struct field of a struct field goes through the outer one.</summary>
            byte AddrState(Node a, bool read = false)
            {
                switch (a.Op)
                {
                    case Opc.LdFldA when a.A.Length > 0:
                    {
                        byte c = a.A[0].Kind == VK.Ref ? T(a.A[0]) : AddrState(a.A[0], read);
                        return a.X is FieldDesc f ? Read(c, f, null, read) : TMixed;
                    }
                    case Opc.LdElemA when a.A.Length > 0:
                        return Read(a.A[0].Kind == VK.Ref ? T(a.A[0]) : TMixed, null, ElemOf(a.A[0]), read);
                    case Opc.LdSFldA: return TOld;
                    default: return TMixed;
                }
            }

            /// <summary>The object state of the container a store through the address writes, and the key it writes.</summary>
            (byte C, FieldDesc? F, TypeDesc? E, bool Elem) AddrTarget(Node a)
            {
                switch (a.Op)
                {
                    case Opc.LdFldA when a.A.Length > 0 && a.X is FieldDesc f:
                        return (a.A[0].Kind == VK.Ref ? T(a.A[0]) : AddrState(a.A[0], true), f, null, false);
                    case Opc.LdElemA when a.A.Length > 0:
                        return (a.A[0].Kind == VK.Ref ? T(a.A[0]) : TMixed, null, ElemOf(a.A[0]), true);
                    case Opc.LdSFldA: return (TOld, null, null, false);
                    default: return (TMixed, null, null, false);
                }
            }

            /// <summary>The targets of a call (null: not all known).</summary>
            IReadOnlyList<MethodDesc>? Targets(Node n, MethodDesc cm)
            {
                if ((CallKind)n.Sub == CallKind.Direct) return [cm];
                var ts = G.S.CallTargetsOf(M, n.Id) ?? G.S.CallTargets(n);
                return ts is { Count: > 0 } ? ts.ToList() : null;
            }

            ulong ArgMask(Node n, int shift)
            {
                ulong mask = 0;
                for (int i = 0; i < n.A.Length; i++)
                    if (n.A[i].Kind == VK.Ref && T(n.A[i]) != TOld && i + shift < 64) mask |= 1UL << (i + shift);
                return mask;
            }

            bool AnyMixedArg(Node n) { foreach (var a in n.A) if (a.Kind == VK.Ref && T(a) is TMixed or TNewRead) return true; return false; }

            byte CallResult(Node n, MethodDesc cm)
            {
                if (cm.Signature.ReturnType.IsValueType) return TOld;
                if (ArrayCopyRole(cm, 0) != 0) return TOld;
                if (AnyMixedArg(n)) return TMixed;
                ulong mask = ArgMask(n, 0);
                if (Targets(n, cm) is not { } ts) return mask == 0 ? TOld : TMixed;
                byte acc = 255;
                foreach (var t in ts)
                {
                    var (ok, ret) = G.ClosedBody(t, mask);
                    // (with no new argument a callee that is no builder makes nothing of ours: what it returns is old)
                    byte r = ok ? ret : mask == 0 ? TOld : TMixed;
                    acc = acc == 255 ? r : Join(acc, r);
                }
                return acc == 255 ? TMixed : acc;
            }

            /// <summary>The value may go into a new object: it is new, of a type on no cycle, or a persistent static's.</summary>
            bool FitsNew(Node v)
            {
                if (v.Op == Opc.LdNull || v.Kind != VK.Ref && !(v.Kind == VK.Struct && Il2Wasm.IL.Ir.Kinds.Counted(v.Type!))) return true;
                if (v.Kind == VK.Struct) return !G.Relevant(v.Type) && !StructHolds(v.Type!);
                byte t = T(v);
                if (t is TNew or TNewRead) return true;
                if (t == TMixed) return false;
                return !G.Relevant(v.Type) || PersistentRead(v, 0) || G.Inert(v);
            }

            /// <summary>A struct whose references are all of types on no cycle (it is a value: it has no identity to share).</summary>
            bool StructHolds(TypeDesc st)
            {
                foreach (var f in GroupBuilder.InstanceFields(st))
                    if (Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType) && (f.FieldType.IsValueType ? StructHolds(f.FieldType) : G.Relevant(f.FieldType))) return true;
                return false;
            }

            bool PersistentRead(Node v, int depth)
            {
                if (depth > 6) return false;
                return v.Op switch
                {
                    Opc.LdSFld when v.X is FieldDesc f && f.IsStatic && f.IsInitOnly && !f.IsThreadStatic => G.S.Persistent(f),
                    Opc.CastClass or Opc.IsInst when v.A.Length > 0 => PersistentRead(v.A[0], depth + 1),
                    _ => false,
                };
            }

            /// <summary>A store of v into an object in state c, through field f or an element of type e (Elem). An old value
            /// stored into an object that may be new is recorded against its key, unless it is inert.</summary>
            bool Store(byte c, Node v, FieldDesc? f, TypeDesc? e, bool elem, Node? path = null)
            {
                byte t = v.Kind == VK.Ref ? T(v) : TOld;
                if (v.Op == Opc.LdNull) return true;
                if (t != TOld && c != TNew) return false;        // (a new object escapes, or may)
                if (c == TOld) return true;
                if (c == TMixed) return false;
                if (!FitsNew(v)) return false;
                if (t == TOld && v.Kind is VK.Ref or VK.Struct && !(v.Kind == VK.Ref && G.Inert(v)))
                {
                    if (f != null) G.RecordOldIntoField(f);
                    else if (elem) G.RecordOldIntoElem(e);
                    else return false;
                    // (through an address: the struct fields and elements on the way are keys of what was stored too)
                    for (var a = path; a != null && a.A.Length > 0; a = a.A[0].Kind == VK.Ref ? null : a.A[0])
                    {
                        if (a.Op == Opc.LdFldA && a.X is FieldDesc pf) G.RecordOldIntoField(pf);
                        else if (a.Op == Opc.LdElemA) G.RecordOldIntoElem(ElemOf(a.A[0]));
                        else break;
                    }
                }
                return true;
            }

            bool Check(Node n)
            {
                switch (n.Op)
                {
                    case Opc.StFld when n.A.Length > 1:
                        return Store(n.A[0].Kind == VK.Ref ? T(n.A[0]) : AddrState(n.A[0], true), n.A[1], n.X as FieldDesc, null, false, n.A[0].Kind == VK.Ref ? null : n.A[0]);
                    case Opc.StElem when n.A.Length > 2:
                        return Store(T(n.A[0]), n.A[2], null, ElemOf(n.A[0]), true);
                    case Opc.StInd when n.A.Length > 1:
                    {
                        if (n.A[1].Kind is not (VK.Ref or VK.Struct)) return true;
                        var (c, f, e, isElem) = AddrTarget(n.A[0]);
                        return Store(c, n.A[1], f, e, isElem, n.A[0].A.Length > 0 && n.A[0].A[0].Kind != VK.Ref ? n.A[0].A[0] : null);
                    }
                    case Opc.StSFld when n.A.Length > 0:
                        return n.A[^1].Kind != VK.Ref || T(n.A[^1]) == TOld;
                    case Opc.VarSt when n.A.Length > 0:
                        return n.A[^1].Kind != VK.Ref || T(n.A[^1]) == TOld;
                    case Opc.Throw when n.A.Length > 0:
                        return T(n.A[0]) == TOld;
                    case Opc.InitObj or Opc.CpBlk or Opc.InitBlk:
                        return n.Op == Opc.InitObj || n.A.All(a => a.Kind != VK.Ref || T(a) == TOld) && n.A.All(a => AddrStateOk(a));
                    case Opc.NewObj when n.X is MethodDesc ctor:
                    {
                        if (n.Type is { IsDelegate: true })
                            return n.A.All(a => a.Kind != VK.Ref || T(a) == TOld || false) ;
                        if (n.Type is { IsValueType: true }) return n.A.All(a => a.Kind != VK.Ref || T(a) == TOld);
                        // (the constructor runs with its this new, and the arguments as they are)
                        if (AnyMixedArg(n)) return false;
                        ulong mask = 1UL | ArgMask(n, 1);
                        return G.ClosedBody(ctor, mask).Ok || ctor.OwningType.IsObject;
                    }
                    case Opc.Call when n.X is MethodDesc cm:
                    {
                        int role0 = ArrayCopyRole(cm, 0), move0 = BodyScan.MoveRole(cm, 0);
                        if (role0 != 0 || move0 != 0 || BodyScan.MoveRole(cm, 1) != 0)
                        {
                            // (Array.Copy and the runtime's item moves: the source array's elements into the destination's;
                            // GrowInto also stores the destination into its container's slot, a store of it into the container)
                            int si = 0, di = cm.Signature.Length == 3 ? 1 : 2;
                            if (role0 == 0) { si = move0 == 3 ? 1 : 0; di = 2; }
                            if (n.A.Length <= di) return false;
                            if (move0 == 3 && !Store(T(n.A[0]), n.A[di], null, null, false)) return false;
                            byte src = T(n.A[si]), dst = T(n.A[di]);
                            if (src is TMixed or TNewRead || dst is TMixed or TNewRead) return false;
                            if (src != TOld && dst != TNew) return false;
                            if (dst == TOld) return true;
                            // (the source's elements into a new array: a new source's are new or fit it (NewRead: Read's key
                            // covers them), an old source's are old, recorded against the destination's elements)
                            if (src == TNew) { if (G.OldIntoElem(ElemOf(n.A[si]), true)) G.RecordOldIntoElem(ElemOf(n.A[di])); return true; }
                            if (n.A[di].Type is ArrayType at && !G.Relevant(at.ElementType)) { G.RecordOldIntoElem(at.ElementType); return true; }
                            return false;
                        }
                        ulong mask = ArgMask(n, 0);
                        if (mask == 0) return true;
                        if (AnyMixedArg(n)) return false;
                        if (Targets(n, cm) is not { } ts) return false;
                        foreach (var t in ts) if (!G.ClosedBody(t, mask).Ok) return false;
                        return true;
                    }
                    case Opc.CallI or Opc.Intrinsic or Opc.Box or Opc.CreateSpan or Opc.MkRefAny or Opc.LdFldA or Opc.LdElemA or Opc.LocA:
                        // (a new object handed where the analysis does not follow: an indirect call, an intrinsic, a box of it)
                        return n.Op is Opc.LdFldA or Opc.LdElemA ? AddrUsesOk(n) : n.A.All(a => a.Kind != VK.Ref || T(a) == TOld);
                }
                return true;
            }

            bool AddrStateOk(Node a) => a.Kind != VK.Ptr || AddrState(a) == TOld;

            /// <summary>An address into a new object is used only by loads and stores through it (which Check sees).</summary>
            bool AddrUsesOk(Node addr)
            {
                if (addr.A.Length == 0 || addr.A[0].Kind != VK.Ref || T(addr.A[0]) == TOld) return true;
                foreach (var b in B.Blocks)
                    foreach (var u in b.Code)
                        for (int j = 0; j < u.A.Length; j++)
                            if (u.A[j] == addr && !(j == 0 && u.Op is Opc.LdInd or Opc.LdObj or Opc.StInd or Opc.LdFld or Opc.StFld or Opc.LdFldA)) return false;
                return true;
            }

            static int ArrayCopyRole(MethodDesc m, int j)
            {
                if (m.OwningType is not MetadataType { } t || t.GetName() != "Array" || t.GetNamespace() != "System" || m.GetName() is not ("Copy" or "ConstrainedCopy") || !m.Signature.IsStatic) return 0;
                int n = m.Signature.Length;
                if (n == 3) return j == 0 ? 1 : j == 1 ? 2 : 3;
                if (n == 5) return j == 0 ? 1 : j == 2 ? 2 : 3;
                return 0;
            }
        }

        // ---- the store

        readonly Dictionary<Body, List<(Node User, int Index)>[]> _treeUsers = new();

        List<(Node User, int Index)> TreeUsersOf(Body b, Node n)
        {
            if (!_treeUsers.TryGetValue(b, out var users))
            {
                users = new List<(Node, int)>[b.ValueCount];
                foreach (var bl in b.Blocks)
                {
                    foreach (var x in bl.Phis) for (int j = 0; j < x.A.Length; j++) if (x.A[j].Id < users.Length) (users[x.A[j].Id] ??= []).Add((x, j));
                    foreach (var x in bl.Code) for (int j = 0; j < x.A.Length; j++) if (x.A[j].Id < users.Length) (users[x.A[j].Id] ??= []).Add((x, j));
                }
                _treeUsers[b] = users;
            }
            return n.Id < users.Length && users[n.Id] is { } l ? l : [];
        }

        static bool Harmless(Node u) => u.Op is Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release;

        /// <summary>The store `store` of v (its value operand at index vi) in m is a tree store.</summary>
        internal bool TreeStore(MethodDesc m, Body b, Node store, Node v, int vi)
        {
            if (Groups.NoTreeStores) return false;
            if (v.Kind != VK.Ref) return false;
            if (Groups.TreeStoresBreak && v.Op == Opc.Call) return true;
            if (v.Op == Opc.Call) return BuilderResultOnlyFor(m, b, v, store, vi);
            if (v.Op == Opc.Arg) return ArgClosed(m, (int)v.I) && ParamUsesOk(m, b, v);
            return false;
        }

        /// <summary>v is a builder call's result whose one use (harmless ones aside) is operand vi of `user`.</summary>
        bool BuilderResultOnlyFor(MethodDesc m, Body b, Node v, Node user, int vi)
        {
            if (v.X is not MethodDesc cm) return false;
            var targets = (CallKind)v.Sub == CallKind.Direct ? [cm] : S.CallTargetsOf(m, v.Id) ?? S.CallTargets(v);
            if (targets is not { Count: > 0 }) return false;
            foreach (var t in targets) if (!ClosedReturn(t)) return false;
            int uses = 0;
            foreach (var (u, j) in TreeUsersOf(b, v))
            {
                if (Harmless(u)) continue;
                if (u != user || j != vi) return false;
                uses++;
            }
            return uses == 1;
        }

        readonly Dictionary<(MethodDesc, int), bool> _argClosed = new();

        /// <summary>Every call of the method passes for parameter i a builder's result used only there, or a parameter of
        /// its own that is one in turn (and used so): the method is called only directly from the IR.</summary>
        bool ArgClosed(MethodDesc m, int i)
        {
            if (_argClosed.TryGetValue((m, i), out bool r)) return r;
            _argClosed[(m, i)] = false;
            r = !m.IsConstructor && S._externalParams is { } ext && !ext.Contains(m) && S.ExternalRoots is { } roots && !roots.Contains(m);
            var sites = _treeCalls?.GetValueOrDefault(m) ?? [];
            // (a virtual method: also every slot call that may run it, and none whose address is taken under its name)
            if (r && m.IsVirtual) { if (VirtualSites(m) is { } vs) sites = [.. sites, .. vs]; else r = false; }
            if (r && sites.Count == 0) r = false;
            if (r)
                foreach (var (caller, call) in sites)
                {
                    if (call.Op != Opc.Call || call.Sub != (byte)CallKind.Direct && !m.IsVirtual || i >= call.A.Length || S.HeldBody(caller) is not { } cb) { r = false; break; }
                    var a = call.A[i];
                    if (a.Op == Opc.Call) { if (!BuilderResultOnlyFor(caller, cb, a, call, i)) { r = false; break; } continue; }
                    if (a.Op == Opc.Arg && ArgClosed(caller, (int)a.I) && ParamUsesOk(caller, cb, a)) continue;
                    r = false; break;
                }
            return _argClosed[(m, i)] = r;
        }

        Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>>? _treeCalls;
        Dictionary<MethodDesc, List<(MethodDesc Caller, Node Call)>>? _virtualCalls;
        HashSet<string>? _addressTakenNames;

        /// <summary>The slot calls (not direct) of the whole program that may run m (CallTargets: complete, the slot's
        /// every implementation when the receiver's types are not known). Null when a method of m's name has its address
        /// taken (a delegate may call it with anything).</summary>
        List<(MethodDesc Caller, Node Call)>? VirtualSites(MethodDesc m)
        {
            if (_virtualCalls == null)
            {
                _virtualCalls = new();
                _addressTakenNames = new(StringComparer.Ordinal);
                foreach (var cm in S.Methods.Items)
                {
                    if (S.HeldBody(cm) is not { } body) continue;
                    foreach (var b in body.Blocks)
                        foreach (var n in b.Code)
                        {
                            if (n.Op is Opc.LdFtn or Opc.LdVirtFtn && n.X is MethodDesc fm) _addressTakenNames.Add(fm.GetName());
                            if (n.Op != Opc.Call || (CallKind)n.Sub == CallKind.Direct || n.X is not MethodDesc) continue;
                            var ts = S.CallTargetsOf(cm, n.Id) ?? S.CallTargets(n);
                            foreach (var t in ts) { if (!_virtualCalls.TryGetValue(t, out var l)) _virtualCalls[t] = l = []; l.Add((cm, n)); }
                        }
                }
            }
            if (_addressTakenNames!.Contains(m.GetName())) return null;
            return _virtualCalls.GetValueOrDefault(m) ?? [];
        }

        /// <summary>The parameter's uses: each the value of a store or an argument of a call, at most one on any path
        /// (so on the way to any one of them nothing else used it), none in a protected region (a handler could reach a
        /// second one after the first), and no call given it twice. What a callee does with it is the callee's own
        /// sites' proof.</summary>
        bool ParamUsesOk(MethodDesc m, Body b, Node p)
        {
            var uses = new List<Node>();
            foreach (var (u, j) in TreeUsersOf(b, p))
            {
                if (Harmless(u)) continue;
                bool ok = u.Op switch
                {
                    Opc.StFld => j == 1,
                    Opc.StElem => j == 2,
                    Opc.Call => u.X is MethodDesc,
                    _ => false,
                };
                if (!ok || uses.Contains(u) || InTry(u.Block)) return false;
                uses.Add(u);
            }
            return AtMostOnce(uses);
        }

        static bool InTry(Block b)
        {
            for (var r = b.Region; r != null; r = r.Parent) if (r.Kind == RegionKind.Try) return true;
            return false;
        }

        /// <summary>No path runs through two of the nodes (nor through one twice: no loop around it).</summary>
        static bool AtMostOnce(List<Node> uses)
        {
            if (uses.Count == 0) return true;
            foreach (var u in uses)
            {
                // (the blocks reachable from u's block, past u: none may hold another use, nor u's own block again)
                var start = u.Block;
                var seen = new HashSet<Block>();
                var work = new Stack<Block>();
                foreach (var s in start.Succs) work.Push(s);
                while (work.Count > 0)
                {
                    var x = work.Pop();
                    if (!seen.Add(x)) continue;
                    if (x == start) return false;
                    foreach (var s in x.Succs) work.Push(s);
                }
                foreach (var w in uses)
                {
                    if (w == u) continue;
                    if (w.Block == start) return false;
                    if (seen.Contains(w.Block)) return false;
                }
            }
            return true;
        }
    }
}
