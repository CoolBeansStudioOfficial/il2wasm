#nullable enable
using System;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Reflection's writes to fields (docs/design/SHIFT-5.md 2.1, 3.1): which fields FieldInfo.SetValue and the other field
// setters can reach, and what they write. STUB (shift 5 piece `reflect` replaces the bodies, never the signatures): every
// field as soon as a setter is reached, which is the rule Groups.cs, Solver.cs and TypeSets.cs each apply today.
public sealed partial class ProgramSolution
{
    bool? _reflectionSetsFields;

    /// <summary>Some field setter is reached (FieldInfo.SetValue and its overrides; the stub looks for SetValue* on a
    /// FieldInfo subclass, as the three copies it replaces do).</summary>
    public bool ReflectionSetsFields => _reflectionSetsFields ??= Methods.Items.Any(m => m.GetName().StartsWith("SetValue", StringComparison.Ordinal) && DerivesFrom(m.OwningType, "System.Reflection", "FieldInfo"));

    /// <summary>Reflection can set this field: a setter is reached and the field can have a FieldInfo. Stub: every field
    /// as soon as a setter is reached. IL2WASM_NO_REFLECT_SCOPE=1 keeps that rule once the piece lands.</summary>
    public bool ReflectionSettable(FieldDesc f) => ReflectionSetsFields;

    /// <summary>The reached setter calls' value sets, for each settable field (the type sets write them into the field's
    /// keys). Stub: none (today's type sets do not model them; the closing of every hub is the defence).</summary>
    internal void ReflectionWrites(Action<FieldDesc, IdSet?> write) { }

    /// <summary>The value a record's field-writing thunk stores: the method and parameter whose set its read of args[0]
    /// takes (TypeSets.cs). Stub: null (the read stays the element key's, as today).</summary>
    public (MethodDesc Method, int Param)? FieldThunkValue(MethodDesc thunk) => null;
}
