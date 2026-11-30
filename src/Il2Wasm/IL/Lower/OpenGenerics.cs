#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

/// <summary>
/// MakeGenericType of a generic definition over arguments the analysis cannot follow (Microsoft.Extensions.DependencyInjection builds `Repo&lt;string&gt;` for
/// a request for `IRepo&lt;string&gt;` from an open registration `IRepo&lt;&gt;` to `Repo&lt;&gt;`). The program is compiled whole, so a type that has no code
/// cannot be made at run time. Each such definition (FlowSolver.OpenDefs) is therefore instantiated here over the reference types that name it:
/// an instance of it is made when one of its interfaces or its base is an instance the program names (the request's service type: a `typeof` or a
/// type argument of the code that asks), with the argument that instance has. A request for a service type the program never names finds no
/// instance, as before. Value-type arguments are never made. IL2WASM_NO_OPEN_GENERICS=1: none.
/// </summary>
public sealed partial class IlCompiler
{
    static readonly bool s_noOpenGenerics = Environment.GetEnvironmentVariable("IL2WASM_NO_OPEN_GENERICS") == "1";

    List<TypeDesc> OpenGenericInstances()
    {
        var made = new List<TypeDesc>();
        if (s_noOpenGenerics || Facts.Flow.OpenDefs.Count == 0 && !Facts.Flow.OpenUnknownDef) return made;
        var defs = new HashSet<TypeDesc>(Facts.Flow.OpenDefs);
        if (Facts.Flow.OpenUnknownDef) foreach (var t in Facts.TypeObjects) if (t is MetadataType { IsGenericDefinition: true, IsInterface: false, IsValueType: false }) defs.Add(t);
        // (the generic instances the program names, and the reference types that are their arguments)
        var named = new HashSet<TypeDesc>();
        var args = new List<TypeDesc>();
        var seenArg = new HashSet<TypeDesc>();
        foreach (var t in _types.Concat(_constructedOrder).ToList())
        {
            if (t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false } g || g.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
                || g.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
            named.Add(g);
            foreach (var a in g.Instantiation)
                if (IsReferenceArgument(a) && seenArg.Add(a)) args.Add(a);
        }
        foreach (var def in defs.OrderBy(d => d.ToString(), StringComparer.Ordinal))
        {
            if (def is not MetadataType md || !md.IsGenericDefinition || md.Instantiation.Length is < 1 or > 2 || md.IsValueType) continue;
            var combos = md.Instantiation.Length == 1 ? args.Select(a => new[] { a }) : args.SelectMany(a => args.Select(b => new[] { a, b }));
            foreach (var combo in combos)
            {
                TypeDesc? inst;
                try { inst = md.Context.GetInstantiatedType(md, new Instantiation(combo)); if (!inst.CheckConstraints()) continue; }
                catch (TypeSystemException) { continue; }
                bool wanted = inst.BaseType is { } bt && bt.HasInstantiation && named.Contains(bt);
                if (!wanted) foreach (var it in inst.RuntimeInterfaces) if (it.HasInstantiation && named.Contains(it)) { wanted = true; break; }
                if (wanted) made.Add(inst);
            }
        }
        return made;
    }

    static bool IsReferenceArgument(TypeDesc a) =>
        !a.IsValueType && !a.IsPointer && !a.IsByRef && !a.IsFunctionPointer && !a.IsVoid && !a.IsGenericParameter && !a.IsCanonicalSubtype(CanonicalFormKind.Any)
        && !a.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && a is not MetadataType { IsByRefLike: true };
}
