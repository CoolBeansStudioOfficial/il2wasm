using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using Op = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// An allocation of a size known at the call (a `new` of a class, a box) goes to a function of that size's class: the
// usual case of Rt.AllocObject (a freed block of the size, or the next block of its run) with the size's arithmetic and
// the clearing loop worked out, and Rt.AllocObject for the rest. An engine inlines a small function into its callers and
// calls a large one, within a budget it gives each function by its size (V8: about 3 times the function's own size);
// the whole of Rt.AllocObject (229 graph nodes) did not fit that budget where a recursive method (Build) had spent it on
// itself first, and the allocation stayed a call (docs/SPEED.md). The class function is about a third of that.
//
// The same behaviour as Rt.AllocObject's single-threaded usual case, to the byte: s_allocated is added first, the freed
// block is taken off the size's hot slot and cleared, else the run's next block; a build that asks for more (threads,
// generations, a stress build, the counters, the checked build) keeps the call as it was. IL2WASM_NO_ALLOC_CLASSES=1: off.
public sealed partial class IlCompiler
{
    static readonly bool s_noAllocClasses = Environment.GetEnvironmentVariable("IL2WASM_NO_ALLOC_CLASSES") == "1";
    /// <summary>The largest size (bytes) that gets a class function: its clearing is unrolled (a store of 8 bytes each).</summary>
    const int AllocClassMax = 128;
    readonly Dictionary<int, WasmFunction> _allocClass = new();
    /// <summary>The Rt.AllocObject copy that the calls with a type that has no arena prefix go to (PrefixAlloc), if any.</summary>
    WasmFunction? _plainAlloc;

    /// <summary>The build that the size classes (allocation and free) are written for: one thread, no counters, not the checked build.</summary>
    bool ClassesAllowed => !(Ir.Constants.Threads || CountObjects || RcStats != null || Ir.Constants.CheckedBuild
            || Ir.Constants.Generations || Ir.Constants.ObjectsCounted || Ir.Constants.Switch("GcStress") == 1);

    static readonly bool s_noFreeClasses = Environment.GetEnvironmentVariable("IL2WASM_NO_FREE_CLASSES") == "1";
    /// <summary>The largest size (bytes) that gets a free function of its class.</summary>
    const int FreeClassMax = 256;
    readonly Dictionary<int, WasmFunction> _freeClass = new();
    /// <summary>Rt.FreeSmallOld, asked for with the other runtime calls of the destroy functions (a call asked for after the last compile has no body).</summary>
    WasmFunction? _freeSmallOld;

    void RequestFreeClasses()
    {
        if (s_noFreeClasses || !ClassesAllowed) return;
        _freeSmallOld = FunctionFor(CoreMethod("Il2Wasm.Runtime", "Rt", "FreeSmallOld"));
    }

    /// <summary>A call of Rt.FreeObject with a size known at the call (a destroy function's) goes to rt.free<size>: FreeObject's
    /// usual case (the block kept aside for the next allocation of its size, the one that was there back on its page) with the
    /// size's arithmetic worked out and the page's list push written in it, and Rt.FreeSmallOld for the rest. The same reason as
    /// the allocation classes: an engine inlines a small function and, where its budget for a function is spent, calls the
    /// large one, and the free of a tree's nodes was then three calls (FreeObject, FreeSmallOld, the map lookup). IL2WASM_NO_FREE_CLASSES=1: off.</summary>
    void FreeClasses()
    {
        if (s_noFreeClasses || _freeSmallOld == null) return;
        var free = Rt.Free;
        var rt = (MetadataType)CoreMethod("Il2Wasm.Runtime", "Rt", "FreeObject").OwningType;
        FieldDesc? Field(string n) => rt.GetFields().FirstOrDefault(f => f.IsStatic && f.GetName() == n);
        if (Field("s_hot") is not { } hotField || Field("s_mapTop") is not { } mapField) return;
        var hotAt = StaticAddress(hotField);
        var mapAt = StaticAddress(mapField);
        foreach (var f in Module.Functions.ToList())
        {
            if (f.IsImport || f == free || _freeClass.ContainsValue(f)) continue;
            var body = f.Body;
            for (int i = 1; i < body.Count; i++)
            {
                if (body[i].Op != Op.Call || !ReferenceEquals(body[i].Ref, free)) continue;
                if (body[i - 1].Op != Op.I32Const || body[i - 1].Ref != null) continue;
                int size = (int)body[i - 1].Imm;
                if (size <= 0 || ((size + 3) & ~3) > FreeClassMax) continue;
                if (!_freeClass.TryGetValue(size, out var fn)) fn = _freeClass[size] = FreeClassFunction(size, free, hotAt, mapAt);
                body[i] = body[i] with { Ref = fn };
            }
        }
    }

    /// <summary>The free function of `size`: the same parameters as Rt.FreeObject (the size is not read).</summary>
    WasmFunction FreeClassFunction(int size, WasmFunction free, IAddress hotAt, IAddress mapAt)
    {
        const int PageSize = 16384;
        int s = (size + 3) & ~3;
        var fn = Module.AddFunction("rt.free" + size, free.Type);
        var e = new Emitter(fn);
        int slot = e.AddLocal(ValType.I32), old = e.AddLocal(ValType.I32), leaf = e.AddLocal(ValType.I32), ent = e.AddLocal(ValType.I32), pg = e.AddLocal(ValType.I32), used = e.AddLocal(ValType.I32);
        // (the block kept aside for the size, and the one that was there)
        e.I32Addr(hotAt); e.Load(Op.I32Load); e.I32((s >> 2) * 4); e.Op(Op.I32Add); e.Set(slot);
        e.Get(slot); e.Load(Op.I32Load); e.Set(old);
        e.Get(slot); e.Get(0); e.Store(Op.I32Store);
        e.Get(0); e.I32(0); e.Store(Op.I32Store);
        e.Get(old);
        e.If();
        var slow = e.Block();
        // (the old block's page, by the map of granules: leaf of 4 MB, entry of 1 KB; a page's entry is 1 in its low bits)
        e.I32Addr(mapAt); e.Load(Op.I32Load); e.Get(old); e.I32(22); e.Op(Op.I32ShrU); e.I32(2); e.Op(Op.I32Shl); e.Op(Op.I32Add); e.Load(Op.I32Load); e.Tee(leaf);
        e.Op(Op.I32Eqz); e.BrIf(slow);
        e.Get(leaf); e.Get(old); e.I32(10); e.Op(Op.I32ShrU); e.I32(4095); e.Op(Op.I32And); e.I32(2); e.Op(Op.I32Shl); e.Op(Op.I32Add); e.Load(Op.I32Load);
        e.I32(7); e.Op(Op.I32And); e.I32(1); e.Op(Op.I32Ne); e.BrIf(slow);
        e.Get(old); e.I32(~(PageSize - 1)); e.Op(Op.I32And); e.Tee(pg);
        e.Load(Op.I32Load, 16); e.I32(1); e.Op(Op.I32Sub); e.Tee(used); e.Op(Op.I32Eqz); e.BrIf(slow);
        e.Get(pg); e.Load(Op.I32Load, 20); e.I32(1); e.Op(Op.I32And); e.Op(Op.I32Eqz); e.BrIf(slow);
        e.Get(old); e.Get(pg); e.Load(Op.I32Load); e.Store(Op.I32Store, 4);
        e.Get(pg); e.Get(old); e.Store(Op.I32Store);
        e.Get(pg); e.Get(used); e.Store(Op.I32Store, 16);
        e.Op(Op.Return);
        e.End();
        // (not the usual case: FreeSmallOld does it all, as FreeObject calls it)
        e.Get(old); e.I32(s); e.Call(_freeSmallOld!);
        e.End();
        return fn;
    }

    void AllocClasses()
    {
        if (s_noAllocClasses || !ClassesAllowed) return;
        var m = CoreMethod("Il2Wasm.Runtime", "Rt", "AllocObject");
        var alloc = FunctionFor(m);
        var target = _plainAlloc ?? alloc;
        var rt = (MetadataType)m.OwningType;
        FieldDesc? Field(string n) => rt.GetFields().FirstOrDefault(f => f.IsStatic && f.GetName() == n);
        if (Field("s_hot") is not { } hotField || Field("s_allocated") is not { } allocatedField) return;
        var hotAt = StaticAddress(hotField);
        var allocatedAt = StaticAddress(allocatedField);
        foreach (var f in Module.Functions.ToList())
        {
            if (f.IsImport || f == alloc || f == target || _allocClass.ContainsValue(f)) continue;
            var body = f.Body;
            for (int i = 2; i < body.Count; i++)
            {
                if (body[i].Op != Op.Call || !ReferenceEquals(body[i].Ref, target)) continue;
                if (body[i - 1].Op != Op.I32Const || body[i - 1].Ref is not TypeIdRef || body[i - 2].Op != Op.I32Const || body[i - 2].Ref != null) continue;
                int size = (int)body[i - 2].Imm;
                if (size <= 0 || ((size + 3) & ~3) > AllocClassMax) continue;
                if (!_allocClass.TryGetValue(size, out var fn)) fn = _allocClass[size] = AllocClassFunction(size, target, hotAt, allocatedAt);
                body[i] = body[i] with { Ref = fn };
            }
        }
    }

    /// <summary>The class function of `size`: the same parameters as Rt.AllocObject (the size is not read).</summary>
    WasmFunction AllocClassFunction(int size, WasmFunction target, IAddress hotAt, IAddress allocatedAt)
    {
        const int MaxSmallClasses = 2048 / 4 + 1; // Rt.Classes: the hot table's three arrays are this many words apart
        int s = (size + 3) & ~3;
        int slot = (s >> 2) * 4, runAt = slot + MaxSmallClasses * 4, runEnd = slot + 2 * MaxSmallClasses * 4;
        var fn = Module.AddFunction("rt.alloc" + size, target.Type);
        fn.IsObjectAlloc = true;
        var e = new Emitter(fn);
        int hot = e.AddLocal(ValType.I32), head = e.AddLocal(ValType.I32), run = e.AddLocal(ValType.I32);
        var done = e.Block(ValType.I32);
        // (s_allocated += size, as Rt.AllocObject does first, in the paths that return here; the fallback's call adds its own)
        void Counted() { e.I32Addr(allocatedAt); e.I32Addr(allocatedAt); e.Load(Op.I64Load); e.I64(size); e.Op(Op.I64Add); e.Store(Op.I64Store); }
        e.I32Addr(hotAt); e.Load(Op.I32Load); e.Tee(hot);
        e.If();
        // the block last freed of the size: taken, cleared (8 bytes at a time from the end, down to the second 8), given its header
        e.Get(hot); e.Load(Op.I32Load, slot); e.Tee(head);
        e.If();
        Counted();
        e.Get(hot); e.I32(0); e.Store(Op.I32Store, slot);
        for (int p = s - 8; p > 0; p -= 8) { e.Get(head); e.I64(0); e.Store(Op.I64Store, p); }
        e.Get(head); e.I32(1); e.Store(Op.I32Store, 0);
        e.Get(head); e.Get(1); e.Store(Op.I32Store, 4);
        e.Get(head); e.Br(done);
        e.End();
        // else the next block of the size's run (memory never used, clear already)
        e.Get(hot); e.Load(Op.I32Load, runAt); e.Tee(run);
        e.Get(hot); e.Load(Op.I32Load, runEnd);
        e.Op(Op.I32Ne);
        e.If();
        Counted();
        e.Get(hot); e.Get(run); e.I32(s); e.Op(Op.I32Add); e.Store(Op.I32Store, runAt);
        e.Get(run); e.I32(1); e.Store(Op.I32Store, 0);
        e.Get(run); e.Get(1); e.Store(Op.I32Store, 4);
        e.Get(run); e.Br(done);
        e.End();
        e.End();
        // the rest: Rt.AllocObject (the block of a page, a new page, memory growth)
        e.Get(0); e.Get(1); e.Call(target);
        e.End();
        return fn;
    }
}
