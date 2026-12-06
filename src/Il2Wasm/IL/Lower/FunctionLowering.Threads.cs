#nullable enable
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// The threaded build's loads and stores of references in memory (Threads.cs; docs/MEMORY-IR.md 6.5): a load that
// takes a count reads and counts under the place's lock (rt.load_retain), a store that releases the old value
// exchanges it under the lock (rt.store_ref), so a load racing with a store sees the old value still counted or the
// new one. A frame's own variables, thread statics and initializing stores stay plain. A single-threaded build is as
// before, byte for byte. IL2WASM_NO_LOCKED_REFS=1: plain loads and stores in the threaded build too (a measurement:
// racy programs are then not memory-safe).
sealed partial class FunctionLowering
{
    static readonly bool s_noLockedRefs = System.Environment.GetEnvironmentVariable("IL2WASM_NO_LOCKED_REFS") == "1";
    static readonly bool s_traceLoads = System.Environment.GetEnvironmentVariable("IL2WASM_IL_THREADS_LOADS") == "1";
    static readonly bool s_noArgAddresses = System.Environment.GetEnvironmentVariable("IL2WASM_NO_ARG_ADDRESSES") == "1";
    static readonly bool s_noPlainRegions = System.Environment.GetEnvironmentVariable("IL2WASM_NO_PLAIN_REGIONS") == "1";
    readonly System.Collections.Generic.HashSet<Node> _addrPhis = new();
    static bool LockedRefs => IlCompiler.ThreadBuild && !s_noLockedRefs;

    // ---- thread escape (Memory/Threads.cs): plain counts and plain slots for what no other thread can reach

    /// <summary>The value's objects may be reached by another thread (the threaded build; always false without).</summary>
    /// <summary>The counts in the part protocol's own runtime code (Rt.PartAttach and its kin, Rt.UpStore) are of owners, lists and
    /// parts, which a threaded build takes only where no other thread can reach them (Memory/Groups.cs PartsThreadLocal): the
    /// plain counts. False without threads (rt.retain is plain there).</summary>
    internal bool InPartProtocol => IlCompiler.ThreadBuild && _body.Method is { } pm && pm.OwningType is MetadataType { } pt && pt.GetName() == "Rt" && pt.GetNamespace() == "Il2Wasm.Runtime"
        && (pm.GetName().StartsWith("Part", System.StringComparison.Ordinal) || pm.GetName() == "UpStore") && pm.GetName() is not ("PartWeak" or "PartMarked" or "PartHolder" or "PartLink");

    bool Shares(Node v) => IlCompiler.ThreadBuild && (LateMethod || C.Solution is not { } sol || (s_sendablePlain ? SharedOrSendableMember(sol, v) : sol.ThreadEscape.MayShareNode(_body.Method, v)));

    /// <summary>SHIFT-3.md 2.4 (design-lead-3's split): a Sendable value's counts, and the loads and stores of the slots of a
    /// Sendable container, are plain: no two threads ever hold a Sendable object (SPEC 4.5), and the put and the take that move
    /// it (an exchange, or the place lock) order every plain count the two threads make. IL2WASM_SENDABLE_PLAIN=1 turns it on:
    /// off by default until piece handoff's classes are right for a capture every thread holds (t649).</summary>
    // (rule 2 of design-lead-3's MERGED 00:34: a Sendable object that may be a cycle group's member, or a part, keeps the
    // atomic counts: group membership wins. The same type test as the loop-free counts', Threads.cs CountWithoutLoopAt)
    bool SharedOrSendableMember(ProgramSolution sol, Node v) => sol.ThreadEscape.OfNode(_body.Method, v) switch
    {
        ThreadClass.Shared => true,
        ThreadClass.Sendable => !C.CountWithoutLoopAt(_body.Method, v),
        _ => false,
    };
    static readonly bool s_sendablePlain = System.Environment.GetEnvironmentVariable("IL2WASM_SENDABLE_PLAIN") == "1";

    /// <summary>This function was imported after the thread escape analysis (a late import: a runtime function generated code calls, a
    /// generic instantiation only a later round names): it is outside the analysis' call graph, so the statics it touches look the
    /// main thread's alone, and nothing it loads or counts can be taken for local. In a threaded build everything it does is shared: its
    /// static accesses, its Interlocked operations and addresses, its counts. (The proper fix is to hand late requests to the analysis,
    /// NeedLog.LateMethods(); until then this is sound and slow only for these functions. IL2WASM_NO_LATE_SHARED=1: as before.)</summary>
    bool LateMethod => IlCompiler.ThreadBuild && !s_noLateShared && C.Solution is { } lsol && !lsol.Covers(_body.Method);
    static readonly bool s_noLateShared = System.Environment.GetEnvironmentVariable("IL2WASM_NO_LATE_SHARED") == "1";

    /// <summary>rt.retain for a value another thread may reach, rt.retain_plain for one no other thread can (the
    /// threaded build; rt.retain, which is plain, without threads).</summary>
    static readonly bool s_noPlainLinkedStores = System.Environment.GetEnvironmentVariable("IL2WASM_NO_PLAIN_LINKED_STORES") == "1";
    /// <summary>The count of a value stored into a linked (cycle-capable), part or delegate slot: the plain one where the value's objects
    /// can be reached by no other thread, as every other store's. IL2WASM_NO_PLAIN_LINKED_STORES=1: always the atomic one.</summary>
    static readonly bool s_tracePlainCounts = System.Environment.GetEnvironmentVariable("IL2WASM_TRACE_PLAIN_COUNTS") == "1";
    WasmFunction StoreRetainFn(Node v) => s_noPlainLinkedStores ? C.Rt.Retain : RetainFn(v);
    WasmFunction RetainFn(Node v) => CountFn(v, "retain", true);
    WasmFunction ReleaseFn(Node v) => CountFn(v, "release", false);
    WasmFunction CountFn(Node v, string what, bool retain)
    {
        // (the functions are asked for only when used: asking makes them)
        if (!IlCompiler.ThreadBuild) return retain ? C.Rt.Retain : C.Rt.Release;
        // (the part protocol's own code: every count in it is of a local pair, InPartProtocol)
        if (InPartProtocol || !Shares(v)) { if (s_tracePlainCounts) System.Console.Error.WriteLine("PLAINCOUNT " + what + " in " + _body.Method + " of " + v.Op + " " + v.Type); return retain ? C.RetainPlain : C.ReleasePlain; }
        // (an object no type of which can be a group's member or a part: one atomic add or sub, no loop, SHIFT-3.md 2.4.2)
        if (CountWithoutLoop(v)) return retain ? C.RetainAdd : C.ReleaseSub;
        if (s_traceLoads) System.Console.Error.WriteLine("threads: atomic " + what + " in " + _body.Method + " of " + v.Op + " " + v.Type + " " + (v.X?.ToString() ?? "") + " (" + (C.Solution is { } so2 ? so2.ThreadEscape.DescribeShared(_body.Method, v) : "") + "; exact " + (C.Solution is { } so ? string.Join(",", so.ExactTypes(_body.Method, v)?.Select(t => t.ToString()) ?? new[] { "unknown" }) : "-") + ")");
        return retain ? C.Rt.Retain : C.Rt.Release;
    }
    /// <summary>The objects a shared count at this site can be of are never a cycle group's member, a part or a part list
    /// (SHIFT-3.md 2.4.2, IThreadFacts.CountWithoutLoop until piece handoff provides it): their count word is only ever a
    /// positive count, 0 (being destroyed by the thread that took the last reference) or -1 (immortal), so the count is one
    /// atomic add or sub after a read of the word (rt.retain_add, rt.release_sub, Threads.cs). The value's exact types when
    /// the type sets know them, else every cycle-capable and part type its static type admits. IL2WASM_NO_LOOPFREE_COUNTS=1:
    /// the compare-and-swap loop everywhere.</summary>
    bool CountWithoutLoop(Node v)
    {
        if (s_noLoopFree || !IlCompiler.ThreadBuild || LateMethod) return false;
        return C.CountWithoutLoopAt(_body.Method, v);
    }
    static readonly bool s_noLoopFree = System.Environment.GetEnvironmentVariable("IL2WASM_NO_LOOPFREE_COUNTS") == "1";

    /// <summary>The release of a frame variable's value (by its declared type).</summary>
    WasmFunction ReleaseVarFn(int i) => IlCompiler.ThreadBuild && (InPartProtocol || !LateMethod && !C.SharesType(_body.Vars[i].Type)) ? C.ReleasePlain : C.Rt.Release;
    /// <summary>The release of the old value a store replaces in the slot of this site (by the slot's type set).</summary>
    WasmFunction ReleaseOldFn(Node site, TypeDesc t) => IlCompiler.ThreadBuild && (InPartProtocol || !LateMethod && !C.SharesSlot(site, t)) ? C.ReleasePlain : C.Rt.Release;

    /// <summary>The slot a load or store at this site reads or writes may be another thread's to read or store: an
    /// object's field or element another thread may reach, a static a worker touches, or a place known only by its
    /// address (a frame variable's own is not).</summary>
    bool SlotShared(Node site)
    {
        if (!IlCompiler.ThreadBuild) return false;
        if (LateMethod) return true;
        switch (site.Op)
        {
            case Opc.LdFld: case Opc.StFld: case Opc.LdElem: case Opc.StElem: return Place(site.A[0]);
            case Opc.LdSFld: case Opc.StSFld: return site.X is FieldDesc f && !f.IsThreadStatic && (RuntimeStatic(f) || C.Solution?.ThreadEscape.WorkerStatic(f) != false);
            case Opc.LdInd: case Opc.StInd: case Opc.LdObj: return AddressShared(site.A[0]);
            default: return true;
        }
    }

    /// <summary>An Atomic.* intrinsic's location (its first argument) is one no other thread can reach: its operation may be
    /// the plain one (Interlocked, Volatile and the Lock's state words on an object that stays on one thread).
    /// IL2WASM_NO_PLAIN_ATOMICS=1: always the atomic instruction.</summary>
    internal bool UnsharedLocation(Node call) => UnsharedLocationCore(call) is var u && (!u || TracePlain(call)) && u;

    static readonly bool s_tracePlain = System.Environment.GetEnvironmentVariable("IL2WASM_TRACE_PLAIN_ATOMICS") == "1";
    bool TracePlain(Node call) { if (s_tracePlain) System.Console.Error.WriteLine("PLAIN ATOMIC in " + _body.Method + " : " + call.X); return true; }

    bool UnsharedLocationCore(Node call) => IlCompiler.ThreadBuild && !s_noPlainAtomics && call.A.Length > 0 && call.A[0].Kind != VK.Ref && !AddressShared(call.A[0]) && call.A[0].Type is ByRefType or PointerType or null && LocationIsKnown(call.A[0]);

    /// <summary>A static of the runtime's own classes (Il2Wasm.Runtime): the runtime functions generated code calls (the part
    /// protocol's slow paths, a table's lock) are imported after the thread escape analysis ran, so the statics they touch are not
    /// among the ones "a worker touches" and would pass for the main thread's alone, their Interlocked operations plain. Always shared.</summary>
    static bool RuntimeStatic(FieldDesc f) => f.OwningType is MetadataType { } t && t.GetNamespace() == "Il2Wasm.Runtime";

    // (a raw pointer made from an integer is no address the analysis knows; only addresses of fields, elements and frame variables count)
    bool LocationIsKnown(Node a) => a.Op is Opc.LdFldA or Opc.LdElemA or Opc.LdSFldA or Opc.LocA or Opc.Arg;
    static readonly bool s_noPlainAtomics = System.Environment.GetEnvironmentVariable("IL2WASM_NO_PLAIN_ATOMICS") == "1";

    /// <summary>A container: an object (its value's sharing) or an address.</summary>
    bool Place(Node c) => c.Kind == VK.Ref ? Shares(c) : AddressShared(c);

    bool AddressShared(Node a)
    {
        if (LateMethod) return true;
        switch (a.Op)
        {
            case Opc.LdFldA: return a.A.Length == 0 || Place(a.A[0]);
            case Opc.LdElemA: return Shares(a.A[0]);
            case Opc.LdSFldA: return a.X is FieldDesc f && !f.IsThreadStatic && (RuntimeStatic(f) || C.Solution?.ThreadEscape.WorkerStatic(f) != false);
            case Opc.LocA: return false;
            case Opc.Unbox: return Shares(a.A[0]);
            // (a byref a direct call returns: the keys its result may name; a phi of addresses: any of them)
            case Opc.Call when a.X is MethodDesc rm && (CallKind)a.Sub == CallKind.Direct && C.Solution is { } rsol && !s_noArgAddresses:
                return rsol.AddrRetKeys(rm) is not { } rkeys || rkeys.Any(k => rsol.ThreadEscape.KeyMayBeShared(k));
            case Opc.Phi when !s_noArgAddresses && a.A.Length > 0:
            {
                if (!_addrPhis.Add(a)) return false; // (a cycle through the phi: what its other inputs say)
                bool any = a.A.Any(x => AddressShared(x));
                _addrPhis.Remove(a);
                return any;
            }
            // (a byref parameter: the places the callers' addresses name; a struct's `this` in a frame variable is no one else's)
            case Opc.Arg when a.Type is ByRefType && C.Solution is { } sol && !s_noArgAddresses:
                return sol.AddrParamKeys(_body.Method, (int)a.I) is not { } keys || keys.Any(k => sol.ThreadEscape.KeyMayBeShared(k));
            default: return true;
        }
    }

    /// <summary>The value at the address on the stack plus offset, of type t, counted when the plan says the load takes
    /// a count (the load of LdFld, LdElem, LdSFld, LdInd).</summary>
    void LoadCounted(TypeDesc t, int offset, Node n, bool threadLocal = false)
    {
        // (a take from a handoff slot: one exchange, no lock, Handoffs.cs)
        if (!threadLocal && IlCompiler.ThreadBuild && TryTakeLoad(offset, n)) return;
        if (n.Kind == VK.Ref && LoadRetains(n) && LockedRefs && !threadLocal && SlotShared(n))
        {
            if (s_traceLoads) System.Console.Error.WriteLine($"threads: locked load in {_body.Method} at {n.Op} {n.X} (container {(n.A.Length > 0 ? n.A[0].Op + " " + n.A[0].Type : "-")}, exact {(n.A.Length > 0 && C.Solution is { } so ? string.Join(",", so.ExactTypes(_body.Method, n.A[0])?.Select(t => t.ToString()) ?? new[] { "unknown" }) : "-")})");
            Rc(n, LoadCategory(n));
            if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); }
            E.Call(C.LoadRetainFn);
            return;
        }
        if (n.Volatile && IlCompiler.ThreadBuild) VolatileLoad(t, offset); else Load(t, offset);
        if (n.Kind == VK.Ref && LoadRetains(n)) { Rc(n, LoadCategory(n)); E.Call(RetainFn(n)); }
    }

    /// <summary>A volatile. load in the threaded build (.NET's acquire; seq_cst here, which is stronger and allowed): a
    /// word an atomic load, anything else the plain load followed by atomic.fence, so no load of it is reused or hoisted
    /// out of a loop that waits for another thread's store.</summary>
    void VolatileLoad(TypeDesc t, int offset)
    {
        if (IsWord(t)) { E.Load(WOp.I32AtomicLoad, offset); return; }
        Load(t, offset); E.Emit(WOp.AtomicFence);
    }

    /// <summary>A volatile. store (the value and its address on the stack): .NET's release, a word an atomic store,
    /// anything else atomic.fence then the plain store.</summary>
    internal bool VolatileStore(Node site, TypeDesc t, int offset)
    {
        if (!site.Volatile || !IlCompiler.ThreadBuild) return false;
        if (IsWord(t)) { E.Store(WOp.I32AtomicStore, offset); return true; }
        int v = E.AddLocal(ValOf(Kinds.Of(t) == VK.Struct ? VK.I32 : Kinds.Of(t)));
        E.Set(v); E.Emit(WOp.AtomicFence); E.Get(v); Store(t, offset);
        return true;
    }

    static bool IsWord(TypeDesc t) => Kinds.Of(t) is VK.I32 or VK.Ref or VK.Ptr && Kinds.SizeOf(t) == 4;

    /// <summary>A plain store of a reference whose old value goes (StoreAt), in the threaded build: the new value
    /// exchanged for the old under the place's lock, the old one released.</summary>
    bool StoreRefLocked(int addr, int offset, Node v, bool moved, Node site)
    {
        // (a take's clearing store, or a put into a handoff slot: Handoffs.cs)
        if (IlCompiler.ThreadBuild && TryHandoffStore(addr, offset, v, moved, site)) return true;
        if (!LockedRefs || !SlotShared(site)) return false;
        if (s_traceLoads) System.Console.Error.WriteLine("threads: locked store in " + _body.Method + " at " + site.Op + " " + site.X + " (container " + (site.A.Length > 0 ? site.A[0].Op + " " + site.A[0].Type : "-") + ")");
        int old = E.AddLocal(ValType.I32);
        E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); }
        Get(v); if (!moved) { Rc(site, RcCategory.StoreRetain); E.Call(RetainFn(v)); }
        E.Call(C.StoreRefFn); E.Set(old);
        Rc(site, RcCategory.StoreOld); E.Get(old); E.Call(C.Rt.Release);
        return true;
    }

    /// <summary>A struct with references copied into memory (StoreStruct), in the threaded build: through
    /// IlCompiler.StructStoreLockedFn. A frame variable's own copy stays plain.</summary>
    bool StoreStructLocked(int dst, Node v, TypeDesc t, bool moved, Node site)
    {
        if (!LockedRefs || !Kinds.Counted(t) || site.Op == Opc.VarSt || !OldReleased(site) || !SlotShared(site)) return false;
        E.Get(dst); Get(v); { bool done = false; UniversalLocked(t, moved ? 1 : 0, ref done); if (!done) E.Call(C.StructStoreLockedFn(t, moved)); }
        if (moved) Clear(v);
        return true;
    }

    /// <summary>A struct with references read from memory into a value's own copy (LoadStruct), in the threaded build,
    /// when the copy takes counts.</summary>
    bool LoadStructLocked(Node n, int src, TypeDesc t)
    {
        if (!LockedRefs || !Kinds.Counted(t) || !LoadRetains(n) || !SlotShared(n)) return false;
        Rc(n, LoadCategory(n));
        Get(n); E.Get(src); { bool done = false; UniversalLocked(t, 2, ref done); if (!done) E.Call(C.StructLoadLockedFn(t)); }
        return true;
    }

    /// <summary>Shift 4 piece B's hook (coord/shift-4-univ 23:18 item 6): the locked copy of a struct of a universal type, whose
    /// size is its run-time descriptor's (the per-type helpers above copy only __UniversalCanon's compile-time bytes). The
    /// destination and the source are on the stack; kind 0 a store, 1 a moved store, 2 a load. Sets done when it emitted the
    /// copy; piece B's implementation tests the type itself (Kinds.IsUniversal). Without piece B's file it compiles away.</summary>
    partial void UniversalLocked(TypeDesc t, int kind, ref bool done);

    /// <summary>A store into a slot a cycle can close through, in the threaded build (Lower/Groups.cs's StoreLinked):
    /// the link, the exchange and the unlink are one step, the store's region, with the container's group locked and
    /// the slot's place (Rt.StoreLockIf; Rt.RegionExchange inside a region, rt.store_ref outside one). A store into a
    /// container the analysis proved fresh takes no lock: no other thread can reach it yet.</summary>
    internal int StoreRegionEnter(int addr, int offset, Node site, StoreKind gk)
    {
        if (!IlCompiler.ThreadBuild || gk == StoreKind.Fresh) return -1;
        // (a slot no other thread can reach: the exchange is plain; the link and the unlink take the group's own locks as before)
        if (!s_noPlainRegions && !SlotShared(site)) return -2;
        if (s_traceLoads) System.Console.Error.WriteLine("threads: group store region in " + _body.Method + " at " + site.Op + " " + site.X + " " + gk);
        int took = E.AddLocal(ValType.I32);
        if (gk == StoreKind.Link)
        {
            Get(site.A[0]);
            E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); }
            E.Call(C.CoreFn("Rt", "StoreLockIf"));
        }
        else { E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Call(C.CoreFn("Rt", "StoreLockAtIf")); }
        E.Set(took);
        return took;
    }

    /// <summary>The exchange of a linked store (the value on the stack: the old one left there).</summary>
    internal void StoreRegionExchange(int addr, int offset, int val, int took)
    {
        if (took == -2) { E.Get(addr); E.Load(WOp.I32Load, offset); int o2 = E.AddLocal(ValType.I32); E.Set(o2); E.Get(addr); E.Get(val); E.Store(WOp.I32Store, offset); E.Get(o2); return; }
        if (took < 0)
        {
            if (!LockedRefs) { E.Get(addr); E.Load(WOp.I32Load, offset); int o = E.AddLocal(ValType.I32); E.Set(o); E.Get(addr); E.Get(val); E.Store(WOp.I32Store, offset); E.Get(o); return; }
            E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Get(val); E.Call(C.StoreRefFn);
            return;
        }
        E.Get(took); E.I32(1); E.Op(WOp.I32Eq);
        E.If(ValType.I32);
        E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Get(val); E.Call(C.CoreFn("Rt", "RegionExchange"));
        E.Else();
        E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Get(val); E.Call(C.StoreRefFn);
        E.End();
    }

    internal void StoreRegionExit(int took)
    {
        if (took < 0) return;
        E.Get(took); E.Call(C.CoreFn("Rt", "StoreUnlockIf"));
    }
}
