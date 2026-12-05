#nullable enable
using Il2Wasm.IL.Ir;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

/// <summary>The reflection records of assemblies (SPEC 6.6), read by the runtime's RuntimeAssembly and CustomAttribute
/// (TypeInfo.AssemblyNames, ManifestResources): each assembly's full name, its custom attributes the program can ask
/// for, and the manifest resources (a stock library's SR messages come from its .resources, as .NET reads them when
/// UseSystemResourceKeys is off).
/// <list type="bullet">
/// <item>The assemblies: the program's first, then every one loaded, by name. A type's assembly is its definition's
/// (an array's, its element's).</item>
/// <item>An assembly attribute is kept when the program can ask for it: its type, or a base of it, is a Type object some
/// code that can run names (typeof, ldtoken: GetCustomAttribute&lt;T&gt;; System.Attribute itself keeps them all). Each
/// kept one has a factory, a function in the table that makes it as its blob says (constructor arguments and named
/// fields and properties of primitive, enum, string and Type values); one whose blob holds anything else is not kept,
/// with a warning. GetCustomAttributes makes an array of the attribute's type, so those array types are made too.</item>
/// <item>The manifest resources of the assemblies a reflectable type is in (ILLink's own are not resources of the
/// program), each kept packed in a passive segment and copied out when a stream reads it.</item>
/// </list></summary>
public sealed partial class IlCompiler
{
    internal static readonly FuncType ThunkType = new([ValType.I32, ValType.I32], [ValType.I32]);
    bool _assembliesWanted, _resourcesWanted;
    EcmaModule? _programModule;
    readonly List<EcmaModule> _assemblyList = [];
    readonly Dictionary<EcmaModule, List<(TypeDesc Type, WasmFunction Factory)>> _assemblyAttributes = new();
    readonly HashSet<(EcmaModule, CustomAttributeHandle)> _attributesDone = [];
    Blob? _assemblyTable, _resourceTable;
    WasmFunction? _resourceInit, _resourceUnpack;
    DataSegment? _resourceSegment;

    WasmFunction ResourceInitFn => _resourceInit ??= Module.AddFunction("rt.resource_init", new FuncType([ValType.I32, ValType.I32, ValType.I32], []));
    WasmFunction ResourceUnpackFn => _resourceUnpack ??= Module.AddFunction("rt.resource_unpack", new FuncType([ValType.I32, ValType.I32, ValType.I32], []));

    int AssemblyIndex(EcmaModule m)
    {
        if (_assemblyList.Count == 0 && _programModule != null) _assemblyList.Add(_programModule);
        int i = _assemblyList.IndexOf(m);
        if (i >= 0) return i;
        _assemblyList.Add(m);
        return _assemblyList.Count - 1;
    }

    int AssemblyIndexOf(TypeDesc t)
    {
        while (t is ParameterizedType p) t = p.ParameterType;
        // (a generic parameter: its owner's, as .NET's)
        if (GenericParameterOwner(t) is { } owner) t = owner;
        return t.GetTypeDefinition() is EcmaType et ? AssemblyIndex((EcmaModule)et.Module) : 0;
    }

    /// <summary>When the code can make an array of a Type at run time (TypeInfo.ArrayOf: Array.CreateInstance,
    /// Type.MakeArrayType), the one-dimensional array of each type code that can run names straight into one of those
    /// (typeof(X), ProgramFacts.ArrayElementTypes) is made a type of the program, with its code (dispatch, destroy), and
    /// so is each attribute type a Type object names (an attribute query makes its result as an array of that type);
    /// a Type that comes from elsewhere still finds no array (the runtime says so) unless the program makes it
    /// (IL2WASM_NO_REFLECTED_ARRAYS=1: none); true when any is new.</summary>
    bool _boxesElements;

    /// <summary>Array.GetValue, SetValue and the copies that box (Il2WasmArrays.BoxesElements) make a box of the element at run
    /// time: each value type that is the element of a constructed array is then one the program boxes (its contents are
    /// counted by RetainContents, its plan and its type tables are made).</summary>
    bool RequestBoxedElements()
    {
        if (!_boxesElements) return false;
        bool any = false;
        foreach (var t in _constructedOrder.ToList())
            if (t is ArrayType { IsSzArray: true } at && at.ElementType is { IsValueType: true } et && !et.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !_boxedValues.Contains(et))
            {
                Boxed(et);
                Reflectable(et);
                any = true;
            }
        return any;
    }

    bool RequestArrayTypes()
    {
        if (!_typeTables.ContainsKey("array_of") || s_noReflectedArrays) return false;
        bool any = false;
        // (an attribute query makes its result as an array of the attribute type it asks for: the types the program's
        // queries name (ProgramFacts.AttributeQueryTypes), or every attribute type when a query's type is not known)
        var attributeType = _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false);
        bool anyAttribute = NoFactsGathered() || Facts.AttributeQueryUnknownType;
        IEnumerable<TypeDesc> attributeArrays = Facts.AttributeQueryTypes.Where(x => attributeType != null && IsSubclassOf(x, attributeType));
        if (anyAttribute && attributeType != null) attributeArrays = attributeArrays.Concat(Facts.TypeObjects.Where(x => IsSubclassOf(x, attributeType)));
        // (each delegate type's invocation lists are arrays of the type itself, Delegate.NewList: the type sets then see that a delegate's
        // list holds delegates of its own type and no other)
        if (!s_noDelegateLists && TryCoreMethod("System", "Delegate", "NewList") is not null)
            foreach (var dt in _constructedOrder.ToList())
            {
                if (dt is ArrayType || !dt.IsDelegate || dt.IsGenericDefinition || dt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || dt.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
                var da = dt.MakeArrayType();
                if (_constructed.Contains(da)) continue;
                Constructed(da);
                any = true;
            }
        IEnumerable<TypeDesc> elements = Facts.ArrayElementTypes.Concat(attributeArrays);
        // (an array made of a Type that comes from elsewhere (Facts.ArrayElementUnknown): code can use it only as an object or through the
        // generic collection interfaces of its element type, so each T an instance of those names has its array: the array Microsoft.Extensions.
        // DependencyInjection makes for an IEnumerable<T> it is asked for from T's Type)
        if (Facts.ArrayElementUnknown && !s_noReflectedArrays && !s_noUnknownArrays)
            elements = elements.Concat(_types.Concat(_stubs.Keys.Select(m => m.OwningType)).ToList().OfType<MetadataType>().Where(IsCollectionInterfaceInstance).Select(x => x.Instantiation[0]));
        // (and the array types the program names (typeof(Place[])): a Type the program gets from elsewhere can be their element, and an array of it is made by reflection like .NET's; those of
        // reference types, which need no code of their own beyond the array type's: a value-type element keeps the clear exception)
        if (Facts.ArrayElementUnknown && !s_noReflectedArrays && !s_noUnknownArrays && !s_noDeclaredArrays)
            elements = elements.Concat(_types.ToList().OfType<ArrayType>().Where(a => a.IsSzArray && !a.ElementType.IsValueType && !a.ElementType.IsPointer).Select(a => a.ElementType));
        foreach (var t in elements.ToList())
        {
            if (t.IsByRef || t.IsFunctionPointer || t.IsVoid || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
                || t is MetadataType { IsByRefLike: true } || t.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
            var at = t.MakeArrayType();
            if (_constructed.Contains(at)) continue;
            Constructed(at);
            Reflectable(at);
            any = true;
        }
        return any;
    }

    /// <summary>IL2WASM_NO_DECLARED_ARRAYS=1: the array types a program only names are not made constructed for a Type flow the analysis cannot name.</summary>
    static readonly bool s_noDeclaredArrays = Environment.GetEnvironmentVariable("IL2WASM_NO_DECLARED_ARRAYS") == "1";
    static readonly bool s_noDelegateLists =Environment.GetEnvironmentVariable("IL2WASM_NO_DELEGATE_LISTS") == "1";
    static bool IsCollectionInterfaceInstance(MetadataType t) => t is { IsInterface: true, HasInstantiation: true, IsGenericDefinition: false } && t.Instantiation.Length == 1
        && t.GetTypeDefinition() is MetadataType d && d.GetNamespace() == "System.Collections.Generic"
        && d.GetName() is "IEnumerable`1" or "ICollection`1" or "IList`1" or "IReadOnlyCollection`1" or "IReadOnlyList`1";

    /// <summary>IL2WASM_NO_UNKNOWN_ARRAYS=1: no arrays for the element types of Type flows the analysis cannot name, and TypeInfo.ArrayOf answers with any array type that has an id.</summary>
    internal static readonly bool s_noUnknownArrays = Environment.GetEnvironmentVariable("IL2WASM_NO_UNKNOWN_ARRAYS") == "1";

    static readonly bool s_noReflectedArrays = Environment.GetEnvironmentVariable("IL2WASM_NO_REFLECTED_ARRAYS") == "1";

    static bool IsSubclassOf(TypeDesc t, TypeDesc baseType)
    {
        for (var b = t.BaseType; b != null; b = b.BaseType) if (b == baseType) return true;
        return false;
    }

    readonly Dictionary<TypeDesc, List<(TypeDesc Type, WasmFunction Factory)>> _typeAttributes = new();
    readonly HashSet<TypeDesc> _typeAttributesDone = [];

    /// <summary>The attributes of the reflectable types the program can ask for, with their factories (the type's
    /// reflection record, TypeInfo.Meta; the rule of the assemblies' attributes: an attribute kept when its type, or a
    /// base of it, is a Type object the code names). True when anything new was made.</summary>
    bool RequestTypeAttributes()
    {
        if (!_typeTables.ContainsKey("meta") || s_noTypeAttributes) return false;
        var attributeType = _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false);
        // (a type's record is needed when a query can ask of it: the Type object it names, or a type it derives from,
        // for the inherited attributes; an attribute is kept when the query can ask for its type or a base of it)
        bool anyTarget = NoFactsGathered() || Facts.AttributeQueryUnknownTarget;
        bool anyType = NoFactsGathered() || Facts.AttributeQueryUnknownType;
        var targets = new HashSet<TypeDesc>();
        bool any = false;
        foreach (var q in Facts.AttributeQueryTargets) for (var b = q; b != null; b = b.BaseType) targets.Add(b);
        // (the inherited attributes of a type are read from its bases: each base of a type that can be asked of gets an id here, to be seen
        // by the loop below; the tables' own closure over bases (CloseTypeIds) comes after the rounds)
        foreach (var t in _types.ToList())
        {
            if (!IsReflectable(t) || t is not MetadataType || (!anyTarget && !targets.Contains(t))) continue;
            for (var b = t.BaseType; b != null && !b.IsObject; b = b.BaseType)
                if (b is MetadataType && !b.IsGenericDefinition && !_typeIds.ContainsKey(b)) { Reflectable(b); any = true; }
        }
        foreach (var t in _types.ToList())
        {
            if (!IsReflectable(t) || _typeAttributesDone.Contains(t)
                || (t.IsGenericDefinition ? attributeType == null || !IsSubclassOf(t, attributeType) : t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))) continue;
            // (an attribute class keeps its own [AttributeUsage]: what the inheritance and multiplicity rules of a query over the types that carry it read)
            bool attributeClass = attributeType != null && !s_noUsageAttributes && IsSubclassOf(t, attributeType);
            if (!anyTarget && !targets.Contains(t) && !KeptWhole(t) && !attributeClass) continue;
            if (t.GetTypeDefinition() is not EcmaType et) { _typeAttributesDone.Add(t); continue; }
            _typeAttributesDone.Add(t);
            var m = (EcmaModule)et.Module;
            var md = m.MetadataReader;
            var list = new List<(TypeDesc Type, WasmFunction Factory)>();
            foreach (var h in md.GetTypeDefinition(et.Handle).GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(h);
                if (m.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) { Warn(DiagnosticIds.AttributeNotKept, $"an attribute of {t} has a constructor that cannot be resolved: not kept"); continue; }
                var at = ctor.OwningType;
                bool wanted = anyType || KeptWhole(t);
                wanted |= Il2Wasm.IL.Reach.ProgramFacts.ContainsInChain(Facts.AttributeQueryTypes, at);
                if (!wanted && attributeClass && at is MetadataType { Name: var _ } um && um.GetName() == "AttributeUsageAttribute" && um.GetNamespace() == "System") wanted = true;
                if (!wanted) continue;
                var f = AttributeFactory(m, ca, ctor);
                if (f == null) continue;
                list.Add((at, f));
            }
            if (list.Count == 0) continue;
            _typeAttributes[t] = list;
            any = true;
        }
        return any;
    }

    /// <summary>No facts were gathered (IL2WASM_NO_* switches): every type and attribute counts as asked of.</summary>
    static bool NoFactsGathered() => Il2Wasm.IL.Reach.ProgramFacts.Off;

    static readonly bool s_noTypeAttributes = Environment.GetEnvironmentVariable("IL2WASM_NO_TYPE_ATTRIBUTES") == "1";
    static readonly bool s_noUsageAttributes = Environment.GetEnvironmentVariable("IL2WASM_NO_USAGE_ATTRIBUTES") == "1";

    /// <summary>A type's reflection record for Meta: ten words (Boundary/Meta.cs): the fields, properties, methods and
    /// constructors the program can ask for (words 0 to 7: MemberRecords.cs), nattrs (word 8) and attrs (word 9, a list of
    /// (type id, factory + 1) pairs). Null when the type has neither an attribute nor a member the program can ask for.</summary>
    Blob? TypeRecord(TypeDesc t, Func<TypeDesc, int> final)
    {
        _typeAttributes.TryGetValue(t, out var list);
        _typeMembers.TryGetValue(t, out var members);
        if ((list == null || list.Count == 0) && (members == null || !members.Any)) return null;
        var words = new int[10];
        var relocs = new List<(int, IAddress)>();
        if (list is { Count: > 0 })
        {
            var pairs = list.SelectMany(a => new[] { final(a.Type), Module.TableSlot(a.Factory) + 1 }).ToArray();
            var lb = DataBlob([.. pairs.SelectMany(BitConverter.GetBytes)], 4);
            words[8] = list.Count;
            relocs.Add((9 * 4, lb));
        }
        _recordFor = t;
        if (members != null) MemberTables(members, final, words, relocs);
        return DataBlob([.. words.SelectMany(BitConverter.GetBytes)], 4, relocs);
    }

    /// <summary>The assemblies' attributes the program can ask for, with their factories; true when anything new was
    /// made (its code is to be compiled).</summary>
    bool RequestAssemblyRecords()
    {
        if (!_assembliesWanted) return false;
        bool any = false;
        if (_assemblyList.Count == 0 && _programModule != null) _assemblyList.Add(_programModule);
        foreach (var m in _ctx.Modules.OrderBy(x => x.Assembly.GetName().Name, StringComparer.Ordinal).ToList()) AssemblyIndex(m);
        var attributeType = _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false);
        bool all = attributeType != null && Facts.TypeObjects.Contains(attributeType) || Il2Wasm.IL.Reach.ProgramFacts.Off;
        foreach (var m in _assemblyList.ToList())
        {
            if (!_assemblyAttributes.TryGetValue(m, out var list)) _assemblyAttributes[m] = list = [];
            var md = m.MetadataReader;
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                if (_attributesDone.Contains((m, h))) continue;
                var ca = md.GetCustomAttribute(h);
                if (m.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) { _attributesDone.Add((m, h)); continue; }
                var at = ctor.OwningType;
                bool wanted = all;
                wanted |= Il2Wasm.IL.Reach.ProgramFacts.ContainsInChain(Facts.TypeObjects, at, attributeType);
                if (!wanted) continue;
                _attributesDone.Add((m, h));
                var f = AttributeFactory(m, ca, ctor);
                if (f == null) continue;
                list.Add((at, f));
                any = true;
            }
        }
        return any;
    }

    WasmFunction? AttributeFactory(EcmaModule m, CustomAttribute ca, MethodDesc ctor)
    {
        CustomAttributeValue<TypeDesc> v;
        try { v = ca.DecodeValue(new CustomAttributeTypeProvider(m)); }
        catch (Exception ex) when (ex is BadImageFormatException or TypeSystemException)
        {
            // (the library's decoder does not read an enum nested in a generic class: the blob is read from the constructor's signature)
            try { v = AttributeBlob.Decode(m, ca, ctor); }
            catch (Exception ex2) when (ex2 is BadImageFormatException or TypeSystemException) { Warn(DiagnosticIds.AttributeNotKept, $"the attribute {ctor.OwningType} of {m.Assembly.GetName().Name} cannot be decoded ({ex2.GetType().Name}): not kept"); return null; }
        }
        var t = (DefType)ctor.OwningType;
        var f = Module.AddFunction($"attribute {t} of {m.Assembly.GetName().Name}", ThunkType);
        f.TableRoot = true;
        var e = new Emitter(f);
        int o = e.AddLocal(ValType.I32);
        bool ok = true;
        _attributeTemps.Clear(); _attributeTempsAll.Clear();
        AnnotatedAttributeArguments(m, ctor, t, v);
        Constructed(t);
        Reflectable(t);
        // (GetCustomAttributes makes an array of the attribute's type, and reads AttributeUsage of it)
        for (TypeDesc? b = t; b != null && !b.IsObject; b = b.BaseType) Constructed(b.MakeArrayType());
        if (_ctx.SystemModule.GetType("System"u8, "AttributeUsageAttribute"u8, throwIfNotFound: false) is { } au) Constructed(au.MakeArrayType());
        CctorCheckForCall(e, ctor);
        e.I32(IlContext.InstanceSize(t)); e.Tid(TypeId(t)); e.Call(Rt.AllocObject); e.Set(o);
        // (an exception out of the constructor or a setter lets the attribute go, and the values made for the call)
        var caught = e.Block(ValType.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(o);
        for (int i = 0; i < v.FixedArguments.Length && ok; i++) ok = AttributeValue(e, ctor.Signature[i], v.FixedArguments[i].Value, v.FixedArguments[i].Type);
        if (ok) { e.Call(FunctionFor(ctor)); ReleaseAttributeTemps(e); }
        foreach (var na in v.NamedArguments)
        {
            if (!ok) break;
            if (na.Kind == CustomAttributeNamedArgumentKind.Field)
            {
                FieldDesc? fd = null;
                for (TypeDesc? b = t; b != null && fd == null; b = b.BaseType) fd = b.GetFields().FirstOrDefault(x => !x.IsStatic && x.GetName() == na.Name);
                if (fd == null || Il2Wasm.IL.Ir.Kinds.Of(fd.FieldType) is Il2Wasm.IL.Ir.VK.Struct) { ok = false; break; }
                e.Get(o);
                ok = AttributeValue(e, fd.FieldType, na.Value, na.Type);
                if (!ok) break;
                var k = Il2Wasm.IL.Ir.Kinds.Of(fd.FieldType);
                if (k == Il2Wasm.IL.Ir.VK.Ref) e.Call(Rt.Retain);
                int off = IlContext.FieldOffset(fd);
                switch (Il2Wasm.IL.Ir.Kinds.SizeOf(fd.FieldType), k)
                {
                    case (1, _): e.Store(WOp.I32Store8, off); break;
                    case (2, _): e.Store(WOp.I32Store16, off); break;
                    case (_, Il2Wasm.IL.Ir.VK.I64): e.Store(WOp.I64Store, off); break;
                    case (_, Il2Wasm.IL.Ir.VK.F32): e.Store(WOp.F32Store, off); break;
                    case (_, Il2Wasm.IL.Ir.VK.F64): e.Store(WOp.F64Store, off); break;
                    default: e.Store(WOp.I32Store, off); break;
                }
                ReleaseAttributeTemps(e);
            }
            else
            {
                MethodDesc? setter = null;
                for (TypeDesc? b = t; b != null && setter == null; b = b.BaseType) setter = b.GetMethods().FirstOrDefault(x => !x.Signature.IsStatic && x.Signature.Length == 1 && x.GetName() == "set_" + na.Name);
                if (setter == null) { ok = false; break; }
                e.Get(o);
                ok = AttributeValue(e, setter.Signature[0], na.Value, na.Type);
                // (an exception out of the setter is wrapped by the query: Meta.Attributes)
                if (ok) { e.I32Addr(StringLiteral(na.Name)); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "Meta", "AttributeSetter"))); e.Call(FunctionFor(setter)); ReleaseAttributeTemps(e); }
            }
        }
        if (!ok)
        {
            Warn(DiagnosticIds.AttributeNotKept, $"the attribute {t} of {m.Assembly.GetName().Name} has a value the factories do not make (an array or a boxed value): not kept");
            f.Body.Clear(); f.Locals.Clear(); new Emitter(f).I32(0);
            return null;
        }
        e.Get(o);
        e.Op(WOp.Return);
        e.End();
        e.Op(WOp.Unreachable);
        e.End();
        int thrown = e.AddLocal(ValType.I32);
        e.Set(thrown);
        e.Get(o); e.Call(Rt.Release);
        foreach (var l in _attributeTempsAll) { e.Get(l); e.If(); e.Get(l); e.Call(Rt.Release); e.End(); }
        e.Get(thrown); e.Emit(WOp.Throw, 0, 0, ExceptionTag);
        _attributeValues[f] = (ctor, v);
        return f;
    }

    /// <summary>A constructor argument or named value of the attribute blob, as the parameter takes it.</summary>
    bool AttributeValue(Emitter e, TypeDesc pt, object? value, TypeDesc? valueType = null, bool intoArray = false)
    {
        // (an object parameter takes what the blob says: a value is boxed as the type the blob names (an enum's too), a string, a
        // Type or an array is made as for a parameter of that type)
        if (pt.IsObject && value != null && valueType != null && !valueType.IsObject)
        {
            if (valueType.IsValueType && valueType.Category != TypeFlags.Nullable)
            {
                Boxed(valueType);
                int size = Kinds.SizeOf(valueType), b = e.AddLocal(ValType.I32);
                e.I32(IlContext.ObjectHeader + Math.Max(4, size)); e.Tid(TypeId(valueType)); e.Call(Rt.AllocObject); e.Set(b);
                e.Get(b);
                if (!AttributeValue(e, valueType, value)) return false;
                var k = Kinds.Of(valueType.IsEnum ? valueType.UnderlyingType : valueType);
                switch (size, k)
                {
                    case (1, _): e.Store(WOp.I32Store8, IlContext.ObjectHeader); break;
                    case (2, _): e.Store(WOp.I32Store16, IlContext.ObjectHeader); break;
                    case (_, VK.I64): e.Store(WOp.I64Store, IlContext.ObjectHeader); break;
                    case (_, VK.F32): e.Store(WOp.F32Store, IlContext.ObjectHeader); break;
                    case (_, VK.F64): e.Store(WOp.F64Store, IlContext.ObjectHeader); break;
                    default: e.Store(WOp.I32Store, IlContext.ObjectHeader); break;
                }
                e.Get(b);
                if (!intoArray) _attributeTemps.Add(b); // (an array element adopts the box)
                return true;
            }
            return AttributeValue(e, valueType, value, null, intoArray);
        }
        var t = pt.IsEnum ? pt.UnderlyingType : pt;
        switch (t.Category)
        {
            case TypeFlags.Boolean: e.I32(value is true ? 1 : 0); return true;
            case TypeFlags.Char: e.I32(value is char c ? c : 0); return true;
            case TypeFlags.SByte: case TypeFlags.Byte: case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.UInt32:
                e.I32(unchecked((int)Convert.ToInt64(value ?? 0))); return true;
            case TypeFlags.Int64: e.I64(Convert.ToInt64(value ?? 0L)); return true;
            case TypeFlags.UInt64: e.I64(unchecked((long)Convert.ToUInt64(value ?? 0UL))); return true;
            case TypeFlags.Single: e.F32(Convert.ToSingle(value ?? 0f)); return true;
            case TypeFlags.Double: e.F64(Convert.ToDouble(value ?? 0d)); return true;
        }
        if (t.IsString) { if (value is string s) e.I32Addr(StringLiteral(s)); else e.I32(0); return true; }
        if (t is MetadataType { Name: var _ } mt && mt.GetName() == "Type" && mt.GetNamespace() == "System")
        {
            if (value is not TypeDesc td) { e.I32(0); return true; }
            Reflectable(td);
            e.Tid(TypeId(td)); e.Call(FunctionFor(CoreMethod("System", "Type", "FromId")));
            return true;
        }
        // (an array of primitives, strings, enums or Types: made here, owned by the call that takes it: AttributeFactory releases it after)
        if (t is ArrayType { IsSzArray: true } sz && Kinds.Of(sz.ElementType) is not (VK.Struct or VK.Ptr))
        {
            if (value == null) { e.I32(0); return true; }
            if (value is not System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items) return false;
            var et = sz.ElementType;
            Constructed(sz);
            Reflectable(sz);
            int size = Kinds.SizeOf(et), data = ArrayDataOffset(sz), arr = e.AddLocal(ValType.I32);
            e.I32(items.Length); e.I32(size); e.Tid(TypeId(sz)); e.Call(Rt.AllocArray); e.Set(arr);
            for (int i = 0; i < items.Length; i++)
            {
                e.Get(arr);
                if (!AttributeValue(e, et, items[i].Value, items[i].Type, intoArray: true)) return false;
                int off = data + i * size;
                switch (size, Kinds.Of(et))
                {
                    case (1, _): e.Store(WOp.I32Store8, off); break;
                    case (2, _): e.Store(WOp.I32Store16, off); break;
                    case (_, VK.I64): e.Store(WOp.I64Store, off); break;
                    case (_, VK.F32): e.Store(WOp.F32Store, off); break;
                    case (_, VK.F64): e.Store(WOp.F64Store, off); break;
                    default: e.Store(WOp.I32Store, off); break;
                }
            }
            e.Get(arr);
            if (!intoArray) _attributeTemps.Add(arr); // (an element of an outer array is adopted by it)
            return true;
        }
        if (value == null && !t.IsValueType) { e.I32(0); return true; }
        return false;
    }

    /// <summary>The arrays an attribute factory made for the arguments of the call it is about to make (released after it).</summary>
    /// <summary>The types named by the arguments of the attributes the program can read, with the DynamicallyAccessedMembers
    /// mask of the parameter, field or property each argument goes to (MemberRecords.ResolveMemberQueries keeps what the mask says).</summary>
    readonly List<(TypeDesc Type, int Mask)> _attributeArgumentTypes = [];
    static readonly bool s_noAttributeArgumentMembers = Environment.GetEnvironmentVariable("IL2WASM_NO_ATTRIBUTE_ARGUMENT_MEMBERS") == "1";

    /// <summary>An attribute's argument that names a type (a typeof, or a type name string) and goes to a parameter, field or
    /// property annotated with DynamicallyAccessedMembers keeps what the annotation says of that type, as ILLink and NativeAOT
    /// keep it for a custom attribute's arguments: `[TypeConverter(typeof(ComponentConverter))]` keeps ComponentConverter's
    /// public constructors, which TypeDescriptor.GetConverter finds by GetConstructor(Type[]) (IL2WASM_NO_ATTRIBUTE_ARGUMENT_MEMBERS=1: not).</summary>
    void AnnotatedAttributeArguments(EcmaModule m, MethodDesc ctor, DefType at, CustomAttributeValue<TypeDesc> v)
    {
        if (s_noAttributeArgumentMembers) return;
        void Arg(object? value, int mask)
        {
            if (mask == 0) return;
            TypeDesc? named = value as TypeDesc;
            if (value is string name)
            {
                try { named = m.GetTypeByCustomAttributeTypeName(name); }
                catch (Exception ex) when (ex is BadImageFormatException or TypeSystemException) { named = null; }
                // (a name Type.GetType finds at run time, as Type.GetType("name")'s are)
                if (named != null) { Reflectable(named); NoteTypeOf(named); }
            }
            if (named == null || named.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return;
            _attributeArgumentTypes.Add((named, mask));
        }
        for (int i = 0; i < v.FixedArguments.Length; i++)
            Arg(v.FixedArguments[i].Value, Il2Wasm.IL.Reach.FlowSolver.Annotation(new Il2Wasm.IL.Reach.FlowLoc(ctor, i + 1)));
        foreach (var na in v.NamedArguments)
        {
            if (na.Name == null) continue;
            int mask = 0;
            for (TypeDesc? b = at; b != null && mask == 0; b = b.BaseType)
            {
                if (na.Kind == CustomAttributeNamedArgumentKind.Field) { if (b.GetFields().FirstOrDefault(x => !x.IsStatic && x.GetName() == na.Name) is { } fd) { mask = Il2Wasm.IL.Reach.FlowSolver.Annotation(new Il2Wasm.IL.Reach.FlowLoc(fd, -2)); break; } }
                else if (b.GetMethods().FirstOrDefault(x => !x.Signature.IsStatic && x.Signature.Length == 1 && x.GetName() == "set_" + na.Name) is { } setter) { mask = Il2Wasm.IL.Reach.FlowSolver.Annotation(new Il2Wasm.IL.Reach.FlowLoc(setter, 1)); break; }
            }
            Arg(na.Value, mask);
        }
    }

    readonly List<int> _attributeTemps = [];

    void ReleaseAttributeTemps(Emitter e)
    {
        // (each let go and cleared: the factory's handler lets go what is still held when a call throws)
        foreach (var l in _attributeTemps) { e.Get(l); e.Call(Rt.Release); e.I32(0); e.Set(l); _attributeTempsAll.Add(l); }
        _attributeTemps.Clear();
    }

    readonly List<int> _attributeTempsAll = [];

    /// <summary>The assembly table ([count, full name..., (attribute count, list)...]; a list is (type id, factory
    /// + 1) pairs) and the manifest resources ([count, (assembly, name, offset, length, packed length)...]).</summary>
    void EmitAssemblyTables(Func<TypeDesc, int> final)
    {
        if (!_assembliesWanted) return;
        if (_assemblyList.Count == 0 && _programModule != null) _assemblyList.Add(_programModule);
        var words = new List<int>();
        var relocs = new List<(int, IAddress)>();
        words.Add(_assemblyList.Count);
        foreach (var m in _assemblyList) { relocs.Add((words.Count * 4, StringLiteral(FullName(m)))); words.Add(0); }
        foreach (var m in _assemblyList)
        {
            var list = _assemblyAttributes.GetValueOrDefault(m) ?? [];
            if (list.Count == 0) { words.Add(0); words.Add(0); continue; }
            var pairs = list.SelectMany(a => new[] { final(a.Type), Module.TableSlot(a.Factory) + 1 }).ToArray();
            var lb = DataBlob([.. pairs.SelectMany(BitConverter.GetBytes)], 4);
            words.Add(list.Count);
            relocs.Add((words.Count * 4, lb)); words.Add(0);
        }
        _assemblyTable = DataBlob([.. words.SelectMany(BitConverter.GetBytes)], 4, relocs);
        if (!_resourcesWanted) return;
        // the resources of the assemblies a type the program can see is in
        var seen = new HashSet<EcmaModule>();
        foreach (var t in _types)
        {
            if (!IsReflectable(t)) continue;
            var x = t;
            while (x is ParameterizedType p) x = p.ParameterType;
            if (x.GetTypeDefinition() is EcmaType et) seen.Add((EcmaModule)et.Module);
        }
        var entries = new List<(string Asm, string Name, byte[] Data)>();
        foreach (var m in _assemblyList.Where(seen.Contains))
        {
            var md = m.MetadataReader;
            foreach (var h in md.ManifestResources)
            {
                var r = md.GetManifestResource(h);
                var name = md.GetString(r.Name);
                if (!r.Implementation.IsNil || name.StartsWith("ILLink.", StringComparison.Ordinal) || name.StartsWith(SectionResourcePrefix, StringComparison.Ordinal)) continue;
                var dir = m.PEReader.PEHeaders.CorHeader!.ResourcesDirectory;
                var block = m.PEReader.GetSectionData(dir.RelativeVirtualAddress);
                var reader = block.GetReader((int)r.Offset, block.Length - (int)r.Offset);
                int len = reader.ReadInt32();
                entries.Add((m.Assembly.GetName().Name!, name, reader.ReadBytes(len)));
                if (Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1") Console.Error.WriteLine($"resource {m.Assembly.GetName().Name} {name} {len} bytes");
            }
        }
        const int entry = 20;
        var table = new byte[4 + entry * entries.Count];
        BitConverter.GetBytes(entries.Count).CopyTo(table, 0);
        var trel = new List<(int, IAddress)>();
        _resourceSegment = new DataSegment();
        for (int i = 0; i < entries.Count; i++)
        {
            var data = entries[i].Data;
            var packed = data.Length >= 64 ? DataCompression.Compress(data) : data;
            if (packed.Length + 16 >= data.Length) packed = data;
            int at = 4 + entry * i;
            BitConverter.GetBytes(_resourceSegment.Bytes.Count).CopyTo(table, at + 8);
            BitConverter.GetBytes(data.Length).CopyTo(table, at + 12);
            BitConverter.GetBytes(packed.Length).CopyTo(table, at + 16);
            _resourceSegment.Bytes.AddRange(packed);
            trel.Add((at, StringLiteral(entries[i].Asm)));
            trel.Add((at + 4, StringLiteral(entries[i].Name)));
        }
        if (_resourceSegment.Bytes.Count == 0) _resourceSegment.Bytes.Add(0);
        Module.Data.Add(_resourceSegment);
        _resourceTable = DataBlob(table, 4, trel);
        if (_resourceInit != null) { var e = new Emitter(_resourceInit); e.Get(0); e.Get(1); e.Get(2); e.Emit(WOp.MemoryInit, 0, 0, _resourceSegment); }
        if (_resourceUnpack != null) DataCompression.EmitDecoder(new Emitter(_resourceUnpack));
    }

    /// <summary>An assembly's display name, as .NET gives it: name, version, culture, public key token.</summary>
    static string FullName(EcmaModule m)
    {
        var md = m.MetadataReader;
        var def = md.GetAssemblyDefinition();
        var culture = md.GetString(def.Culture);
        var key = md.GetBlobBytes(def.PublicKey);
        string token = "null";
        if (key.Length > 0)
        {
            var hash = System.Security.Cryptography.SHA1.HashData(key);
            token = string.Concat(hash.Skip(hash.Length - 8).Reverse().Select(b => b.ToString("x2")));
        }
        return $"{md.GetString(def.Name)}, Version={def.Version}, Culture={(culture.Length == 0 ? "neutral" : culture)}, PublicKeyToken={token}";
    }
}
