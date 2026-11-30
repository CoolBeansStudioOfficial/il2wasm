#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Reach;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.IL.Stubs;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

/// <summary>The member reflection records (SPEC 6.6; the runtime reads them in Boundary/Meta.cs and RuntimeType's
/// GetFields_internal, GetMethodsByName, GetPropertiesByName, GetConstructors_internal). A type's record lists the
/// members the program's reflection can reach: those of the type and of its bases a query asks for (the queries the
/// type flow resolves: Reach/TypeFlow.cs, the Type objects the code names or can pass to a call that asks, with the
/// names and binding flags it gives), in metadata order, each with its attributes (those an attribute query can ask
/// for) and a thunk: (target, args: object[]) -> the result boxed. A query whose Type cannot be followed warns, and
/// keeps the members of the user types the program constructs (the constructors of every type it constructs).
/// IL2WASM_NO_MEMBER_RECORDS=1: none. Entries (Meta.cs): field 8 words, constructor 10, method 13, property 9.</summary>
public sealed partial class IlCompiler
{
    const int MethodEntryWords = 13, FieldEntryWords = 8, CtorEntryWords = 10, PropEntryWords = 9;

    /// <summary>A method a type's record lists: its name, its parameters, and its invoke thunk (0: none).</summary>
    sealed record MethodRecord(MethodDesc Method, string Name, ParamInfo Params, TypeDesc Ret, WasmFunction? Thunk, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed record FieldRecord(FieldDesc Field, WasmFunction? Thunk, int Flags, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed record CtorRecord(MethodDesc Ctor, ParamInfo Params, WasmFunction? Thunk, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed record PropRecord(string Name, TypeDesc Type, int Flags, MethodDesc? Get, MethodDesc? Set, TypeDesc Declaring, int Token, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed class TypeMembers
    {
        public readonly List<FieldRecord> Fields = [];
        public readonly List<PropRecord> Props = [];
        public readonly List<MethodRecord> Methods = [];
        public readonly List<CtorRecord> Ctors = [];
        public bool Any => Fields.Count + Props.Count + Methods.Count + Ctors.Count > 0;
    }

    /// <summary>A method's parameters as a record lists them: the names, the types' words (by-ref, out and in bits: Meta.ByRef,
    /// ParamOut, ParamIn), the default values.</summary>
    sealed record ParamInfo(string[] Names, TypeDesc[] Types, int[] Bits, (int Kind, long Value, string? Text)[] Defaults);

    readonly Dictionary<TypeDesc, TypeMembers> _typeMembers = new();
    readonly Dictionary<TypeDesc, string> _typeMembersKey = new();
    readonly Dictionary<MethodDesc, WasmFunction> _methodThunks = new();
    readonly Dictionary<FieldDesc, WasmFunction?> _fieldThunks = new();
    readonly Dictionary<MethodDesc, WasmFunction?> _ctorThunks = new();
    readonly HashSet<string> _flowWarned = [];
    List<MemberQuery>? _memberQueries;
    List<MemberQuery>? _carriedQueries;
    List<TypeDesc>? _carriedNamed;
    List<TypeDesc>? _madeTypes, _carriedMadeTypes;
    List<MethodDesc>? _madeMethods, _carriedMadeMethods;
    /// <summary>The next round's start: this round's queries and named types (SeedNext).</summary>
    void CarryQueries(IlCompiler next)
    {
        next._carriedQueries = _memberQueries;
        next._carriedNamed = [.. Facts.NamedTypes, .. _carriedNamed ?? []];
        next._carriedMadeTypes = _madeTypes;
        next._carriedMadeMethods = _madeMethods;
    }
    static readonly bool s_noMemberRecords = Environment.GetEnvironmentVariable("IL2WASM_NO_MEMBER_RECORDS") == "1";
    static readonly bool s_traceMembers = Environment.GetEnvironmentVariable("IL2WASM_MEMBERS_TRACE") == "1";

    // BindingFlags' bits the queries carry
    const int MetaByRef = 0x40000000, MetaParamOut = 0x20000000, MetaParamIn = 0x10000000;
    const int QIgnoreCase = 1, QInstance = 4, QStatic = 8, QPublic = 16, QNonPublic = 32;

    /// <summary>The assemblies and types whose metadata is kept whole (SPEC 6.6: the project setting Il2WasmKeepMetadata, or
    /// --keep-metadata): an assembly's simple name keeps every type of it, a type's full name (with '+' for a nested one) that
    /// type. Every member of a kept type has a record, with its attributes, as if the program asked for them all.</summary>
    public List<string> KeepMetadata { get; } = [];
    List<TypeDesc>? _keptList;
    HashSet<TypeDesc>? _keptSet;

    List<TypeDesc> KeptTypes()
    {
        if (_keptList != null) return _keptList;
        _keptList = [];
        _keptSet = [];
        if (s_traceMembers) Console.Error.WriteLine($"kept: {KeepMetadata.Count} settings, round {_round}");
        if (KeepMetadata.Count == 0) return _keptList;
        var wanted = new HashSet<string>(KeepMetadata, StringComparer.Ordinal);
        foreach (var m in _ctx.Modules.OrderBy(x => x.Assembly.GetName().Name, StringComparer.Ordinal))
        {
            if (m is not EcmaModule em) continue;
            bool whole = wanted.Contains(em.Assembly.GetName().Name ?? "");
            foreach (var t in em.GetAllTypes())
            {
                if (t.IsGenericDefinition || t.Name.IsEmpty || t.GetName() == "<Module>") continue;
                if (!whole && !wanted.Contains(FullNameOf(t))) continue;
                if (_keptSet.Add(t)) _keptList.Add(t);
            }
        }
        foreach (var k in KeepMetadata)
            if (!_keptList.Any(t => FullNameOf((MetadataType)t) == k) && !_ctx.Modules.Any(m => m.Assembly.GetName().Name == k))
                Warnings.Add($"keep-metadata: no assembly or type named {k}");
        return _keptList;
    }

    static string FullNameOf(MetadataType t)
    {
        string name = t.GetName();
        if (t.ContainingType is MetadataType outer) return FullNameOf(outer) + "+" + name;
        var ns = t.GetNamespace();
        return ns.Length == 0 ? name : ns + "." + name;
    }

    /// <summary>Whether a type's metadata is kept whole by the project's setting.</summary>
    bool KeptWhole(TypeDesc t) { KeptTypes(); return _keptSet!.Contains(t); }
    bool _attrAll;

    /// <summary>The queries the program's reflection can make, from the type flow (Facts.Flow), as of now.</summary>
    List<MemberQuery> ResolveMemberQueries()
    {
        var ctx = _ctx;
        Facts.Flow.MakeType = (d, a) => d is MetadataType md && md.Instantiation.Length == a.Length && md.IsGenericDefinition && md.GetTypeDefinition() == md
            ? md.Context.GetInstantiatedType(md, new Instantiation(a)) is var t && t.CheckConstraints() ? t : null : null;
        Facts.Flow.MakeMethod = (d, a) => d.IsGenericMethodDefinition && d.Instantiation.Length == a.Length
            ? d.Context.GetInstantiatedMethod(d, new Instantiation(a)) is var m && m.CheckConstraints() ? m : null : null;
        Facts.Flow.GenericMethods = (t, name, scope) => GenericMethodsOf(t, name, scope);
        var qs = Facts.Flow.Resolve(m => Facts.IsIndirect(m), FlowSolver.Annotation, Derived, w => { if (_flowWarned.Add(w)) Warnings.Add("reflection: " + w); });
        // (a generic parameter annotated for reflection: what it is instantiated with keeps what it says)
        var seen = new HashSet<MemberQuery>(qs);
        void Add(MemberQuery q) { if (seen.Add(q)) qs.Add(q); }
        // (what the round before asked for: a round never asks for less, so the thunks the last round makes are the ones the
        // rounds before seeded, and none is imported late)
        if (_carriedQueries != null) foreach (var q in _carriedQueries) Add(q);
        foreach (var t in _types.ToList())
            if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } gt && !gt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && gt.GetTypeDefinition() is EcmaType et)
                Annotated(et.Module, et.MetadataReader.GetTypeDefinition(et.Handle).GetGenericParameters(), gt.Instantiation, Add);
        foreach (var m in _functions.Keys.ToList())
            if (m.HasInstantiation && !m.IsGenericMethodDefinition && m.GetMethodDefinition() is EcmaMethod em && Enumerable.Range(0, m.Instantiation.Length).All(i => !m.Instantiation[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)))
                Annotated(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetGenericParameters(), m.Instantiation, Add);
        return qs;
    }

    static IEnumerable<MethodDesc> GenericMethodsOf(TypeDesc t, string? name, int scope)
    {
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) yield break;
        for (TypeDesc? b = t; b != null; b = b.BaseType)
            foreach (var m in b.GetMethods())
            {
                if (!m.IsGenericMethodDefinition) continue;
                if (name != null && !string.Equals(m.GetName(), name, (scope & QIgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
                if (((m.Signature.IsStatic ? QStatic : QInstance) & scope) == 0 || ((IsPublic(m) ? QPublic : QNonPublic) & scope) == 0) continue;
                yield return m;
            }
    }

    static void Annotated(EcmaModule module, GenericParameterHandleCollection parameters, Instantiation args, Action<MemberQuery> add)
    {
        var md = module.MetadataReader;
        foreach (var gh in parameters)
        {
            var gp = md.GetGenericParameter(gh);
            if (gp.Index >= args.Length) continue;
            int mask = FlowSolver.MaskOf(module, gp.GetCustomAttributes());
            if (mask != 0 && !args[gp.Index].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) FlowSolver.DamQueries(args[gp.Index], mask, add);
        }
    }

    /// <summary>The types an object of a static type can be: the types the program constructs that are it or derive from it.</summary>
    IEnumerable<TypeDesc> Derived(TypeDesc st)
    {
        foreach (var t in _constructedOrder.ToList())
            if (t == st || t is not ParameterizedType && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && st is not ParameterizedType && t.CanCastTo(st)) yield return t;
    }

    /// <summary>The member records the program's reflection can reach, for each type; true when anything new was made. A
    /// type's record is made again when its queries change.</summary>
    bool RequestMemberRecords()
    {
        // (a type Type.GetType("name") finds is a Type object the program gets, as typeof's are)
        bool made = false;
        foreach (var nt in Facts.NamedTypes.Concat(_carriedNamed ?? [])) if (!_typeOfs.Contains(nt)) { Reflectable(nt); NoteTypeOf(nt); made = true; }
        bool hasMeta = _typeTables.ContainsKey("meta");
        if (s_noMemberRecords || ProgramFacts.Off || !hasMeta && _instances == null) return made;
        var queries = ResolveMemberQueries();
        // (MakeGenericType and MakeGenericMethod over what the flow follows: the instances exist and can be found by their Type objects)
        _extraMethods.Clear();
        var open = OpenGenericInstances();
        foreach (var gt in Facts.Flow.MadeTypes.Concat(_carriedMadeTypes ?? []).Concat(open).Distinct().ToList())
            if (!_typeOfs.Contains(gt)) { Reflectable(gt); NoteTypeOf(gt); made = true; }
        _madeTypes = Facts.Flow.MadeTypes.Concat(_carriedMadeTypes ?? []).Concat(open).Distinct().ToList();
        _madeMethods = Facts.Flow.MadeMethods.Concat(_carriedMadeMethods ?? []).Distinct().ToList();
        if (!hasMeta) return made;
        foreach (var mm in _madeMethods)
        {
            if (mm.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) continue;
            queries.Add(new MemberQuery(mm.OwningType, QKind.Method, mm.GetName(), (mm.Signature.IsStatic ? QStatic : QInstance) | (IsPublic(mm) ? QPublic : QNonPublic)));
            AddExtra(mm);
        }
        // (Delegate.Method: the methods of the delegates the program makes, DelegateMethods.cs)
        DelegateMethodQueries(queries);
        // (ldtoken of a field, method or constructor: the handle is the record entry, DelegateMethods.cs)
        TokenQueries(queries);
        // (the project's setting: all the members of the types it keeps, which can then be found by name, made by Activator, ...)
        foreach (var kt in KeptTypes()) { Reflectable(kt); NoteTypeOf(kt); queries.Add(new MemberQuery(kt, QKind.Member, null, QInstance | QStatic | QPublic | QNonPublic)); }
        // (the data of the attributes the program reads (Lower/AttributeData.cs): the attribute types' constructors and named members, which
        // CustomAttributeData.Constructor and NamedArguments find by name)
        if (_attributeData != null)
            foreach (var (af, (actor, _)) in _attributeValues)
                if (_attributeDataIds.Contains(af) && actor.OwningType is MetadataType amt && !amt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
                { Reflectable(amt); NoteTypeOf(amt); queries.Add(new MemberQuery(amt, QKind.Member, null, QInstance | QPublic | QNonPublic)); }
        if (queries.Count == 0) return made;
        _ = 0;
        if (s_traceMembers && (_memberQueries == null || _memberQueries.Count != queries.Count))
            foreach (var q in queries.Skip(_memberQueries?.Count ?? 0)) Console.Error.WriteLine($"query: {(q.Target?.ToString() ?? "(any)")} {q.Kind} {q.Name ?? "*"} scope {q.Scope}");
        _memberQueries = queries;
        bool any;
        // (the types a query that names none can reach: those the program constructs or names)
        // (a type a query reaches through a base type or a name is a Type object the program can get)
        foreach (var q in queries) if (q.Target is MetadataType qt && q.Kind != QKind.Array && !qt.IsGenericDefinition && !qt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !_typeIds.ContainsKey(qt)) { Reflectable(qt); NoteTypeOf(qt); made = true; }
        var candidates = new List<TypeDesc>(_types);
        var anyTarget = new HashSet<TypeDesc>(_constructedOrder.Concat(Facts.TypeObjects).Concat(open));
        // (queries that make the array type of an enum, Enum.GetValues: not members; an unknown Type is any enum the program names)
        foreach (var aq in queries.Where(q => q.Kind == QKind.Array).ToList())
        {
            foreach (var et in aq.Target != null ? [aq.Target] : anyTarget.Where(x => x.IsEnum).ToList())
            {
                if (!et.IsEnum || et.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) continue;
                var at = et.MakeArrayType();
                if (!_constructed.Contains(at)) { Constructed(at); Reflectable(at); made = true; }
            }
        }
        queries = queries.Where(q => q.Kind != QKind.Array).ToList();
        any = made;
        foreach (var t in candidates)
        {
            if (t is not MetadataType mt || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || t.IsCanonicalSubtype(CanonicalFormKind.Any)
                || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) continue;
            var clauses = new SortedSet<string>(StringComparer.Ordinal);
            var list = new List<MemberQuery>();
            foreach (var q in queries)
            {
                if (q.Target != null ? q.Target != t : !anyTarget.Contains(t) || !UnknownReaches(mt, q)) continue;
                if (clauses.Add($"{(int)q.Kind}:{q.Name}:{q.Scope}:{q.Arity}")) list.Add(q);
            }
            if (list.Count == 0) continue;
            string key = string.Join("|", clauses);
            if (_extraMethods.TryGetValue(t, out var extra)) key += "|x:" + string.Join(",", extra.Select(x => x.ToString()));
            if (_typeMembersKey.TryGetValue(t, out var old) && old == key) continue;
            _typeMembersKey[t] = key;
            var members = MembersOf(t, list);
            // (nested types: the table of a type lists those a query can find; they get names and Type objects)
            if (NestedOf(t, list) is { Count: > 0 } nested) { _nested[t] = nested; any = true; } else _nested.Remove(t);
            if (!members.Any) { _typeMembers.Remove(t); continue; }
            _typeMembers[t] = members;
            Reflectable(t);
            any = true;
            if (s_traceMembers) Console.Error.WriteLine($"members of {t}: {members.Fields.Count} fields, {members.Props.Count} properties, {members.Methods.Count} methods, {members.Ctors.Count} constructors");
        }
        return any;
    }

    readonly Dictionary<TypeDesc, List<TypeDesc>> _nested = new();

    /// <summary>The nested types of a type (not generic ones) a query can find, in declaration order, made reflectable.</summary>
    List<TypeDesc> NestedOf(TypeDesc t, List<MemberQuery> qs)
    {
        var r = new List<TypeDesc>();
        if (t is not MetadataType mt || t.IsGenericDefinition) return r;
        foreach (var nt in mt.GetNestedTypes())
        {
            if (nt.IsGenericDefinition || nt.HasInstantiation || nt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) continue;
            bool isPublic = nt.GetTypeDefinition() is EcmaType et && (et.Attributes & System.Reflection.TypeAttributes.VisibilityMask) == System.Reflection.TypeAttributes.NestedPublic;
            foreach (var q in qs)
            {
                if (q.Kind is not (QKind.Nested or QKind.Member)) continue;
                if (((isPublic ? QPublic : QNonPublic) & q.Scope) == 0) continue;
                if (q.Name != null && !string.Equals(q.Name, nt.GetName(), (q.Scope & QIgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
                r.Add(nt); Reflectable(nt); NoteTypeOf(nt);
                break;
            }
        }
        return r;
    }

    static bool IsFrameworkModule(MetadataType t)
    {
        if (t.Module == t.Context.SystemModule) return true;
        var n = (t.Module as EcmaModule)?.Assembly.GetName().Name ?? "";
        return n.StartsWith("System.", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal) || n is "netstandard" or "mscorlib" or "System";
    }

    /// <summary>Whether a query whose Type is not known reaches a type: a named member of any type the program
    /// constructs; the constructors of every one; the members of the program's and its packages' own types, not the
    /// framework's.</summary>
    static bool UnknownReaches(MetadataType t, MemberQuery q) => q.Name != null || q.Kind == QKind.Ctor || !IsFrameworkModule(t);

    // ------------------------------------------------------------------------------------------------ what a type keeps

    static bool Wanted(List<MemberQuery> qs, QKind kind, string name, bool isStatic, bool isPublic, int paramCount = -1)
    {
        foreach (var q in qs)
        {
            if (q.Kind != kind && q.Kind != QKind.Member) continue;
            if (q.Arity >= 0 && paramCount >= 0 && q.Arity != paramCount) continue;
            if (((isStatic ? QStatic : QInstance) & q.Scope) == 0 || ((isPublic ? QPublic : QNonPublic) & q.Scope) == 0) continue;
            if (q.Name != null && !string.Equals(q.Name, name, (q.Scope & QIgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            return true;
        }
        return false;
    }

    static bool IsPublicAccess(System.Reflection.MethodAttributes a) => (a & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public;
    static bool IsPrivateAccess(System.Reflection.MethodAttributes a) => (a & System.Reflection.MethodAttributes.MemberAccessMask) is System.Reflection.MethodAttributes.Private or 0;

    TypeMembers MembersOf(TypeDesc t, List<MemberQuery> qs)
    {
        var r = new TypeMembers();
        _attrAll = KeptWhole(t);
        // (a virtual member a derived one overrides is not listed again: its slot is taken; a hiding non-virtual one is)
        var overriddenMethods = new HashSet<string>(StringComparer.Ordinal);
        var seenProps = new HashSet<string>(StringComparer.Ordinal);
        var propMethods = new List<MethodDesc>();
        for (TypeDesc? b = t; b != null; b = b.BaseType)
        {
            if (b.IsGenericDefinition || b.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || b is not MetadataType) continue;
            bool inherited = b != t;
            // fields: the instance ones, then the statics, then the literals, each in metadata order (CoreCLR's FieldDescs)
            var declared = new List<FieldRecord>();
            foreach (var f in b.GetFields())
            {
                if (f.GetTypicalFieldDefinition() is not EcmaField ef) continue;
                var fa = ef.Attributes;
                bool isPublic = (fa & System.Reflection.FieldAttributes.FieldAccessMask) == System.Reflection.FieldAttributes.Public;
                if (inherited && (fa & System.Reflection.FieldAttributes.FieldAccessMask) is System.Reflection.FieldAttributes.Private or 0) continue;
                if (!Wanted(qs, QKind.Field, f.GetName(), f.IsStatic, isPublic)) continue;
                declared.Add(MakeField(f, ef));
            }
            r.Fields.AddRange(declared.Where(x => !x.Field.IsStatic));
            r.Fields.AddRange(declared.Where(x => x.Field.IsStatic && !x.Field.IsLiteral));
            r.Fields.AddRange(declared.Where(x => x.Field.IsLiteral));
            // properties (their accessors are methods of the record: the runtime finds them by name)
            var declaredProps = new List<string>();
            if (b.GetTypeDefinition() is EcmaType et)
            {
                var md = et.MetadataReader;
                foreach (var ph in md.GetTypeDefinition(et.Handle).GetProperties())
                {
                    var pd = md.GetPropertyDefinition(ph);
                    var acc = pd.GetAccessors();
                    MethodDesc? get = acc.Getter.IsNil ? null : AccessorOf(b, acc.Getter), set = acc.Setter.IsNil ? null : AccessorOf(b, acc.Setter);
                    if (get == null && set == null) continue;
                    var any = get ?? set!;
                    bool isStatic = any.Signature.IsStatic;
                    bool isPublic = get != null && IsPublic(get) || set != null && IsPublic(set);
                    if (inherited && !isPublic && (get == null || IsPrivateAccess(((EcmaMethod)get.GetTypicalMethodDefinition()).Attributes)) && (set == null || IsPrivateAccess(((EcmaMethod)set.GetTypicalMethodDefinition()).Attributes))) continue;
                    string name = md.GetString(pd.Name);
                    int indexCount = get != null ? get.Signature.Length : set!.Signature.Length - 1;
                    var indexTypes = get != null ? Enumerable.Range(0, indexCount).Select(i => get.Signature[i].ToString()) : Enumerable.Range(0, indexCount).Select(i => set!.Signature[i].ToString());
                    string pkey = name + "(" + string.Join(",", indexTypes) + ")";
                    bool virt = get != null && get.IsVirtual || set != null && set.IsVirtual;
                    if (inherited && virt && seenProps.Contains(pkey)) continue;
                    if (!Wanted(qs, QKind.Property, name, isStatic, isPublic)) continue;
                    declaredProps.Add(pkey);
                    var ptype = get != null ? get.Signature.ReturnType : set!.Signature[set.Signature.Length - 1];
                    int pflags = (isStatic ? 1 : 0) | AccessBits((EcmaMethod)(get ?? set!).GetTypicalMethodDefinition()) | (get != null && IsPublic(get) ? 256 : 0) | (set != null && IsPublic(set) ? 512 : 0);
                    Reflectable(ptype); Reflectable(b);
                    r.Props.Add(new PropRecord(name, ptype, pflags, get, set, b, MetadataTokens.GetToken(ph), MemberAttributes((EcmaModule)et.Module, pd.GetCustomAttributes())));
                    if (get != null) propMethods.Add(get);
                    if (set != null) propMethods.Add(set);
                }
                // events: their accessors
                foreach (var eh in md.GetTypeDefinition(et.Handle).GetEvents())
                {
                    var ed = md.GetEventDefinition(eh);
                    var acc = ed.GetAccessors();
                    MethodDesc? add = acc.Adder.IsNil ? null : AccessorOf(b, acc.Adder), rem = acc.Remover.IsNil ? null : AccessorOf(b, acc.Remover);
                    var any = add ?? rem;
                    if (any == null) continue;
                    if (!Wanted(qs, QKind.Event, md.GetString(ed.Name), any.Signature.IsStatic, IsPublic(any))) continue;
                    if (add != null) propMethods.Add(add);
                    if (rem != null) propMethods.Add(rem);
                }
            }
            foreach (var k in declaredProps) seenProps.Add(k);
            // methods and constructors
            var declaredVirtual = new List<string>();
            foreach (var m in b.GetMethods())
            {
                if (m.HasInstantiation && !m.IsGenericMethodDefinition || m.IsStaticConstructor || m.IsPInvoke || m.OwningType.IsDelegate && !m.IsConstructor && m.GetName() != "Invoke") continue;
                if (m.GetTypicalMethodDefinition() is not EcmaMethod em) continue;
                bool isPublic = IsPublic(m);
                if (m.IsConstructor)
                {
                    if (inherited || b.IsGenericDefinition) continue;
                    if (!Wanted(qs, QKind.Ctor, ".ctor", false, isPublic, m.Signature.Length)) continue;
                    r.Ctors.Add(MakeCtor(m, em));
                    continue;
                }
                if (inherited && IsPrivateAccess(em.Attributes)) continue;
                string sigKey = m.GetName() + "(" + string.Join(",", Enumerable.Range(0, m.Signature.Length).Select(i => m.Signature[i].ToString())) + ")";
                // (an override takes its slot from the base's method: declared in the derived type, virtual and not a new slot)
                if (m.IsVirtual && !m.IsNewSlot) declaredVirtual.Add(sigKey);
                if (inherited && m.IsVirtual && overriddenMethods.Contains(sigKey)) continue;
                bool wanted = Wanted(qs, QKind.Method, m.GetName(), m.Signature.IsStatic, isPublic) || propMethods.Contains(m);
                if (!wanted) continue;
                if (!Listable(m)) continue;
                r.Methods.Add(MakeMethod(m, em));
            }
            foreach (var k in declaredVirtual) overriddenMethods.Add(k);
        }
        // (the generic method instances the program's delegates are over: not found by the scan)
        if (_extraMethods.TryGetValue(t, out var extras))
            foreach (var xm in extras)
                {
                var xdef = xm.GetMethodDefinition();
                if (xdef != xm && xdef.GetTypicalMethodDefinition() is EcmaMethod dem && Listable(xdef) && !r.Methods.Any(x => x.Method == xdef)) r.Methods.Add(MakeMethod(xdef, dem));
                if (xm.GetTypicalMethodDefinition() is EcmaMethod xem && Listable(xm) && !r.Methods.Any(x => x.Method == xm)) r.Methods.Add(MakeMethod(xm, xem));
            }
        // (a property whose accessors the method scan did not reach, from an inherited property: the accessors are added)
        foreach (var am in propMethods)
        {
            if (r.Methods.Any(x => x.Method == am) || am.GetTypicalMethodDefinition() is not EcmaMethod aem || !Listable(am)) continue;
            r.Methods.Add(MakeMethod(am, aem));
        }
        return r;
    }

    static MethodDesc? AccessorOf(TypeDesc owner, MethodDefinitionHandle h)
    {
        foreach (var m in owner.GetMethods()) if (m.GetTypicalMethodDefinition() is EcmaMethod em && em.Handle == h) return m;
        return null;
    }

    static int AccessBits(EcmaMethod em) => (em.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) switch
    {
        System.Reflection.MethodAttributes.Public => 2,
        System.Reflection.MethodAttributes.Private => 32,
        System.Reflection.MethodAttributes.Family => 64,
        System.Reflection.MethodAttributes.Assembly => 128,
        System.Reflection.MethodAttributes.FamANDAssem => 64 | 128,
        System.Reflection.MethodAttributes.FamORAssem => 64,
        _ => 0,
    };

    /// <summary>A method a record can list: its types have ids (no pointers: a by-ref parameter has its element's id with a bit).</summary>
    static bool Listable(MethodDesc m)
    {
        if (m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        // (a generic method definition names its own generic parameters: they are types with ids, as those of a generic type definition are)
        bool def = m.IsGenericMethodDefinition && !m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true);
        bool Ok(TypeDesc p)
        {
            if (p.IsByRef) p = ((ByRefType)p).ParameterType;
            return !(p.IsPointer || p.IsFunctionPointer || !def && p.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || p.IsByRef);
        }
        foreach (var p in m.Signature) if (!Ok(p)) return false;
        var rt = m.Signature.ReturnType;
        return rt.IsVoid || Ok(rt) && !rt.IsByRef;
    }

    // ------------------------------------------------------------------------------------------------ the entries

    FieldRecord MakeField(FieldDesc f, EcmaField ef)
    {
        Reflectable(f.FieldType); Reflectable(f.OwningType);
        if (!_fieldThunks.TryGetValue(f, out var thunk))
        {
            thunk = null;
            if (ReflectionThunk.CanAccess(f))
            {
                thunk = FunctionFor(ReflectionThunk.ForField(f));
                thunk.TableRoot = true;
            }
            _fieldThunks[f] = thunk;
        }
        var fa = ef.Attributes;
        int flags = (f.IsStatic ? 1 : 0) | (fa & System.Reflection.FieldAttributes.FieldAccessMask) switch
        {
            System.Reflection.FieldAttributes.Public => 2,
            System.Reflection.FieldAttributes.Private => 32,
            System.Reflection.FieldAttributes.Family => 64,
            System.Reflection.FieldAttributes.Assembly => 128,
            System.Reflection.FieldAttributes.FamANDAssem => 64 | 128,
            System.Reflection.FieldAttributes.FamORAssem => 64,
            _ => 0,
        };
        if ((fa & System.Reflection.FieldAttributes.InitOnly) != 0) flags |= 16;
        // (the field's attributes as the metadata has them, in the high half: Meta.FieldAttrs)
        flags |= ((int)fa & 0xFFFF) << 16;
        return new FieldRecord(f, thunk, flags, MemberAttributes(ef.Module, ef.MetadataReader.GetFieldDefinition(ef.Handle).GetCustomAttributes()));
    }

    MethodRecord MakeMethod(MethodDesc m, EcmaMethod em)
    {
        Reflectable(m.OwningType);
        var ret = OpenOf(m, m.Signature.ReturnType);
        Reflectable(ret.IsVoid ? m.OwningType : ret.IsByRef ? ((ByRefType)ret).ParameterType : ret);
        var pi = ParamInfoOf(m);
        foreach (var p in pi.Types) Reflectable(p);
        foreach (var a in m.Instantiation) Reflectable(a);
        if (m.IsGenericMethodDefinition) foreach (var gp in m.Instantiation) if (gp is GenericParameterDesc gpd) _gpMethod[gpd] = m;
        WasmFunction? thunk = null;
        if (RecordableSignature(m) && !(m.IsAbstract && m.Signature.IsStatic))
        {
            if (!_methodThunks.TryGetValue(m, out thunk)) { thunk = FunctionFor(ReflectionThunk.ForMethod(m)); thunk.TableRoot = true; _methodThunks[m] = thunk; }
        }
        return new MethodRecord(m, m.GetName(), pi, ret, thunk, MemberAttributes(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetCustomAttributes()));
    }

    CtorRecord MakeCtor(MethodDesc c, EcmaMethod em)
    {
        Reflectable(c.OwningType);
        var pi = ParamInfoOf(c);
        foreach (var p in pi.Types) Reflectable(p);
        WasmFunction? thunk = null;
        if (!c.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any) && Enumerable.Range(0, c.Signature.Length).All(i => Plain(c.Signature[i]) && !c.Signature[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
            && c.OwningType is MetadataType { IsAbstract: false, IsByRefLike: false } && !c.OwningType.IsDelegate)
        {
            if (!_ctorThunks.TryGetValue(c, out thunk))
            {
                thunk = FunctionFor(ReflectionThunk.ForCtor(c));
                thunk.TableRoot = true;
                _ctorThunks[c] = thunk;
            }
        }
        return new CtorRecord(c, pi, thunk, MemberAttributes(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetCustomAttributes()));
    }

    /// <summary>A type of a generic method definition signature with its own generic parameters (a signature variable names the
    /// parameter by index: the Instantiation of the definition holds the parameters themselves); other methods types as they are.</summary>
    static TypeDesc OpenOf(MethodDesc m, TypeDesc t)
        => m.IsGenericMethodDefinition && t.ContainsSignatureVariables() ? t.InstantiateSignature(m.OwningType.Instantiation, m.Instantiation) : t;

    /// <summary>The parameters of a method from its metadata: names, types (with the by-ref bits) and default values.</summary>
    static ParamInfo ParamInfoOf(MethodDesc m)
    {
        int n = m.Signature.Length;
        var names = new string[n];
        var bits = new int[n];
        var defaults = new (int, long, string?)[n];
        var types = new TypeDesc[n];
        Array.Fill(names, "");
        for (int i = 0; i < n; i++)
        {
            var p = OpenOf(m, m.Signature[i]);
            if (p.IsByRef) { bits[i] |= MetaByRef; p = ((ByRefType)p).ParameterType; }
            types[i] = p;
        }
        if (m.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            var md = em.MetadataReader;
            foreach (var ph in md.GetMethodDefinition(em.Handle).GetParameters())
            {
                var p = md.GetParameter(ph);
                if (p.SequenceNumber < 1 || p.SequenceNumber > n) continue;
                int i = p.SequenceNumber - 1;
                if (!p.Name.IsNil) names[i] = md.GetString(p.Name);
                if ((p.Attributes & System.Reflection.ParameterAttributes.Out) != 0 && (bits[i] & MetaByRef) != 0) bits[i] |= MetaParamOut;
                if ((p.Attributes & System.Reflection.ParameterAttributes.In) != 0 && (bits[i] & MetaByRef) != 0) bits[i] |= MetaParamIn;
                if ((p.Attributes & System.Reflection.ParameterAttributes.HasDefault) != 0 && !p.GetDefaultValue().IsNil)
                {
                    var k = md.GetConstant(p.GetDefaultValue());
                    var r = md.GetBlobReader(k.Value);
                    int kind; long v = 0; string? text = null;
                    switch (k.TypeCode)
                    {
                        case ConstantTypeCode.NullReference: kind = 1; break;
                        case ConstantTypeCode.Boolean: kind = 2; v = r.ReadBoolean() ? 1 : 0; break;
                        case ConstantTypeCode.Char: kind = 3; v = r.ReadChar(); break;
                        case ConstantTypeCode.SByte: kind = 4; v = r.ReadSByte(); break;
                        case ConstantTypeCode.Byte: kind = 5; v = r.ReadByte(); break;
                        case ConstantTypeCode.Int16: kind = 6; v = r.ReadInt16(); break;
                        case ConstantTypeCode.UInt16: kind = 7; v = r.ReadUInt16(); break;
                        case ConstantTypeCode.Int32: kind = 8; v = r.ReadInt32(); break;
                        case ConstantTypeCode.UInt32: kind = 9; v = r.ReadUInt32(); break;
                        case ConstantTypeCode.Int64: kind = 10; v = r.ReadInt64(); break;
                        case ConstantTypeCode.UInt64: kind = 11; v = unchecked((long)r.ReadUInt64()); break;
                        case ConstantTypeCode.Single: kind = 12; v = BitConverter.SingleToInt32Bits(r.ReadSingle()); break;
                        case ConstantTypeCode.Double: kind = 13; v = BitConverter.DoubleToInt64Bits(r.ReadDouble()); break;
                        case ConstantTypeCode.String: kind = 14; text = r.ReadUTF16(r.Length); break;
                        default: kind = 0; break;
                    }
                    if (kind != 0 && types[i].IsEnum) kind |= 0x100;
                    defaults[i] = (kind, v, text);
                }
            }
        }
        return new ParamInfo(names, types, bits, defaults);
    }

    /// <summary>The attributes of a member an attribute query can ask for, with their factories (the rule of a type's:
    /// the type of the attribute, or a base of it, is asked for).</summary>
    List<(TypeDesc Type, WasmFunction Factory)> MemberAttributes(EcmaModule m, CustomAttributeHandleCollection handles)
    {
        var list = new List<(TypeDesc, WasmFunction)>();
        if (handles.Count == 0) return list;
        var md = m.MetadataReader;
        bool anyType = NoFactsGathered() || Facts.AttributeQueryUnknownType || _attrAll;
        foreach (var h in handles)
        {
            var ca = md.GetCustomAttribute(h);
            if (m.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
            var at = ctor.OwningType;
            bool wanted = anyType;
            for (var b = at; b != null && !wanted && !b.IsObject; b = b.BaseType) if (Facts.AttributeQueryTypes.Contains(b)) wanted = true;
            if (!wanted) continue;
            var f = AttributeFactory(m, ca, ctor);
            if (f == null) continue;
            list.Add((at, f));
        }
        return list;
    }

    /// <summary>A method whose signature the thunk can call: no by-ref, pointer or ref-like parameter or result, no
    /// signature variables (the same as a delegate's Invoke: DelegateThunks.cs).</summary>
    static bool RecordableSignature(MethodDesc m)
    {
        if (m.IsGenericMethodDefinition || m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any) || m.Signature.ReturnType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return false;
        if (m.OwningType is DefType { IsByRefLike: true } && !m.Signature.IsStatic) return false;
        foreach (var p in m.Signature) if (!Plain(p is ByRefType br ? br.ParameterType : p) || p.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return false;
        return Plain(m.Signature.ReturnType) || m.Signature.ReturnType.IsVoid;
    }

    /// <summary>The flags a record entry carries (Meta.cs: FStatic 1, FPublic 2, FVirtual 4, FAbstract 8, FPrivate 32,
    /// FFamily 64, FAssembly 128, special name 1 &lt;&lt; 13, final 1 &lt;&lt; 14, new slot 1 &lt;&lt; 15).</summary>
    static int MethodFlagsOf(MethodDesc m)
    {
        int f = 0;
        if (m.Signature.IsStatic) f |= 1;
        if (m.IsVirtual) f |= 4;
        if (m.IsAbstract) f |= 8;
        if (m.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            f |= AccessBits(em);
            if ((em.Attributes & System.Reflection.MethodAttributes.SpecialName) != 0) f |= 1 << 13;
            if ((em.Attributes & System.Reflection.MethodAttributes.Final) != 0) f |= 1 << 14;
            if ((em.Attributes & System.Reflection.MethodAttributes.NewSlot) != 0) f |= 1 << 15;
            // (an event's accessors: GetEvents pairs them)
            if ((em.Attributes & System.Reflection.MethodAttributes.SpecialName) != 0 && m.GetName() is { } n && (n.StartsWith("add_", StringComparison.Ordinal) || n.StartsWith("remove_", StringComparison.Ordinal))
                && IsEventAccessor(em)) f |= 1 << 12;
        }
        if (m.IsFinal) f |= 1 << 14;
        if (m.IsNewSlot) f |= 1 << 15;
        return f;
    }

    static bool IsEventAccessor(EcmaMethod em)
    {
        var md = em.MetadataReader;
        var type = md.GetTypeDefinition(md.GetMethodDefinition(em.Handle).GetDeclaringType());
        foreach (var eh in type.GetEvents())
        {
            var acc = md.GetEventDefinition(eh).GetAccessors();
            if (acc.Adder == em.Handle || acc.Remover == em.Handle) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------ the tables

    /// <summary>The ints of a list, as a blob (null for an empty one).</summary>
    IAddress? IntList(IEnumerable<int> values)
    {
        var l = values.ToList();
        return l.Count == 0 ? null : DataBlob([.. l.SelectMany(BitConverter.GetBytes)], 4);
    }

    IAddress? AttrList(List<(TypeDesc Type, WasmFunction Factory)> attrs, Func<TypeDesc, int> final)
        => attrs.Count == 0 ? null : DataBlob([.. attrs.SelectMany(a => new[] { final(a.Type), Module.TableSlot(a.Factory) + 1 }).SelectMany(BitConverter.GetBytes)], 4);

    /// <summary>The parameters' type words, names and defaults of an entry (relocations at the words given).</summary>
    void ParamWords(ParamInfo pi, Func<TypeDesc, int> final, int at, int typesWord, int namesWord, List<(int, IAddress)> relocs)
    {
        int n = pi.Types.Length;
        if (n == 0) return;
        relocs.Add((at + typesWord * 4, DataBlob([.. Enumerable.Range(0, n).Select(i => final(pi.Types[i]) | pi.Bits[i]).SelectMany(BitConverter.GetBytes)], 4)));
        relocs.Add((at + namesWord * 4, DataBlob([.. Enumerable.Range(0, n).SelectMany(_ => BitConverter.GetBytes(0))], 4,
            Enumerable.Range(0, n).Select(i => (i * 4, (IAddress)StringLiteral(pi.Names[i]))).ToList())));
    }

    IAddress? DefaultsBlob(ParamInfo pi)
    {
        if (pi.Defaults.All(d => d.Kind == 0)) return null;
        var bytes = new List<byte>();
        var relocs = new List<(int, IAddress)>();
        foreach (var (kind, v, text) in pi.Defaults)
        {
            bytes.AddRange(BitConverter.GetBytes(kind));
            if (text != null) { relocs.Add((bytes.Count, StringLiteral(text))); bytes.AddRange(BitConverter.GetBytes(0)); }
            else bytes.AddRange(BitConverter.GetBytes((int)v));
            bytes.AddRange(BitConverter.GetBytes((int)(v >> 32)));
        }
        return DataBlob([.. bytes], 4, relocs);
    }

    TypeDesc? _recordFor;
    readonly Dictionary<GenericParameterDesc, MethodDesc> _gpMethod = new();

    /// <summary>A generic method instance's blob: [2, n, argument ids..., the definition's entry (0: not listed)] (RuntimeMethodInfo.GenericBlob).</summary>
    IAddress? GenericInstanceBlob(MethodDesc m, Func<TypeDesc, int> final, TypeMembers ms, Func<Blob> blob)
    {
        var args = m.Instantiation;
        var words = new List<int> { 2, args.Length };
        for (int i = 0; i < args.Length; i++) words.Add(final(args[i]));
        words.Add(0);
        var relocs = new List<(int, IAddress)>();
        int di = ms.Methods.FindIndex(x => x.Method == m.GetMethodDefinition());
        if (di >= 0) relocs.Add(((words.Count - 1) * 4, new LateAddr(() => blob().Address + 4 * MethodEntryWords * di)));
        return DataBlob([.. words.SelectMany(BitConverter.GetBytes)], 4, relocs);
    }

    /// <summary>A generic method definition blob: [1, n, the parameters ids..., count, the entries of its instances...].</summary>
    IAddress? GenericDefinitionBlob(MethodDesc m, Func<TypeDesc, int> final, TypeMembers ms, Func<Blob> blob)
    {
        var ps = m.Instantiation;
        var words = new List<int> { 1, ps.Length };
        for (int i = 0; i < ps.Length; i++) words.Add(final(ps[i]));
        var inst = new List<int>();
        for (int i = 0; i < ms.Methods.Count; i++) { var x = ms.Methods[i].Method; if (x.HasInstantiation && !x.IsGenericMethodDefinition && x.GetMethodDefinition() == m) inst.Add(i); }
        words.Add(inst.Count);
        var relocs = new List<(int, IAddress)>();
        foreach (var i in inst) { relocs.Add((words.Count * 4, new LateAddr(() => blob().Address + 4 * MethodEntryWords * i))); words.Add(0); }
        return DataBlob([.. words.SelectMany(BitConverter.GetBytes)], 4, relocs);
    }

    static int TokenOf(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em ? MetadataTokens.GetToken(em.Handle) : 0;

    /// <summary>The type's members as the record's words: (nfields, fields, nprops, props, nmethods, methods, nctors, ctors).</summary>
    void MemberTables(TypeMembers ms, Func<TypeDesc, int> final, int[] words, List<(int, IAddress)> relocs)
    {
        if (ms.Fields.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var fr in ms.Fields)
            {
                int at = bytes.Count;
                var w = new int[FieldEntryWords];
                w[1] = final(fr.Field.FieldType); w[2] = fr.Flags; w[3] = fr.Thunk != null ? Module.TableSlot(fr.Thunk) + 1 : 0;
                w[4] = final(fr.Field.OwningType); w[5] = fr.Attrs.Count;
                w[7] = fr.Field.GetTypicalFieldDefinition() is EcmaField ef ? MetadataTokens.GetToken(ef.Handle) : 0;
                rl.Add((at, StringLiteral(fr.Field.GetName())));
                if (AttrList(fr.Attrs, final) is { } al) rl.Add((at + 6 * 4, al));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[0] = ms.Fields.Count;
            var fieldsBlob = DataBlob([.. bytes], 4, rl);
            relocs.Add((1 * 4, fieldsBlob));
            for (int fi = 0; fi < ms.Fields.Count; fi++)
            {
                int idx = fi; var fb = fieldsBlob;
                if (ms.Fields[fi].Field.OwningType == _recordFor || !_fieldEntryOf.ContainsKey(ms.Fields[fi].Field)) _fieldEntryOf[ms.Fields[fi].Field] = () => fb.Address + 4 * FieldEntryWords * idx;
            }
        }
        Blob? methodsBlob = null;
        if (ms.Methods.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var r in ms.Methods)
            {
                int at = bytes.Count;
                var m = r.Method;
                var rt = r.Ret;
                var w = new int[MethodEntryWords];
                w[1] = rt.IsVoid ? -1 : final(rt.IsByRef ? ((ByRefType)rt).ParameterType : rt);
                w[2] = MethodFlagsOf(m);
                w[3] = r.Thunk != null ? Module.TableSlot(r.Thunk) + 1 : 0;
                w[4] = r.Params.Types.Length;
                w[7] = r.Attrs.Count;
                w[9] = final(m.OwningType);
                w[12] = TokenOf(m);
                rl.Add((at, StringLiteral(r.Name)));
                ParamWords(r.Params, final, at, 5, 6, rl);
                if (AttrList(r.Attrs, final) is { } al) rl.Add((at + 8 * 4, al));
                if (DefaultsBlob(r.Params) is { } db) rl.Add((at + 11 * 4, db));
                if (m.HasInstantiation && !m.IsGenericMethodDefinition && GenericInstanceBlob(m, final, ms, () => methodsBlob!) is { } gb) rl.Add((at + 10 * 4, gb));
                else if (m.IsGenericMethodDefinition && GenericDefinitionBlob(m, final, ms, () => methodsBlob!) is { } db2) rl.Add((at + 10 * 4, db2));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[4] = ms.Methods.Count;
            methodsBlob = DataBlob([.. bytes], 4, rl);
            for (int mi = 0; mi < ms.Methods.Count; mi++)
            {
                int idx = mi; var mb = methodsBlob;
                if (ms.Methods[mi].Method.OwningType == _recordFor || !_entryOf.ContainsKey(ms.Methods[mi].Method)) _entryOf[ms.Methods[mi].Method] = () => mb.Address + 4 * MethodEntryWords * idx;
            }
            relocs.Add((5 * 4, methodsBlob));
        }
        if (ms.Props.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var pr in ms.Props)
            {
                int at = bytes.Count;
                var w = new int[PropEntryWords];
                w[1] = final(pr.Type); w[2] = pr.Flags;
                // (the accessors: their entries in the methods)
                if (pr.Get != null && ms.Methods.FindIndex(x => x.Method == pr.Get) is var gi and >= 0) rl.Add((at + 3 * 4, new LateAddr(() => methodsBlob!.Address + 4 * MethodEntryWords * gi)));
                if (pr.Set != null && ms.Methods.FindIndex(x => x.Method == pr.Set) is var si and >= 0) rl.Add((at + 4 * 4, new LateAddr(() => methodsBlob!.Address + 4 * MethodEntryWords * si)));
                w[5] = final(pr.Declaring); w[6] = pr.Attrs.Count; w[8] = pr.Token;
                rl.Add((at, StringLiteral(pr.Name)));
                if (AttrList(pr.Attrs, final) is { } al) rl.Add((at + 7 * 4, al));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[2] = ms.Props.Count;
            relocs.Add((3 * 4, DataBlob([.. bytes], 4, rl)));
        }
        if (ms.Ctors.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var cr in ms.Ctors)
            {
                int at = bytes.Count;
                var w = new int[CtorEntryWords];
                w[0] = MethodFlagsOf(cr.Ctor); w[1] = cr.Thunk != null ? Module.TableSlot(cr.Thunk) + 1 : 0;
                w[2] = cr.Params.Types.Length; w[5] = cr.Attrs.Count; w[7] = final(cr.Ctor.OwningType); w[9] = TokenOf(cr.Ctor);
                ParamWords(cr.Params, final, at, 3, 4, rl);
                if (AttrList(cr.Attrs, final) is { } al) rl.Add((at + 6 * 4, al));
                if (DefaultsBlob(cr.Params) is { } db) rl.Add((at + 8 * 4, db));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[6] = ms.Ctors.Count;
            var ctorsBlob = DataBlob([.. bytes], 4, rl);
            relocs.Add((7 * 4, ctorsBlob));
            for (int ci = 0; ci < ms.Ctors.Count; ci++)
            {
                int idx = ci; var cb = ctorsBlob;
                if (!_ctorEntryOf.ContainsKey(ms.Ctors[ci].Ctor)) _ctorEntryOf[ms.Ctors[ci].Ctor] = () => cb.Address + 4 * CtorEntryWords * idx;
            }
        }
    }
}
