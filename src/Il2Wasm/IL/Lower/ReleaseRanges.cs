#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// The release of a range of references whose element type is exact (a sealed class, or string): Array.Clear, List's
// RemoveRange and Clear, an array's own destruction. The generic range calls rt.release for each element, and the last
// reference then goes through rt.destroy: the dispatch on the type id, the depth count's prologue and epilogue, and a
// call of Rt.FreeObject, about five calls an object (the frames-threads churn's drop of 20,000 particles: 185 us
// against NativeAOT's 8). An element of a sealed class is of exactly that class, so its destruction is known where the
// range is let go: the count's test, then that class's case of rt.destroy written in the loop (its weak handles' hook,
// the releases of its fields, the free with the size's kept-aside block swapped in place). Nothing changes in what a
// program can see: the same objects are destroyed in the same order (first to last, each one's fields in field order)
// within the same release, and a class with a finalizer, a cycle-capable class (an arena's member), a part, or a class
// whose destruction is the sealed tail's loop keeps the generic range. The depth count is not taken for the class's
// own case: what its fields' releases destroy goes through rt.destroy, which counts as before, so the nesting stays
// bounded. Only without threads, outside the checked build. IL2WASM_NO_EXACT_RANGES=1: the generic range.
public sealed partial class IlCompiler
{
    static readonly bool s_noExactRanges = Environment.GetEnvironmentVariable("IL2WASM_NO_EXACT_RANGES") == "1";
    /// <summary>IL2WASM_EXACT_RANGES_BREAK=1 (f780's proof that the loop's copy is the destruction): the fields are not let go.</summary>
    static readonly bool s_exactRangesBreak = Environment.GetEnvironmentVariable("IL2WASM_EXACT_RANGES_BREAK") == "1";
    /// <summary>The release ranges whose bodies wait for the whole program (the groups, the weak handles' hook): filled
    /// by EmitExactRanges in GenerateLate.</summary>
    readonly List<(WasmFunction F, TypeDesc T)> _lateRanges = [];

    /// <summary>A release range of this element type may be the exact one (decided again, with the whole program, in
    /// EmitExactRanges).</summary>
    internal bool ExactRangeCandidate(TypeDesc t) =>
        !s_noExactRanges && !ThreadBuild && !Ir.Constants.CheckedBuild && Kinds.Of(t) == VK.Ref
        && (t.IsString || t is MetadataType { IsSealed: true, IsInterface: false, IsValueType: false } mt && !mt.IsArray && !mt.IsObject && !mt.IsAbstract
            && !mt.IsCanonicalSubtype(CanonicalFormKind.Any));

    internal void LateRange(WasmFunction f, TypeDesc t) => _lateRanges.Add((f, t));

    /// <summary>The class's destruction can be written in a range's loop (see the file's header).</summary>
    bool ExactRangeClass(TypeDesc x)
    {
        if (x.IsString) return true;
        if (FinalizerOf(x) != null || SealedTail(x) != null) return false;
        if (_groups is { Any: true } g && g.SccOf(x) != 0) return false;
        if (Groups.AnyParts && Groups.PartTypes.Any(p => p.Type == x)) return false;
        return true;
    }

    /// <summary>The bodies of the release ranges asked for while lowering (RtFns.Range).</summary>
    void EmitExactRanges()
    {
        for (int k = 0; k < _lateRanges.Count; k++)
        {
            var (f, t) = _lateRanges[k];
            var e = new Emitter(f);
            if (!ExactRangeClass(t)) { EmitGenericRange(e, t); continue; }
            EmitExactRange(e, t);
        }
        _lateRanges.Clear();
    }

    void EmitGenericRange(Emitter e, TypeDesc t)
    {
        int i = e.AddLocal(ValType.I32);
        var brk = e.Block(); var loop = e.Loop();
        e.Get(i); e.Get(1); e.Op(WOp.I32GeU); e.BrIf(brk);
        e.Get(0); e.Get(i); e.I32(4); e.Op(WOp.I32Mul); e.Op(WOp.I32Add);
        e.Load(WOp.I32Load); e.Call(Rt.Release);
        e.Get(i); e.I32(1); e.Op(WOp.I32Add); e.Set(i); e.Br(loop);
        e.End(); e.End();
    }

    /// <summary>(addr, count): each element's count taken down; the last reference's object destroyed in place.</summary>
    void EmitExactRange(Emitter e, TypeDesc x)
    {
        int p = e.AddLocal(ValType.I32), c = e.AddLocal(ValType.I32), end = e.AddLocal(ValType.I32);
        // end = addr + 4 * count; the elements first to last
        e.Get(0); e.Get(1); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); e.Set(end);
        var brk = e.Block(); var loop = e.Loop();
        e.Get(0); e.Get(end); e.Op(WOp.I32GeU); e.BrIf(brk);
        e.Get(0); e.Load(WOp.I32Load); e.Tee(p);
        e.If();
        e.Get(p); e.Load(WOp.I32Load); e.Tee(c); e.I32(1); e.Op(WOp.I32GtS);
        e.If();
        e.Get(p); e.Get(c); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
        e.Else();
        e.Get(c); e.I32(1); e.Op(WOp.I32Eq);
        e.If();
        // the last reference: rt.release's step (the count word to 0), then x's case of rt.destroy
        e.Get(p); e.I32(0); e.Store(WOp.I32Store);
        EmitExactDestroy(e, x, p);
        e.Else();
        // (an immortal object, a release too many: as rt.release does it)
        e.Get(p); e.Call(Rt.Release);
        e.End();
        e.End();
        e.End();
        e.Get(0); e.I32(4); e.Op(WOp.I32Add); e.Set(0); e.Br(loop);
        e.End(); e.End();
    }

    /// <summary>x's case of rt.destroy (Generate's Case, without the depth count) on the object in local p.</summary>
    void EmitExactDestroy(Emitter e, TypeDesc x, int p)
    {
        if (_marks) EmitOnDestroy(e, p);
        if (x.IsString)
        {
            e.Get(p); e.Get(p); e.Load(WOp.I32Load, 12); e.I32(1); e.Op(WOp.I32Shl); e.I32(18); e.Op(WOp.I32Add);
            e.Call(FreeFor(x));
            return;
        }
        for (TypeDesc? t = x; t != null; t = t.BaseType)
            foreach (var fd in t.GetFields())
            {
                if (fd.IsStatic || s_exactRangesBreak) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) ReleaseField(e, () => e.Get(p), fd);
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { e.Get(p); e.I32(IlContext.FieldOffset(fd)); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
            }
        int size = IlContext.InstanceSize((DefType)x), s = (size + 3) & ~3;
        // (a build that counts objects, the tests' leak check, frees through Rt.FreeObject's counted wrapper, as rt.destroy does)
        if (s <= 128 && !Ir.Constants.Generations && !CountObjects && _freeSmallOld != null && _hotAt != null)
        {
            // Rt.FreeObject's usual case: the block kept aside for the next allocation of its size, the one that was
            // there back onto its page (its count word is 0 already)
            int h = e.AddLocal(ValType.I32), old = e.AddLocal(ValType.I32);
            e.I32Addr(_hotAt); e.Load(WOp.I32Load); e.I32(s); e.Op(WOp.I32Add); e.Tee(h);
            e.Load(WOp.I32Load); e.Set(old);
            e.Get(h); e.Get(p); e.Store(WOp.I32Store);
            e.Get(old);
            e.If(); e.Get(old); e.I32(s); e.Call(_freeSmallOld); e.End();
            return;
        }
        e.Get(p); e.I32(size); e.Call(FreeFor(x));
    }

    WasmFunction? _freeSmallOld;
    IAddress? _hotAt;

    /// <summary>Asked for before the last compile (Finish): Rt.FreeSmallOld and Rt.s_hot, which the exact ranges' free uses.</summary>
    void RequestExactRangeParts()
    {
        if (s_noExactRanges || ThreadBuild || Ir.Constants.CheckedBuild) return;
        var m = TryCoreMethod("Il2Wasm.Runtime", "Rt", "FreeSmallOld");
        var rt = m?.OwningType as MetadataType;
        var hot = rt?.GetFields().FirstOrDefault(f => f.IsStatic && f.GetName() == "s_hot");
        if (m == null || hot == null) return;
        _freeSmallOld = FunctionFor(m);
        _hotAt = StaticAddress(hot);
    }
}
