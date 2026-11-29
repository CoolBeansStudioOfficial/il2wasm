#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Reach;

/// <summary>What one round of reaching the whole program found, for the next round (NetWasm's reducing reachability
/// closure, on il2wasm's IR). The first round assumes nothing; each later round uses what the round before saw, and
/// reaches a subset of it, because every fact only removes code: so each round's facts hold for the next, and the
/// rounds stop when a round proves nothing new (IL2WASM_IL_ROUNDS=n caps them; 1: one round, no facts).
/// <list type="bullet">
/// <item>the static fields some reached code writes (stsfld, or their address taken): every other one reads as its
/// default (IL2WASM_NO_UNWRITTEN_STATICS=1: none);</item>
/// <item>each method's arguments, met over all the calls the constant propagation saw, for methods reached by no other
/// way (a dispatch, ldftn, the entry, the runtime's generated code): a constant at every call is a constant in the body
/// (IL2WASM_NO_CONSTANT_ARGS=1: none);</item>
/// <item>each dispatch slot's implementations over the types the round constructed: a virtual call whose every
/// implementation has the same constant value has that value (IL2WASM_NO_DEVIRT_VALUES=1: none).</item>
/// </list></summary>
public sealed class RoundFacts
{
    public static readonly int Rounds = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS"), out var r) && r > 0 ? r : 8;
    public static readonly bool NoUnwrittenStatics = Environment.GetEnvironmentVariable("IL2WASM_NO_UNWRITTEN_STATICS") == "1";
    public static readonly bool NoConstantArgs = Environment.GetEnvironmentVariable("IL2WASM_NO_CONSTANT_ARGS") == "1";
    public static readonly bool NoDevirtValues = Environment.GetEnvironmentVariable("IL2WASM_NO_DEVIRT_VALUES") == "1";

    public readonly HashSet<FieldDesc> WrittenStatics;
    public readonly Dictionary<MethodDesc, Val[]> Args;
    public readonly HashSet<MethodDesc> Indirect;
    public readonly Dictionary<MethodDesc, MethodDesc[]> Implementations;
    /// <summary>Each method's value at every return the constant propagation saw run.</summary>
    public readonly Dictionary<MethodDesc, Val> Returns;
    string _fingerprint;

    public RoundFacts(HashSet<FieldDesc> written, Dictionary<MethodDesc, Val[]> args, HashSet<MethodDesc> indirect, Dictionary<MethodDesc, MethodDesc[]> impls, Dictionary<MethodDesc, Val> returns)
    {
        WrittenStatics = written; Args = args; Indirect = indirect; Implementations = impls; Returns = returns;
        _fingerprint = Fingerprint();
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_DUMP") is { Length: > 0 } dump) System.IO.File.WriteAllText(dump + "." + s_dumps++, _fingerprint);
    }

    /// <summary>The facts as text in a fixed order: two rounds that proved the same have the same.</summary>
    string Fingerprint()
    {
        var written = WrittenStatics; var args = Args; var indirect = Indirect; var impls = Implementations; var returns = Returns;
        var parts = new List<string>();
        parts.AddRange(written.Select(f => "w " + f));
        parts.AddRange(args.Where(a => !indirect.Contains(a.Key)).Select(a => "a " + a.Key + " " + string.Join(",", a.Value)));
        parts.AddRange(impls.Select(i => "i " + i.Key + " " + string.Join(",", i.Value.Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal))));
        parts.AddRange(returns.Where(r => r.Value.State != Val.S.Bottom).Select(r => "r " + r.Key + " " + r.Value));
        parts.Sort(StringComparer.Ordinal);
        return string.Join("\n", parts);
    }

    /// <summary>After the facts were adjusted in place (Lower/Converge.cs).</summary>
    internal void Refingerprint() => _fingerprint = Fingerprint();

    static int s_dumps;

    public bool SameAs(RoundFacts o) => _fingerprint == o._fingerprint;

    public override string ToString() => $"{Fields.Count(f => f.Value.State != Val.S.Bottom)} fields with a value, {WrittenStatics.Count} statics written, {Args.Count(a => !Indirect.Contains(a.Key) && a.Value.Any(v => v.IsConst))} methods with a constant argument, {Args.Count(a => !Indirect.Contains(a.Key) && a.Value.Any(v => v.State == Val.S.Range))} with a range, {Returns.Count(r => r.Value.State == Val.S.Range)} returns in a range, {Implementations.Count} slots";

    /// <summary>The reads an import makes of these facts, while ProgramFacts.Import records them (ImportCache): each
    /// read's kind, key, index and answer.</summary>
    internal List<(char Kind, object Key, int Index, string Answer)>? Log;

    /// <summary>A read again, as ImportCache replays it on a later round's facts.</summary>
    internal string Answer(char kind, object key, int index) => kind switch
    {
        'a' => ArgCore((MethodDesc)key, index).ToString(),
        'r' => ReturnCore((MethodDesc)key).ToString(),
        'f' => FieldCore((FieldDesc)key).ToString(),
        'w' => WrittenCore((FieldDesc)key) ? "1" : "0",
        'p' => PreinitValue?.Invoke((FieldDesc)key)?.ToString() ?? "-",
        'x' => ReachedCore((MethodDesc)key) ? "1" : "0",
        'c' => string.Join(";", ConstructedCore((TypeDesc)key).Select(t => t.ToString())),
        'i' => ImplsTextOf((MethodDesc)key),
        _ => throw new InvalidOperationException("read " + kind),
    };

    static string ImplsText(MethodDesc[]? impls) => impls == null ? "-" : string.Join(";", impls.Select(x => x.ToString()));

    /// <summary>A slot's implementations as text, made once per round (the import cache records and replays it for
    /// every import that reads the slot; one copy each).</summary>
    string ImplsTextOf(MethodDesc slot)
    {
        if (!_implsText.TryGetValue(slot, out var t)) _implsText[slot] = t = ImplsText(ImplsCore(slot));
        return t;
    }

    readonly Dictionary<MethodDesc, string> _implsText = new();

    /// <summary>The types the round before constructed (made objects of: new, boxes, arrays, the runtime's own).</summary>
    public HashSet<TypeDesc> Constructed = [];
    public static readonly bool NoExactThis = Environment.GetEnvironmentVariable("IL2WASM_NO_EXACT_THIS") == "1";
    readonly Dictionary<TypeDesc, TypeDesc?> _thisTypes = new();

    /// <summary>The one constructed type an instance method of a class can run on (a subtype of its type: every
    /// object is of a constructed type), or null: none or several, a value type's method (its this is an address), an
    /// interface's, a type Unsafe.As reinterprets, or a generic type's canonical form.</summary>
    public TypeDesc? ThisType(MethodDesc m)
    {
        if (NoExactThis || m.OwningType is not MetadataType owner || owner.IsValueType || owner.IsInterface || owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return null;
        // (the bases of value types, strings, arrays and delegates: their objects are boxes and the runtime's own
        // allocations, which the constructed classes do not list)
        if (owner.GetNamespace() == "System" && owner.GetName() is "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "Array" or "String") return null;
        if (_thisTypes.TryGetValue(owner, out var t)) return t;
        TypeDesc? one = null;
        int n = 0;
        if (!Aliased.Contains(owner))
            foreach (var c in Constructed)
                if (c is MetadataType { IsValueType: false } mc && !c.IsArray && Derives(mc, owner)) { one = c; if (++n > 1) break; }
        // (an array, a string or a delegate is made without new: only a class some new made is known)
        t = n == 1 && one is MetadataType { IsDelegate: false } && !one.IsString && !Aliased.Contains(one) ? one : null;
        _thisTypes[owner] = t;
        return t;
    }

    static bool Derives(TypeDesc t, TypeDesc owner)
    {
        for (TypeDesc? b = t; b != null; b = b.BaseType) if (b == owner) return true;
        return false;
    }

    /// <summary>The value of a method's argument at every call, or Bottom.</summary>
    public Val Arg(MethodDesc m, int i)
    {
        var v = ArgCore(m, i);
        Log?.Add(('a', m, i, v.ToString()));
        return v;
    }

    Val ArgCore(MethodDesc m, int i)
    {
        // (an instance method's this: an object of a type the round before constructed, a subtype of the method's own;
        // when there is one such type, it is that type exactly, however the method is called)
        if (i == 0 && !m.Signature.IsStatic && ThisType(m) is { } exact)
        {
            // (never null: an instance method is called on an object; and never less than the calls' own meet, which
            // could be null-or-this-type, so the fact only narrows from one round to the next)
            return Val.Exact(exact);
        }
        if (NoConstantArgs || Indirect.Contains(m) || !Args.TryGetValue(m, out var a) || i >= a.Length) return Val.Bottom;
        // (IL2WASM_IL_ARGS_ONLY=text, a debugging aid: argument facts only for the methods whose name contains it)
        if (s_argsOnly != null && !m.ToString()!.Contains(s_argsOnly)) return Val.Bottom;
        // (Top: the method was not called last round, so it is not called now: nothing is known)
        return a[i].State == Val.S.Top ? Val.Bottom : a[i];
    }

    /// <summary>A method's value at every return (IL2WASM_NO_RETURN_VALUES=1: none), or Bottom.</summary>
    public Val Return(MethodDesc m)
    {
        var v = ReturnCore(m);
        Log?.Add(('r', m, 0, v.ToString()));
        return v;
    }

    /// <summary>A slot's implementations over the round's constructed types (null: the slot was not reached).</summary>
    public MethodDesc[]? Impls(MethodDesc slot)
    {
        var v = ImplsCore(slot);
        Log?.Add(('i', slot, 0, ImplsTextOf(slot)));
        return v;
    }

    MethodDesc[]? ImplsCore(MethodDesc slot) => Implementations.TryGetValue(slot, out var i) ? i : null;

    Val ReturnCore(MethodDesc m) =>
        !NoReturnValues && Returns.TryGetValue(m, out var v) && v.State is Val.S.Const or Val.S.NonNull or Val.S.Typed or Val.S.Range ? v : Val.Bottom;

    /// <summary>Each class instance field's stored values met (a field whose address was taken: Bottom).</summary>
    public Dictionary<FieldDesc, Val> Fields = new();
    /// <summary>A static's value after its type's static constructor ran at compile time (Lower/Preinit), or null.</summary>
    public Func<FieldDesc, Val?>? PreinitValue;
    /// <summary>The constructed types and all their bases.</summary>
    public HashSet<TypeDesc> ConstructedClasses = [];
    /// <summary>The types Unsafe.As reinterprets to or from.</summary>
    public HashSet<TypeDesc> Aliased = [];
    public static readonly bool NoFieldValues = Environment.GetEnvironmentVariable("IL2WASM_NO_FIELD_VALUES") == "1";

    /// <summary>A class instance field's value: its default (every object starts zeroed) met with every store
    /// reached; Bottom for a field of a value type, a delegate, a string or an array (their storage is written by more
    /// than stfld), and for a field whose type is not an integer or a reference.</summary>
    public Val Field(FieldDesc f)
    {
        var v = FieldCore(f);
        Log?.Add(('f', f, 0, v.ToString()));
        return v;
    }

    Val FieldCore(FieldDesc f)
    {
        if (NoFieldValues || f.IsStatic || !FieldTracked(f)) return Val.Bottom;
        // (only a field of a class some made object is: a class no object is made of is only ever a view of other
        // objects, Unsafe.As<RawArrayData>(array), whose memory stfld never wrote; nor of a class Unsafe.As names)
        if (!ConstructedClasses.Contains(f.OwningType) || Aliased.Contains(f.OwningType)) return Val.Bottom;
        var k = Il2Wasm.IL.Ir.Kinds.Of(f.FieldType);
        var d = k == Il2Wasm.IL.Ir.VK.Ref ? Val.Null : k is Il2Wasm.IL.Ir.VK.I32 or Il2Wasm.IL.Ir.VK.I64 or Il2Wasm.IL.Ir.VK.Ptr ? Val.Of(0) : Val.Bottom;
        if (d.State == Val.S.Bottom) return d;
        return Fields.TryGetValue(f, out var v) ? Val.Meet(d, v) : d;
    }

    public static bool FieldTracked(FieldDesc f) => f.OwningType is MetadataType { IsValueType: false, IsDelegate: false, IsString: false } ot && !ot.IsArray
        && !ot.GetNamespace().StartsWith("Il2Wasm.Runtime", StringComparison.Ordinal) && f.FieldType.Category is not TypeFlags.Single and not TypeFlags.Double;

    static readonly string? s_argsOnly = Environment.GetEnvironmentVariable("IL2WASM_IL_ARGS_ONLY") is { Length: > 0 } ao ? ao : null;

    public static readonly bool NoReturnValues = Environment.GetEnvironmentVariable("IL2WASM_NO_RETURN_VALUES") == "1";

    /// <summary>The methods the round reached (each one lowered, or inlined into one that was): a method of this round
    /// is a subset of it, so a method not in it is not reached by any later round. Idioms (Lower/ConsoleIdiom.cs) read it.</summary>
    public HashSet<MethodDesc> ReachedMethods = [];

    /// <summary>The types the round constructed that are of a class or derive from it (itself included), in a fixed order.</summary>
    public TypeDesc[] ConstructedOf(TypeDesc b)
    {
        var v = ConstructedCore(b);
        Log?.Add(('c', b, 0, string.Join(";", v.Select(t => t.ToString()))));
        return v;
    }

    TypeDesc[] ConstructedCore(TypeDesc b) => Constructed.Where(t => !t.IsArray && Derives(t, b)).OrderBy(t => t.ToString(), StringComparer.Ordinal).ToArray();

    /// <summary>Whether the round reached a method (by any way: a call, a dispatch, a function pointer, reflection).</summary>
    public bool Reached(MethodDesc m)
    {
        bool v = ReachedCore(m);
        Log?.Add(('x', m, 0, v ? "1" : "0"));
        return v;
    }

    bool ReachedCore(MethodDesc m) => ReachedMethods.Contains(m);

    public bool Written(FieldDesc f)
    {
        bool v = WrittenCore(f);
        Log?.Add(('w', f, 0, v ? "1" : "0"));
        return v;
    }

    bool WrittenCore(FieldDesc f) => NoUnwrittenStatics || WrittenStatics.Contains(f.GetTypicalFieldDefinition()) || WrittenStatics.Contains(f);
}
