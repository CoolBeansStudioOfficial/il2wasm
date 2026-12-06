#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Cycle groups, the run-time fallback (docs/MEMORY-IR.md 5.3, 5.4; ported from the operation-tree front end's
// RuntimeGen.EmitArenaSupport and Arenas.Resolve). Lowering reads the round's IGroupFacts (Memory/StoreKinds.cs): a
// store into an Inside slot is Rt.ArenaLink(value, container, slot), the store, then Rt.ArenaUnlink(old, container,
// slot); a store through an address that can land in one goes through "arena.link at"/"arena.unlink at" (the runtime
// finds the slot's object, Rt.SlotOwner). Everything else stays as it was. Once the program is lowered, and only when
// some type is cycle-capable (a program with no groups pays nothing and is byte for byte as before):
//   - rt.retain and rt.release count a member (a count word below -1, -(outside count + 2)) on its arena: the first
//     outside reference and the last go to Rt.ArenaRetain and Rt.ArenaRelease, the others change the word;
//   - Rt.AllocObject gives a cycle-capable type's object the arena prefix (Rt.AllocObjectArena), and its destroy
//     case frees it with Rt.FreeObjectArena;
//   - each cycle-capable type gets arena.clear (its references released: the finalizer is not run, a group runs its
//     members' finalizers first, Rt.FinPhase), arena.free, arena.visit (Rt.ArenaVisit on each Inside slot),
//     arena.is_slot (whether an offset is an Inside slot: 1, or 2 for an array's element), and arena.finalize when it
//     has a finalizer (GC.SuppressFinalize and the finalized bit as in a single object's destruction, the count raised
//     by 0x40000000 while it runs, so the group's look at the counts afterwards sees what the finalizer stored);
//   - the dispatchers the runtime calls (Rt.ArenaClearObject and the rest) switch on the type id; Rt.SccOf,
//     Rt.ArenaFinType and Rt.ArenaSlots are tables by type id;
//   - Array.Copy and Array.Clear of a cycle-capable array go element by element (Rt.ArenaArrayCopy, ArenaArrayClear),
//     and so do block moves of references (Rt.MoveRefs: Rt.ArenaMove).
// IL2WASM_NO_GROUPS=1: no type is cycle-capable (StoreKinds.Off).
// The owner rulings (5.4, Q1-Q2): the run-time owner-chain walk (Rt.OnChainOwned) and the drop check (Rt.Dropped)
// are off in the IL front end (Rt.NoOwnedChain and Rt.NoDropCheck read 1; IL2WASM_OWNED_CHAIN=1 and
// IL2WASM_DROP_CHECK=1 turn them on, for measurement only). A group is freed when its last outside reference goes.
public sealed partial class IlCompiler
{
    IGroupFacts? _groups;

    /// <summary>The round's cycle-group facts (made once from the round's solution).</summary>
    internal IGroupFacts Groups => _groups ??= MakeGroups();

    IGroupFacts MakeGroups()
    {
        // (a core library without the group fallback, the tests' stub CoreLib: no groups, cycles leak as before)
        if (Solution == null || TryCoreMethod("Il2Wasm.Runtime", "Rt", "ArenaLink") == null) return StoreKinds.For(null, []);
        return StoreKinds.For(Solution, Solution.Constructed);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, bool> _arrayMayLink = new();
    /// <summary>Some cycle-capable array type is one an array of this static type can be (Memory/Groups.cs's
    /// ArrayMayLink, for the lowering: piece 4b's root links).</summary>
    internal bool ArrayMayLink(TypeDesc? staticType) => staticType == null ? Groups.AnyArray
        : _arrayMayLink.GetOrAdd(staticType, t => Groups.CycleTypes.Any(c => c is ArrayType && c.CanCastTo(t)));

    WasmFunction ArenaRt(string name) => FunctionFor(CoreMethod("Il2Wasm.Runtime", "Rt", name));

    /// <summary>Rt.ArenaLink(value, container, slot) -> value and Rt.ArenaUnlink(old, container, slot).</summary>
    internal WasmFunction ArenaLinkFn => ArenaRt("ArenaLink");
    /// <summary>IL2WASM_MEMSTATS=1: the sites of the links, numbered, for the report of the arena merges (Rt.LinkSite); the compiler
    /// writes them to IL2WASM_LINKSITES (a text file: number, tab, method, the store).</summary>
    readonly List<string> _linkSites = new();
    internal int LinkSite(string description) { _linkSites.Add(description); return _linkSites.Count; }
    internal WasmFunction LinkSiteFn => ArenaRt("LinkSite");
    void WriteLinkSites()
    {
        if (Environment.GetEnvironmentVariable("IL2WASM_LINKSITES") is { Length: > 0 } p) System.IO.File.WriteAllLines(p, _linkSites.Select((d, i) => (i + 1) + "\t" + d));
    }
    internal WasmFunction ArenaUnlinkFn => ArenaRt("ArenaUnlink");
    internal WasmFunction ArenaPinFn => ArenaRt("ArenaPin");
    /// <summary>A static readonly array of objects that can be on a cycle: its elements, as stored, are pinned too.</summary>
    internal bool PinsStaticElements(FieldDesc f) =>
        !NoPinElements && !s_noStaticPin && f.IsInitOnly && Groups.Any && f.FieldType is ArrayType { IsSzArray: true } at && Kinds.Of(at.ElementType) == VK.Ref && Groups.AddressStoreMayLink(at.ElementType);
    internal WasmFunction ArenaPinElementsFn => ArenaRt("ArenaPinElements");
    /// <summary>IL2WASM_NO_PIN_ELEMENTS=1: a static readonly array's elements join groups as any.</summary>
    internal static readonly bool NoPinElements = Environment.GetEnvironmentVariable("IL2WASM_NO_PIN_ELEMENTS") == "1";
    /// <summary>A store into a container the analysis proved fresh (StoreKind.Fresh): a plain counted store while the
    /// container is a plain object, else the general link (Rt.ArenaLinkFresh, ArenaUnlinkFresh).</summary>
    internal WasmFunction ArenaLinkFreshFn => ArenaRt("ArenaLinkFresh");
    internal WasmFunction ArenaUnlinkFreshFn => ArenaRt("ArenaUnlinkFresh");

    /// <summary>A store into this static pins its object (Rt.ArenaPin): a static readonly field that can hold a
    /// cycle-capable type. IL2WASM_NO_STATIC_PIN=1: never (such an object joins groups as any).</summary>
    internal bool PinsStatic(FieldDesc f) =>
        !s_noStaticPin && f.IsInitOnly && Kinds.Of(f.FieldType) == VK.Ref && Groups.Any && Groups.AddressStoreMayLink(f.FieldType);
    static readonly bool s_noStaticPin = Environment.GetEnvironmentVariable("IL2WASM_NO_STATIC_PIN") == "1";

    WasmFunction? _linkAt, _unlinkAt, _sccOfFn, _localTypeFn, _finTypeFn, _slotsFn, _clearDisp, _finDisp, _freeDisp, _visitDisp, _isSlotDisp, _weakAnyFn, _weakDyingFn;

    /// <summary>(value, slot address) -> value: a store through an address, linked when the slot is an Inside slot of a
    /// member (below the heap, a static's or the stack's: no object's).</summary>
    internal WasmFunction LinkAtFn
    {
        get
        {
            if (_linkAt != null) return _linkAt;
            _linkAt = Module.AddFunction("arena.link at", new FuncType([ValType.I32, ValType.I32], [ValType.I32]));
            var e = new Emitter(_linkAt);
            e.Get(1); e.I32Addr(new LateAddr(() => _heapBase)); e.Op(WOp.I32LtU);
            e.If(); e.Get(0); e.Op(WOp.Return); e.End();
            e.Get(0); e.Get(1); e.Call(ArenaRt("ArenaLinkAt"));
            return _linkAt;
        }
    }

    /// <summary>(old, slot address): the old value of a store through an address let go (after LinkAtFn).</summary>
    internal WasmFunction UnlinkAtFn
    {
        get
        {
            if (_unlinkAt != null) return _unlinkAt;
            _unlinkAt = Module.AddFunction("arena.unlink at", new FuncType([ValType.I32, ValType.I32], []));
            var e = new Emitter(_unlinkAt);
            e.Get(1); e.I32Addr(new LateAddr(() => _heapBase)); e.Op(WOp.I32LtU);
            e.If(); e.Get(0); e.Call(Rt.Release); e.Op(WOp.Return); e.End();
            e.Get(0); e.Get(1); e.Call(ArenaRt("ArenaUnlinkAt"));
            return _unlinkAt;
        }
    }

    static readonly FuncType s_i_i = new([ValType.I32], [ValType.I32]), s_i_v = new([ValType.I32], []), s_ii_i = new([ValType.I32, ValType.I32], [ValType.I32]);
    WasmFunction LateFn(ref WasmFunction? f, string name, FuncType t) => f ??= Module.AddFunction(name, t);

    /// <summary>The group intrinsics (Runtime.cs's arena block) when some type is cycle-capable; false: the caller's
    /// stub (no groups).</summary>
    bool TryGroupIntrinsic(Emitter e, string key)
    {
        if (!Groups.Any) return false;
        switch (key)
        {
            case "Rt.LinkAt": e.Call(LinkAtFn); return true;
            case "Rt.UnlinkAt": e.Call(UnlinkAtFn); return true;
            case "Rt.SccOf": e.Call(LateFn(ref _sccOfFn, "rt.scc_of", s_i_i)); return true;
            case "Rt.GroupLocalType": e.Call(LateFn(ref _localTypeFn, "rt.group_local_type", s_i_i)); return true;
            case "Rt.ArenaFinType": e.Call(LateFn(ref _finTypeFn, "rt.arena_fin_type", s_i_i)); return true;
            case "Rt.ArenaSlots": e.Call(LateFn(ref _slotsFn, "rt.arena_slots", s_i_i)); return true;
            case "Rt.ArenaClearObject": e.Call(LateFn(ref _clearDisp, "rt.arena_clear", s_i_v)); return true;
            case "Rt.ArenaFinalizeObject": e.Call(LateFn(ref _finDisp, "rt.arena_finalize", s_i_v)); return true;
            case "Rt.ArenaFreeObject": e.Call(LateFn(ref _freeDisp, "rt.arena_free", s_i_v)); return true;
            case "Rt.ArenaVisitObject": e.Call(LateFn(ref _visitDisp, "rt.arena_visit", s_i_v)); return true;
            case "Rt.ArenaIsSlot":
                if (s_noSlotTable) { e.Call(LateFn(ref _isSlotDisp, "rt.arena_is_slot", s_ii_i)); return true; }
                EmitIsSlotInline(e); return true;
            case "Rt.MoveRefs":
                if (!Groups.AnyArray && !s_moveRefsAlways) return false;
                e.Call(ArenaRt("ArenaMove")); return true;
            case "Rt.LinkDependent": e.Call(ArenaRt("ArenaLinkDependent")); return true;
            case "Rt.UnlinkDependent": e.Call(ArenaRt("ArenaUnlinkDependent")); return true;
            case "Rt.WeakAny": e.Call(LateFn(ref _weakAnyFn, "rt.weak_any", new FuncType([], [ValType.I32]))); return true;
            case "Rt.WeakDying": e.Call(LateFn(ref _weakDyingFn, "rt.weak_dying", s_i_v)); return true;
        }
        return false;
    }

    /// <summary>IL2WASM_MOVE_REFS_ALWAYS=1 (a test hook): block moves of references go through Rt.ArenaMove whenever
    /// a type is cycle-capable, not only an array type.</summary>
    static readonly bool s_moveRefsAlways = Environment.GetEnvironmentVariable("IL2WASM_MOVE_REFS_ALWAYS") == "1";

    /// <summary>The runtime's group fallback compiled (ResolveDispatch's fixed point): true when anything new was queued.</summary>
    bool RequestGroupRuntime()
    {
        if (!Groups.Any) return false;
        bool any = false;
        if (!_groupRuntime)
        {
            _groupRuntime = true;
            foreach (var n in new[] { "ArenaRetain", "ArenaRelease", "AllocObjectArena", "FreeObjectArena", "ArenaVisit", "ArenaVisitElement", "ArenaArrayCopy", "ArenaArrayClear" })
                ArenaRt(n);
            any = true;
        }
        // (a ConditionalWeakTable whose key type is of a group: the keys' visits go through their dependents)
        // (dependent handles reached: by the reach phase, which sees WeakSlots.LinkDependent before the IR inliner
        // takes it into its callers)
        if (_visitDependents == null && DependentsReached() && Groups.CycleTypes.Any(Groups.VisitsDependents))
        {
            _visitDependents = FunctionFor(CoreMethod("Il2Wasm.Runtime", "WeakSlots", "VisitDependents"));
            any = true;
        }
        return any;
    }
    bool _groupRuntime;

    bool DependentsReached()
    {
        foreach (var name in new[] { "LinkDependent", "ExchangeDependent" })
            if (TryCoreMethod("Il2Wasm.Runtime", "WeakSlots", name) is { } m && (_functions.ContainsKey(m) || Solution?.Covers(m) == true)) return true;
        return false;
    }

    /// <summary>The free of an object of type x by its destroy function.</summary>
    WasmFunction FreeFor(TypeDesc x) => _groups is { Any: true } g && g.SccOf(x) != 0 ? ArenaRt("FreeObjectArena") : Rt.Free;

    /// <summary>The group parts of GenerateLate (types final): only when some type is cycle-capable.</summary>
    void EmitGroupsLate(Func<TypeDesc, int> final, int idCount)
    {
        // (the weak handles' hooks the runtime calls: the marks' when the program sets one)
        if (_weakAnyFn != null) { var e = new Emitter(_weakAnyFn); if (_marks) e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ObjectMarks", "Any"))); else e.I32(0); }
        if (_weakDyingFn != null && _marks) { var e = new Emitter(_weakDyingFn); e.Get(0); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ObjectMarks", "WeakDying"))); }
        if (_groups is not { Any: true } g) return;
        var cycle = _constructedOrder.Where(x => g.SccOf(x) != 0).ToList();
        RewriteCounts();
        var clear = new Dictionary<TypeDesc, WasmFunction>();
        var free = new Dictionary<TypeDesc, WasmFunction>();
        var visit = new Dictionary<TypeDesc, WasmFunction>();
        var fin = new Dictionary<TypeDesc, WasmFunction>();
        var isSlot = new Dictionary<TypeDesc, WasmFunction>();
        foreach (var x in cycle)
        {
            var name = TypeName(x);
            if (FinalizerOf(x) is { } fm)
            {
                var f = Module.AddFunction("arena.finalize " + name, s_i_v);
                EmitArenaFinalize(new Emitter(f), fm);
                fin[x] = f;
            }
            var c = Module.AddFunction("arena.clear " + name, s_i_v);
            EmitArenaClear(new Emitter(c), x);
            clear[x] = c;
            var fr = Module.AddFunction("arena.free " + name, s_i_v);
            { var e = new Emitter(fr); e.Get(0); EmitObjectSize(e, x); e.Call(ArenaRt("FreeObjectArena")); }
            free[x] = fr;
            var v = Module.AddFunction("arena.visit " + name, s_i_v);
            EmitArenaVisit(new Emitter(v), x, g);
            visit[x] = v;
            // (only for the dispatch: the slot table answers without them, piece 4b)
            if (_isSlotDisp != null)
            {
                var s = Module.AddFunction("arena.is_slot " + name, s_ii_i);
                EmitArenaIsSlot(new Emitter(s), x, g);
                isSlot[x] = s;
            }
        }
        void Dispatch(WasmFunction? fn, Dictionary<TypeDesc, WasmFunction> per, bool withOffset = false)
        {
            if (fn == null) return;
            var e = new Emitter(fn);
            int tid = e.AddLocal(ValType.I32);
            e.Get(0); e.Load(WOp.I32Load, 4); e.Set(tid);
            // (piece 4b: a br_table on the type id, as rt.destroy's; the chain of comparisons below walked every
            // cycle-capable type in turn, hundreds in the self-compile. IL2WASM_NO_ARENA_SWITCH=1: the chain)
            if (!s_noArenaSwitch && per.Count > 0)
            {
                var cases = per.Select(kv => (Id: final(kv.Key), Fn: kv.Value)).ToList();
                var dflt = e.Block();
                var labels = new Label[cases.Count];
                for (int k = cases.Count - 1; k >= 0; k--) labels[k] = e.Block();
                var targets = new Label[Math.Min(idCount, cases.Max(c => c.Id) + 1)];
                for (int k = 0; k < targets.Length; k++) targets[k] = dflt;
                for (int k = 0; k < cases.Count; k++) targets[cases[k].Id] = labels[k];
                e.Get(tid); e.BrTable(targets, dflt);
                foreach (var (_, f) in cases) { e.End(); e.Get(0); if (withOffset) e.Get(1); e.Call(f); e.Op(WOp.Return); }
                e.End();
                if (withOffset) e.I32(0);
                return;
            }
            foreach (var (x, f) in per)
            {
                e.Get(tid); e.I32(final(x)); e.Op(WOp.I32Eq);
                e.If(); e.Get(0); if (withOffset) e.Get(1); e.Call(f); e.Op(WOp.Return); e.End();
            }
            if (withOffset) e.I32(0);
        }
        Dispatch(_clearDisp, clear);
        Dispatch(_freeDisp, free);
        Dispatch(_visitDisp, visit);
        Dispatch(_finDisp, fin);
        Dispatch(_isSlotDisp, isSlot, withOffset: true);
        if (_slotTable != null) FillSlotTable(_slotTable, idCount, final, cycle, g);
        IdTable(_sccOfFn, idCount, final, cycle, x => g.SccOf(x));
        if (_localTypeFn != null) { var localOf = LocalGroupComponents(g, cycle); IdTable(_localTypeFn, idCount, final, cycle, x => localOf.Contains(g.SccOf(x)) ? 1 : 0); }
        IdTable(_finTypeFn, idCount, final, cycle, x => fin.ContainsKey(x) ? 1 : 0);
        // (the slots a new object's links are read from as it joins, Rt.JoinFresh: a class whose Inside slots are at
        // most eight, each among the first fifteen words; 0 for an array and any other type, visited by its function)
        IdTable(_slotsFn, idCount, final, cycle, x =>
        {
            if (x is ArrayType) return 0;
            var offs = InsideOffsets(x, g).ToList();
            if (offs.Count == 0 || offs.Count > 8) return 0;
            int w = 0;
            for (int k = 0; k < offs.Count; k++)
            {
                int o = offs[k];
                if (o < 12 || o > 68 || (o & 3) != 0) return 0;
                w |= (((o - 12) >> 2) + 1) << (4 * k);
            }
            return w;
        });
    }

    static readonly bool s_noLocalGroups = Environment.GetEnvironmentVariable("IL2WASM_NO_LOCAL_GROUPS") == "1";

    /// <summary>The components (Rt.SccOf numbers) of cycle-capable types none of whose types may be reached by two threads (thread escape,
    /// by the types' site tokens): the arenas of such a component are made of objects one thread alone touches, so their stripe is
    /// LocalStripe and no lock is taken for them (GroupLocks.cs). The component is all of its types' answer: its arenas are made of
    /// objects of its types. None in a build without threads (nothing asks).</summary>
    HashSet<int> LocalGroupComponents(IGroupFacts g, List<TypeDesc> cycle)
    {
        var local = new HashSet<int>();
        if (!ThreadBuild || s_noLocalGroups || Solution is not { } sol) return local;
        var esc = sol.ThreadEscape;
        var shared = new HashSet<int>();
        bool trace = Environment.GetEnvironmentVariable("IL2WASM_IL_THREADS_TRACE") == "1";
        foreach (var t in cycle)
            if (g.SccOf(t) is var n and > 0)
            {
                local.Add(n);
                if (esc.MayShare(null, t)) { shared.Add(n); if (trace) Console.Error.WriteLine($"threads: the group {n} is shared: {t}"); }
            }
        local.ExceptWith(shared);
        if (trace) Console.Error.WriteLine($"threads: {local.Count} of {local.Count + shared.Count} cycle components local to one thread: " + string.Join(", ", cycle.Where(t => local.Contains(g.SccOf(t))).Take(20)));
        foreach (var t in cycle) esc.NoteGroupLocal(t, local.Contains(g.SccOf(t)));
        return local;
    }

    /// <summary>A table by final type id (out of range: 0) as the function's body.</summary>
    void IdTable(WasmFunction? fn, int idCount, Func<TypeDesc, int> final, List<TypeDesc> types, Func<TypeDesc, int> value)
    {
        if (fn == null) return;
        var bytes = new byte[idCount * 4];
        foreach (var x in types) BitConverter.GetBytes(value(x)).CopyTo(bytes, final(x) * 4);
        var blob = DataBlob(bytes, 4);
        var e = new Emitter(fn);
        e.Get(0); e.I32(idCount); e.Op(WOp.I32LtU);
        e.If(ValType.I32);
        e.Get(0); e.I32(2); e.Op(WOp.I32Shl); e.I32Addr(blob); e.Op(WOp.I32Add); e.Load(WOp.I32Load);
        e.Else(); e.I32(0); e.End();
    }

    /// <summary>The offsets of a class's Inside slots, in field order.</summary>
    static IEnumerable<int> InsideOffsets(TypeDesc x, IGroupFacts g) => x.IsValueType
        // (a box: its struct's references, after the header)
        ? (g.IsInsideElements(x) ? ReferenceLeaves(x).Select(l => IlContext.ObjectHeader + l.Off) : [])
        : SimpleGroupsFields(x).Where(g.IsInsideField).SelectMany(f => Kinds.Of(f.FieldType) == VK.Ref
            ? [IlContext.FieldOffset(f)] : ReferenceLeaves(f.FieldType).Select(l => IlContext.FieldOffset(f) + l.Off));

    /// <summary>The references inside a struct (nested structs' too): their offsets from the struct's start, and types.</summary>
    internal static List<(int Off, TypeDesc Type)> ReferenceLeaves(TypeDesc st)
    {
        var r = new List<(int, TypeDesc)>();
        void Walk(TypeDesc t, int at)
        {
            // (an [InlineArray(N)] struct has one declared field and N elements of it at its size's stride)
            int repeat = t is MetadataType { IsInlineArray: true } ia ? ia.GetClassLayout().InlineArrayLength : 1;
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic) continue;
                int stride = Kinds.SizeOf(f.FieldType);
                for (int i = 0; i < repeat; i++)
                {
                    if (Kinds.Of(f.FieldType) == VK.Ref) r.Add((at + IlContext.FieldOffset(f) + i * stride, f.FieldType));
                    else if (Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType)) Walk(f.FieldType, at + IlContext.FieldOffset(f) + i * stride);
                }
            }
        }
        Walk(st, 0);
        return r;
    }

    readonly Dictionary<TypeDesc, bool> _linksLeaves = new();

    /// <summary>A struct some reference of which a copy of it can store into an Inside slot (the struct is in a class's
    /// Inside field, an array's Inside elements, wherever it is copied to): its stores go through arena.link at, leaf
    /// by leaf. IL2WASM_NO_STRUCT_LINKS=1: never (a cycle through a struct is not collected).</summary>
    internal bool LinksLeaves(TypeDesc st)
    {
        if (s_noStructLinks || !Groups.Any || Kinds.Of(st) != VK.Struct || !Kinds.Counted(st)) return false;
        if (_linksLeaves.TryGetValue(st, out var r)) return r;
        r = ReferenceLeaves(st).Any(l => Groups.AddressStoreMayLink(l.Type));
        return _linksLeaves[st] = r;
    }
    static readonly bool s_noStructLinks = Environment.GetEnvironmentVariable("IL2WASM_NO_STRUCT_LINKS") == "1";

    /// <summary>(dst, src): a struct copied over another in place, each reference stored as a store through its
    /// address (counted, linked at its slot, the old one unlinked), then the bytes.</summary>
    internal WasmFunction CopyAssignFn(TypeDesc st) => LinkedStructFn("rt.copy_assign_linked ", st, true);
    /// <summary>(dst): a struct's references let go as stores of null through their addresses, then its bytes zeroed.</summary>
    internal WasmFunction ClearLinkedFn(TypeDesc st) => LinkedStructFn("rt.clear_linked ", st, false);

    static readonly bool s_noLocalStructLinks = Environment.GetEnvironmentVariable("IL2WASM_NO_LOCAL_STRUCT_LINKS") == "1";

    /// <summary>Every reference a struct holds (and its nested structs') is of a kind no other thread can reach (thread escape, by the field's
    /// key), and the struct sits in no slot another thread can reach: a copy of it into a linked place needs no place lock nor store region,
    /// the unthreaded copy is right. IL2WASM_NO_LOCAL_STRUCT_LINKS=1: never.</summary>
    bool LeavesLocal(TypeDesc st)
    {
        if (!ThreadBuild || s_noLocalStructLinks || Solution is not { } sol) return false;
        var esc = sol.ThreadEscape;
        if (esc.StructMayBeShared(st)) return false;
        bool ok = true;
        void Walk(TypeDesc t)
        {
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic || !ok) continue;
                if (Kinds.Of(f.FieldType) == VK.Ref) { if (esc.MayShareField(f, f.FieldType)) ok = false; }
                else if (Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType)) { if (esc.StructMayBeShared(f.FieldType)) ok = false; else Walk(f.FieldType); }
            }
        }
        Walk(st);
        return ok;
    }

    readonly Dictionary<(TypeDesc, bool), WasmFunction> _linkedStructFns = new();
    WasmFunction LinkedStructFn(string name, TypeDesc st, bool copy)
    {
        if (_linkedStructFns.TryGetValue((st, copy), out var f)) return f;
        f = Module.AddFunction(name + TypeName(st), copy ? new FuncType([ValType.I32, ValType.I32], []) : new FuncType([ValType.I32], []));
        _linkedStructFns[(st, copy)] = f;
        var e = new Emitter(f);
        // (threads: each reference in a store's region, Threads.cs)
        if (ThreadBuild && !LeavesLocal(st)) { EmitLinkedStructThreaded(e, st, copy); return f; }
        int v = e.AddLocal(ValType.I32), old = e.AddLocal(ValType.I32);
        int size = ((DefType)st).InstanceFieldSize.AsInt;
        foreach (var (off, _) in ReferenceLeaves(st))
        {
            void Slot() { e.Get(0); if (off != 0) { e.I32(off); e.Op(WOp.I32Add); } }
            if (copy) { e.Get(1); e.Load(WOp.I32Load, off); e.Call(ThreadBuild ? RetainPlain : Rt.Retain); } else e.I32(0);
            Slot(); e.Call(LinkAtFn); e.Set(v);
            e.Get(0); e.Load(WOp.I32Load, off); e.Set(old);
            e.Get(0); e.Get(v); e.Store(WOp.I32Store, off);
            e.Get(old); Slot(); e.Call(UnlinkAtFn);
        }
        // (the other bytes; the references are the same words by now)
        if (copy) { e.Get(0); e.Get(1); e.I32(size); e.Emit(WOp.MemoryCopy); }
        else { e.Get(0); e.I32(0); e.I32(size); e.Emit(WOp.MemoryFill); }
        return f;
    }

    /// <summary>(dst, src, count) -> 1: count structs moved over count others as copies (in the order that keeps
    /// overlapping ranges right), each by CopyAssignFn (Buffer.Memmove's Rt.MoveStructs; Array.Copy of an array of
    /// structs whose elements are Inside).</summary>
    internal WasmFunction MoveStructsFn(TypeDesc st)
    {
        if (_moveStructs.TryGetValue(st, out var f)) return f;
        f = Module.AddFunction("rt.move_structs " + TypeName(st), new FuncType([ValType.I32, ValType.I32, ValType.I32], [ValType.I32]));
        _moveStructs[st] = f;
        var e = new Emitter(f);
        int size = ((DefType)st).InstanceFieldSize.AsInt, k = e.AddLocal(ValType.I32);
        var copy = CopyAssignFn(st);
        void One() { e.Get(0); e.Get(k); e.I32(size); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Get(1); e.Get(k); e.I32(size); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Call(copy); }
        e.Get(0); e.Get(1); e.Op(WOp.I32LeU);
        e.If();
        { var ex = e.Block(); var tp = e.Loop(); e.Get(k); e.Get(2); e.Op(WOp.I32GeS); e.BrIf(ex); One(); e.Get(k); e.I32(1); e.Op(WOp.I32Add); e.Set(k); e.Br(tp); e.End(); e.End(); }
        e.Else();
        { e.Get(2); e.Set(k); var ex = e.Block(); var tp = e.Loop(); e.Get(k); e.I32(0); e.Op(WOp.I32LeS); e.BrIf(ex); e.Get(k); e.I32(1); e.Op(WOp.I32Sub); e.Set(k); One(); e.Br(tp); e.End(); e.End(); }
        e.End();
        e.I32(1);
        return f;
    }
    readonly Dictionary<TypeDesc, WasmFunction> _moveStructs = new();

    /// <summary>(addr, count): count structs let go as ClearLinkedFn each.</summary>
    internal WasmFunction ClearStructsFn(TypeDesc st)
    {
        if (_clearStructs.TryGetValue(st, out var f)) return f;
        f = Module.AddFunction("rt.clear_structs " + TypeName(st), new FuncType([ValType.I32, ValType.I32], []));
        _clearStructs[st] = f;
        var e = new Emitter(f);
        int size = ((DefType)st).InstanceFieldSize.AsInt, k = e.AddLocal(ValType.I32);
        var ex = e.Block(); var tp = e.Loop();
        e.Get(k); e.Get(1); e.Op(WOp.I32GeS); e.BrIf(ex);
        e.Get(0); e.Get(k); e.I32(size); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Call(ClearLinkedFn(st));
        e.Get(k); e.I32(1); e.Op(WOp.I32Add); e.Set(k); e.Br(tp);
        e.End(); e.End();
        return f;
    }
    readonly Dictionary<TypeDesc, WasmFunction> _clearStructs = new();

    static IEnumerable<FieldDesc> SimpleGroupsFields(TypeDesc x)
    {
        for (TypeDesc? c = x; c != null; c = c.BaseType)
            foreach (var f in c.GetFields())
                if (!f.IsStatic && Kinds.Counted(f.FieldType)) yield return f;
    }

    /// <summary>The size an object of x was allocated with (the object in local 0), as its destroy case frees it.</summary>
    void EmitObjectSize(Emitter e, TypeDesc x)
    {
        if (x is ArrayType at)
        {
            e.Get(0); e.Load(WOp.I32Load, 12); e.I32(Kinds.SizeOf(at.ElementType)); e.Op(WOp.I32Mul); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32Add);
        }
        else e.I32(x.IsValueType ? IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(x)) : IlContext.InstanceSize((DefType)x));
    }

    /// <summary>arena.clear: a member's references released (its inside references were taken out of its slots
    /// first, Rt.ArenaVisit), and the weak handles left (its finalizer, if any, ran in the group's finalizer phase).</summary>
    void EmitArenaClear(Emitter e, TypeDesc x)
    {
        if (_marks) { e.Get(0); e.Call(FunctionFor(_onDestroy!)); e.Op(WOp.Drop); }
        // (the checked build: a reference to a member that dies with this one, its count zero already, is let go as
        // the shipped build's rt.release lets it go, with nothing done, not as a release too many)
        if (Checked) { EmitArenaClearChecked(e, x); return; }
        if (x.IsValueType)
        {
            if (Kinds.Counted(x)) { e.Get(0); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(x)); }
            return;
        }
        if (x is ArrayType at)
        {
            if (Kinds.Of(at.ElementType) == VK.Ref || Kinds.Counted(at.ElementType))
            {
                e.Get(0); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32Add); e.Get(0); e.Load(WOp.I32Load, 12); e.Call(Rt.Range(at.ElementType, false));
            }
            return;
        }
        for (TypeDesc? c = x; c != null; c = c.BaseType)
            foreach (var fd in c.GetFields())
            {
                if (fd.IsStatic) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) ReleaseField(e, () => e.Get(0), fd);
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
            }
    }

    WasmFunction? _releaseLive;
    /// <summary>(p): rt.release unless p is null or its count is zero (a member dying with the one being cleared).</summary>
    WasmFunction ReleaseLiveFn
    {
        get
        {
            if (_releaseLive != null) return _releaseLive;
            _releaseLive = Module.AddFunction("rt.release_live", s_i_v);
            var e = new Emitter(_releaseLive);
            e.Get(0); e.If(); e.Get(0); e.Load(WOp.I32Load); e.If(); e.Get(0); e.Call(Rt.Release); e.End(); e.End();
            return _releaseLive;
        }
    }

    void EmitArenaClearChecked(Emitter e, TypeDesc x)
    {
        void Leaves(TypeDesc st, int at, int baseLocal)
        {
            foreach (var (off, _) in ReferenceLeaves(st)) { e.Get(baseLocal); e.Load(WOp.I32Load, at + off); e.Call(ReleaseLiveFn); }
        }
        if (x is ArrayType arr)
        {
            var et = arr.ElementType;
            if (!Kinds.Counted(et)) return;
            int es = Kinds.Of(et) == VK.Ref ? 4 : ((DefType)et).InstanceFieldSize.AsInt;
            int p = e.AddLocal(ValType.I32), end = e.AddLocal(ValType.I32);
            e.Get(0); e.I32(ArrayDataOffset(arr)); e.Op(WOp.I32Add); e.Set(p);
            e.Get(p); e.Get(0); e.Load(WOp.I32Load, 12); e.I32(es); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Set(end);
            var exit = e.Block(); var top = e.Loop();
            e.Get(p); e.Get(end); e.Op(WOp.I32GeU); e.BrIf(exit);
            if (Kinds.Of(et) == VK.Ref) { e.Get(p); e.Load(WOp.I32Load); e.Call(ReleaseLiveFn); } else Leaves(et, 0, p);
            e.Get(p); e.I32(es); e.Op(WOp.I32Add); e.Set(p);
            e.Br(top);
            e.End(); e.End();
            return;
        }
        if (x.IsValueType) { Leaves(x, IlContext.ObjectHeader, 0); return; }
        for (TypeDesc? c = x; c != null; c = c.BaseType)
            foreach (var fd in c.GetFields())
            {
                if (fd.IsStatic) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) { e.Get(0); e.Load(WOp.I32Load, IlContext.FieldOffset(fd)); e.Call(ReleaseLiveFn); }
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) Leaves(fd.FieldType, IlContext.FieldOffset(fd), 0);
            }
    }

    /// <summary>arena.finalize: a dying member's finalizer (Rt.FinPhase runs them all before any member is cleared):
    /// unless GC.SuppressFinalize skipped it or it ran before (the finalized bit), with its count raised meanwhile.</summary>
    void EmitArenaFinalize(Emitter e, MethodDesc fin)
    {
        const int finalizedBit = 0x20000000, raise = 0x40000000;
        if (_marks) { e.Get(0); e.Call(FunctionFor(_onFinalize!)); } else e.I32(1);
        e.If();
        e.Get(0); e.Load(WOp.I32Load, 8); e.I32(finalizedBit); e.Op(WOp.I32And); e.Op(WOp.I32Eqz);
        e.If();
        e.Get(0); e.Get(0); e.Load(WOp.I32Load, 8); e.I32(finalizedBit); e.Op(WOp.I32Or); e.Store(WOp.I32Store, 8);
        e.Get(0); e.Get(0); e.Load(WOp.I32Load); e.I32(raise); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
        e.Get(0); e.Call(FunctionFor(fin));
        e.Get(0); e.Get(0); e.Load(WOp.I32Load); e.I32(raise); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
        e.End();
        e.End();
    }

    /// <summary>arena.visit: Rt.ArenaVisit on each Inside slot (Rt.ArenaVisitElement on each element of an array).</summary>
    void EmitArenaVisit(Emitter e, TypeDesc x, IGroupFacts g)
    {
        if (x is ArrayType at)
        {
            if (!g.IsInsideElements(x)) { EmitVisitDependents(e, x, g); return; }
            int i = e.AddLocal(ValType.I32), end = e.AddLocal(ValType.I32);
            e.Get(0); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32Add); e.Set(i);
            int es = Kinds.Of(at.ElementType) == VK.Ref ? 4 : ((DefType)at.ElementType).InstanceFieldSize.AsInt;
            var leaves = Kinds.Of(at.ElementType) == VK.Ref ? [0] : ReferenceLeaves(at.ElementType).Select(l => l.Off).ToList();
            e.Get(i); e.Get(0); e.Load(WOp.I32Load, 12); e.I32(es); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Set(end);
            var exit = e.Block(); var top = e.Loop();
            e.Get(i); e.Get(end); e.Op(WOp.I32GeU); e.BrIf(exit);
            foreach (var lo in leaves) { e.Get(i); if (lo != 0) { e.I32(lo); e.Op(WOp.I32Add); } e.Call(ArenaRt("ArenaVisitElement")); }
            e.Get(i); e.I32(es); e.Op(WOp.I32Add); e.Set(i);
            e.Br(top);
            e.End(); e.End();
            EmitVisitDependents(e, x, g);
            return;
        }
        foreach (var off in InsideOffsets(x, g)) { e.Get(0); e.I32(off); e.Op(WOp.I32Add); e.Call(ArenaRt("ArenaVisit")); }
        EmitVisitDependents(e, x, g);
    }

    /// <summary>A key's dependents' slots in its visit (5.5), when the program has dependent handles: for a marked
    /// object (the hash word's MarkedBit), WeakSlots.VisitDependents.</summary>
    void EmitVisitDependents(Emitter e, TypeDesc x, IGroupFacts g)
    {
        if (_visitDependents == null || !g.VisitsDependents(x)) return;
        const int markedBit = 0x40000000;
        e.Get(0); e.Load(WOp.I32Load, 8); e.I32(markedBit); e.Op(WOp.I32And);
        e.If(); e.Get(0); e.Call(_visitDependents); e.End();
    }
    WasmFunction? _visitDependents;

    /// <summary>arena.is_slot (object, offset): 1 for an Inside slot of a class, 2 for an array's element, else 0.</summary>
    void EmitArenaIsSlot(Emitter e, TypeDesc x, IGroupFacts g)
    {
        if (x is ArrayType at)
        {
            if (!g.IsInsideElements(x)) { e.I32(0); return; }
            e.Get(1); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32GeU);
            if (Kinds.Of(at.ElementType) != VK.Ref)
            {
                // (the offset within its element is one of the struct's references)
                int es = ((DefType)at.ElementType).InstanceFieldSize.AsInt, r = e.AddLocal(ValType.I32);
                var leaves = ReferenceLeaves(at.ElementType);
                e.Get(1); e.I32(ArrayDataOffset(at)); e.Op(WOp.I32Sub); e.I32(es); e.Op(WOp.I32RemU); e.Set(r);
                for (int k = 0; k < leaves.Count; k++) { e.Get(r); e.I32(leaves[k].Off); e.Op(WOp.I32Eq); if (k > 0) e.Op(WOp.I32Or); }
                if (leaves.Count == 0) e.I32(0);
                e.Op(WOp.I32And);
            }
            e.I32(1); e.Op(WOp.I32Shl);
            return;
        }
        var offs = InsideOffsets(x, g).ToList();
        if (offs.Count == 0) { e.I32(0); return; }
        for (int k = 0; k < offs.Count; k++) { e.Get(1); e.I32(offs[k]); e.Op(WOp.I32Eq); if (k > 0) e.Op(WOp.I32Or); }
    }

    /// <summary>IL2WASM_NO_ARENA_SWITCH=1: the arena dispatchers (clear, free, visit, finalize, is_slot) compare the
    /// type id with each cycle-capable type in turn, as before piece 4b.</summary>
    static readonly bool s_noArenaSwitch = Environment.GetEnvironmentVariable("IL2WASM_NO_ARENA_SWITCH") == "1";
    /// <summary>IL2WASM_NO_SLOT_TABLE=1: Rt.ArenaIsSlot is a call to rt.arena_is_slot, a dispatch to each type's own
    /// function, as before piece 4b.</summary>
    static readonly bool s_noSlotTable = Environment.GetEnvironmentVariable("IL2WASM_NO_SLOT_TABLE") == "1";
    Blob? _slotTable;
    readonly object _slotTableLock = new();

    /// <summary>Rt.ArenaIsSlot(obj, offset) written out where it is called (piece 4b, step 2): the answer of
    /// EmitArenaIsSlot for obj's type, read from the slot table (FillSlotTable) by obj's type id, with no call and no
    /// dispatch. The table: word 0 the number of type ids; word 1 + id the byte offset of the id's descriptor (0: no
    /// Inside slot, the answer is 0). A descriptor's first word h:
    /// - h &gt; 0, a class (or a box): h words of bits follow, bit w set when offset 4 w is an Inside slot: 1;
    /// - h == -1, an array of references: then its data offset; any offset at or past it: 2;
    /// - h &lt; -1, an array of structs: then its data offset, the element size and -1 - h words of bits over the
    ///   offsets within an element of its references: 2 for one of them at or past the data offset.</summary>
    void EmitIsSlotInline(Emitter e)
    {
        Blob t;
        lock (_slotTableLock) t = _slotTable ??= DataBlob([], 4);
        int off = e.AddLocal(ValType.I32), p = e.AddLocal(ValType.I32), h = e.AddLocal(ValType.I32), w = e.AddLocal(ValType.I32);
        e.Set(off);
        // (p: the descriptor's address, or 0)
        e.Load(WOp.I32Load, 4); e.Set(p);
        e.Get(p); e.I32Addr(t); e.Load(WOp.I32Load); e.Op(WOp.I32LtU);
        e.If(ValType.I32);
        e.Get(p); e.I32(2); e.Op(WOp.I32Shl); e.I32Addr(t); e.Op(WOp.I32Add); e.Load(WOp.I32Load, 4);
        e.Else(); e.I32(0); e.End();
        e.Set(p);
        e.Get(p);
        e.If(ValType.I32);
        {
            e.Get(p); e.I32Addr(t); e.Op(WOp.I32Add); e.Tee(p); e.Load(WOp.I32Load); e.Tee(h); e.I32(0); e.Op(WOp.I32GtS);
            e.If(ValType.I32);
            {
                // (a class: an aligned offset whose bit is set)
                e.Get(off); e.I32(2); e.Op(WOp.I32ShrU); e.Tee(w); e.Get(h); e.I32(5); e.Op(WOp.I32Shl); e.Op(WOp.I32LtU);
                e.Get(off); e.I32(3); e.Op(WOp.I32And); e.Op(WOp.I32Eqz); e.Op(WOp.I32And);
                e.If(ValType.I32);
                e.Get(p); e.Get(w); e.I32(5); e.Op(WOp.I32ShrU); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); e.Load(WOp.I32Load, 4);
                e.Get(w); e.Op(WOp.I32ShrU); e.I32(1); e.Op(WOp.I32And);
                e.Else(); e.I32(0); e.End();
            }
            e.Else();
            {
                // (an array: an offset at or past the data)
                e.Get(off); e.Get(p); e.Load(WOp.I32Load, 4); e.Op(WOp.I32GeU);
                e.If(ValType.I32);
                {
                    e.Get(h); e.I32(-1); e.Op(WOp.I32Eq);
                    e.If(ValType.I32);
                    e.I32(2);
                    e.Else();
                    // (of structs: the offset within its element one of the struct's references)
                    e.Get(off); e.Get(p); e.Load(WOp.I32Load, 4); e.Op(WOp.I32Sub); e.Get(p); e.Load(WOp.I32Load, 8); e.Op(WOp.I32RemU); e.Set(off);
                    e.Get(off); e.I32(2); e.Op(WOp.I32ShrU); e.Tee(w); e.I32(-1); e.Get(h); e.Op(WOp.I32Sub); e.I32(5); e.Op(WOp.I32Shl); e.Op(WOp.I32LtU);
                    e.Get(off); e.I32(3); e.Op(WOp.I32And); e.Op(WOp.I32Eqz); e.Op(WOp.I32And);
                    e.If(ValType.I32);
                    e.Get(p); e.Get(w); e.I32(5); e.Op(WOp.I32ShrU); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); e.Load(WOp.I32Load, 12);
                    e.Get(w); e.Op(WOp.I32ShrU); e.I32(1); e.Op(WOp.I32And); e.I32(1); e.Op(WOp.I32Shl);
                    e.Else(); e.I32(0); e.End();
                    e.End();
                }
                e.Else(); e.I32(0); e.End();
            }
            e.End();
        }
        e.Else(); e.I32(0); e.End();
    }

    /// <summary>The slot table EmitIsSlotInline reads (its layout there), from the answers EmitArenaIsSlot gives.</summary>
    void FillSlotTable(Blob t, int idCount, Func<TypeDesc, int> final, List<TypeDesc> cycle, IGroupFacts g)
    {
        var words = new List<int> { idCount };
        for (int k = 0; k < idCount; k++) words.Add(0);
        static int[] Bits(IEnumerable<int> offsets)
        {
            var offs = offsets.ToList();
            var bits = new int[offs.Count == 0 ? 0 : (offs.Max() >> 2) / 32 + 1];
            foreach (var o in offs) bits[(o >> 2) >> 5] |= 1 << ((o >> 2) & 31);
            return bits;
        }
        foreach (var x in cycle)
        {
            int start = words.Count * 4;
            if (x is ArrayType at)
            {
                if (!g.IsInsideElements(x)) continue;
                if (Kinds.Of(at.ElementType) == VK.Ref) words.AddRange([-1, ArrayDataOffset(at)]);
                else
                {
                    var leaves = ReferenceLeaves(at.ElementType).Select(l => l.Off).ToList();
                    // (no reference in the element: no offset is one, EmitArenaIsSlot's answer 0)
                    if (leaves.Count == 0 || leaves.Any(o => (o & 3) != 0)) { if (leaves.Count == 0) continue; throw new InvalidOperationException("slot table: an unaligned reference in " + at); }
                    var bits = Bits(leaves);
                    words.AddRange([-1 - bits.Length, ArrayDataOffset(at), ((DefType)at.ElementType).InstanceFieldSize.AsInt]);
                    words.AddRange(bits);
                }
            }
            else
            {
                var offs = InsideOffsets(x, g).ToList();
                if (offs.Count == 0) continue;
                if (offs.Any(o => (o & 3) != 0 || o < 0)) throw new InvalidOperationException("slot table: an unaligned slot in " + x);
                var bits = Bits(offs);
                words.Add(bits.Length);
                words.AddRange(bits);
            }
            words[1 + final(x)] = start;
        }
        var bytes = new byte[words.Count * 4];
        for (int k = 0; k < words.Count; k++) BitConverter.GetBytes(words[k]).CopyTo(bytes, k * 4);
        t.Bytes = bytes;
    }

    /// <summary>rt.retain and rt.release with the member counts (RuntimeGen.EmitArenaSupport, without the fused drop):
    /// a member's count word is -(outside count + 2); -1 is immortal, 0 dead.</summary>
    void RewriteCounts()
    {
        var retainSlow = ArenaRt("ArenaRetain");
        var releaseSlow = ArenaRt("ArenaRelease");
        {
            var f = Rt.Retain; f.Body.Clear(); f.Locals.Clear();
            var e = new Emitter(f);
            int r = e.AddLocal(ValType.I32);
            WatchEvent(e, 1);
            CheckedCount(e, false);
            e.Get(0); e.If();
            e.Get(0); e.Load(WOp.I32Load); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
            e.Else();
            // (a member with outside references takes one more in its own word; its first goes to its arena's record)
            e.Get(r); e.I32(-2); e.Op(WOp.I32LtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
            e.Else(); e.Get(r); e.I32(-2); e.Op(WOp.I32Eq);
            e.If();
            if (Parts) IfPart(e, 0, () => { e.Get(0); e.Call(PartRetainSlowFn); }, () => { e.Get(0); e.Call(retainSlow); });
            else { e.Get(0); e.Call(retainSlow); }
            e.End();
            e.End();
            e.End();
            e.End();
            e.Get(0);
        }
        {
            var f = Rt.Release; f.Body.Clear(); f.Locals.Clear();
            var e = new Emitter(f);
            int r = e.AddLocal(ValType.I32);
            WatchEvent(e, 2);
            CheckedCount(e, true);
            e.Get(0); e.If();
            e.Get(0); e.Load(WOp.I32Load); e.Tee(r); e.I32(1); e.Op(WOp.I32GtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
            e.Else();
            e.Get(r); e.I32(1); e.Op(WOp.I32Eq); e.If(); e.Get(0); e.I32(0); e.Store(WOp.I32Store); e.Get(0); e.Call(Rt.Destroy);
            e.Else();
            e.Get(r); e.I32(-3); e.Op(WOp.I32LtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
            e.Else();
            // (its last outside reference, or a release too many, which the checked runtime reports)
            e.Get(r); e.I32(-1); e.Op(WOp.I32LtS);
            e.If();
            if (Parts) IfPart(e, 0, () => { e.Get(0); e.Call(PartReleaseSlowFn); }, () => { e.Get(0); e.Call(releaseSlow); });
            else { e.Get(0); e.Call(releaseSlow); }
            e.End();
            e.End();
            e.End();
            e.End();
            e.End();
        }
    }

    /// <summary>Rt.AllocObject's start: an object of a cycle-capable type is made with the arena prefix.</summary>
    void PrefixAlloc()
    {
        var m = CoreMethod("Il2Wasm.Runtime", "Rt", "AllocObject");
        var alloc = _countInner.TryGetValue(m, out var inner) ? inner : FunctionFor(m);
        var tmp = new WasmFunction("tmp", alloc.Type);
        var pre = new Emitter(tmp);
        pre.Get(1); pre.Call(LateFn(ref _sccOfFn, "rt.scc_of", s_i_i));
        pre.If();
        pre.Get(0); pre.Get(1); pre.Call(ArenaRt("AllocObjectArena")); pre.Op(WOp.Return);
        pre.End();
        // (where the allocating code names the type, which of the two it is is known here: its call goes straight to
        // the one, AllocObjectArena or a copy of AllocObject without the question, as the operation-tree front end did.
        // Not in a counting build, whose counters are AllocObject's own; IL2WASM_NO_ALLOC_REDIRECT=1: the question at
        // every allocation)
        if (CountObjects || RcStats != null || s_noAllocRedirect) { alloc.Body.InsertRange(0, tmp.Body); return; }
        var plain = Module.AddFunction(alloc.Name + " [plain]", alloc.Type);
        plain.Body = [.. alloc.Body]; plain.Locals = [.. alloc.Locals]; plain.IsObjectAlloc = alloc.IsObjectAlloc;
        _plainAlloc = plain;
        alloc.Body.InsertRange(0, tmp.Body);
        var arena = ArenaRt("AllocObjectArena");
        var g = Groups;
        foreach (var f in Module.Functions)
        {
            if (f.IsImport || f == alloc || f == plain) continue;
            var body = f.Body;
            for (int i = 1; i < body.Count; i++)
                if (body[i].Op == WOp.Call && ReferenceEquals(body[i].Ref, alloc) && body[i - 1].Op == WOp.I32Const && body[i - 1].Ref is TypeIdRef t && t.Id < _types.Count)
                    body[i] = body[i] with { Ref = g.SccOf(_types[t.Id]) != 0 ? arena : plain };
        }
    }
    static readonly bool s_noAllocRedirect = Environment.GetEnvironmentVariable("IL2WASM_NO_ALLOC_REDIRECT") == "1";

    readonly Dictionary<MethodDesc, WasmFunction> _countInner = new();
}
