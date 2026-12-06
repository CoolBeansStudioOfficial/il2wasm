#nullable enable
using System;
using System.Collections.Generic;
using Il2Wasm.Wasm;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

// Exact instances share code (docs/design/SHIFT-4.md 2.4, piece D).
//
// Phase 1: the instance families. Wasm/ShareConstants.cs merges the instantiations of one generic definition whose
// bodies differ only in constants and in which function of one signature they call (through the table, the callee's
// index a hidden parameter, as .NET's shared code takes its generic dictionary). It finds the members of such a
// family by WasmFunction.Family, which the operation-tree front end set (Lowering.GenericFamily) and the IL front end
// never did: every family was a set of unrelated functions to the pass, so an instance calling its own sibling
// (IntroSort<R1> calling PickPivotAndPartition<R1>, Select<R1,int> making SelectListIterator<R1,int>) kept a body per
// instance. SetFamily is called where a method's function is made (IlCompiler.FunctionFor, VariantFor), beside
// SetFrame. IL2WASM_NO_SHARE_INSTANCES=1: no families (the module as before this piece).
public sealed partial class IlCompiler
{
    static readonly bool s_noShareInstances = Environment.GetEnvironmentVariable("IL2WASM_NO_SHARE_INSTANCES") == "1";
    static readonly bool s_valueFamilies = Environment.GetEnvironmentVariable("IL2WASM_SHARE_VALUE_FAMILIES") == "1";

    /// <summary>The generic definition a method's function is an instantiation of (a generic method, or a method of
    /// a generic type, at any nesting), with the variant's suffix: functions of one family may share one body
    /// (ShareConstants). Not generic: no family.</summary>
    internal static void SetFamily(WasmFunction f, MethodDesc m, string suffix = "")
    {
        if (s_noShareInstances) return;
        bool generic = m.HasInstantiation;
        bool allRef = true;
        foreach (var a in m.Instantiation) allRef &= !a.IsValueType && !a.IsByRefLike && !a.IsPointer && !a.IsFunctionPointer;
        for (var t = m.OwningType as MetadataType; t != null; t = t.ContainingType)
        {
            if (t.HasInstantiation) generic = true;
            foreach (var a in t.Instantiation) allRef &= !a.IsValueType && !a.IsByRefLike && !a.IsPointer && !a.IsFunctionPointer;
        }
        // (the family is the canonical form, as .NET shares code: reference arguments __Canon, value arguments exact.
        // Select<A,int> and Select<B,int> are one family; IntroSort<int> keeps its own code, whose calls of its
        // siblings stay direct, where the engine inlines them, and does not join IntroSort<string> to call its
        // comparisons through the table. IL2WASM_SHARE_VALUE_FAMILIES=1: one family per definition.)
        // An instance over value types only is its own canonical form, a family of one: none, so that it still
        // shares with its likes by constants alone (SharedArrayPool<int>.Return and <char>'s), as before families.
        if (!generic) return;
        var canon = m.GetCanonMethodTarget(CanonicalFormKind.Specific);
        if (!s_valueFamilies && canon == m) return;
        f.Family = (s_valueFamilies ? m.GetTypicalMethodDefinition() : canon).ToString() + suffix;
        f.RefFamily = allRef;
    }

    // ------------------------------------------------------------------ shift 6's hooks (declared in IlCompiler.cs)

    /// <summary>SetFamilyHook, called after SetFrame where a method's function is made (FunctionFor, VariantFor).</summary>
    static partial void SetFamilyHook(WasmFunction f, MethodDesc m, string suffix) => SetFamily(f, m, suffix);

    IDispatchCases? _dispatchCases;

    /// <summary>DispatchCasesHook, asked by the dispatch writer for a stub's cases (Lower/DispatchCases.cs: one per class of
    /// identical implementations, then piece B's universal adapters). IL2WASM_NO_SHARE_INSTANCES=1: one case per
    /// implementation, in the writer's order, as before.</summary>
    partial void DispatchCasesHook(MethodDesc slot, List<(TypeDesc type, MethodDesc impl)> candidates, ref IReadOnlyList<(int[] typeIds, WasmFunction fn, bool box)>? cases)
        => cases = (_dispatchCases ??= new DispatchCases(t => _finalIds[_typeIds[t]], FunctionFor, this)).Cases(slot, candidates);
}
