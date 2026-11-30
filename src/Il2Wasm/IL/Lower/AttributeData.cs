#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using Il2Wasm.Wasm;
using Il2Wasm.IL.Types;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

/// <summary>
/// CustomAttributeData of the attributes the program keeps (Type.GetCustomAttributesData, CustomAttributeData.GetCustomAttributes:
/// Microsoft.Extensions.Logging reads a provider's alias so). Each kept attribute has a factory (Assemblies.cs); when code that can run
/// reads attribute data (TypeInfo.AttributeData is lowered), each factory also has a record of what its blob says: the constructor's
/// parameter types, the typed arguments and the named ones, as words the runtime builds CustomAttributeTypedArgument and
/// CustomAttributeNamedArgument from (Boundary/Meta.cs, Runtime/System/Reflection/Il2WasmCustomAttributeData.cs). Programs that never
/// read it carry none of this.
///
/// The table: [count], then per factory [its table slot + 1, the address of its record]. A record (i32 words): the attribute's type id,
/// the parameter count and their type ids, the fixed arguments (one value each), the named count and per named argument
/// [1 for a field or 0 for a property, the name (a string), the member's type id, the value]. A value is 4 words [type id, kind, a, b]:
/// 1 bool, 2 char, 3 sbyte, 4 byte, 5 short, 6 ushort, 7 int, 8 uint (a), 9 long, 10 ulong (a low, b high), 11 float (a its bits),
/// 12 double (a low, b high), 13 string (a its address, 0 for null), 14 Type (a its type id, -1 null), 15 array (a the count or -1,
/// b the address of its values), 17 enum (a low, b high of the underlying value).
/// </summary>
public sealed partial class IlCompiler
{
    readonly Dictionary<WasmFunction, (MethodDesc Ctor, CustomAttributeValue<TypeDesc> Value)> _attributeValues = new();
    readonly HashSet<WasmFunction> _attributeDataIds = [];
    Blob? _attributeData;

    /// <summary>TypeInfo.AttributeData: the table of attribute data (made when the code that reads it is lowered).</summary>
    internal Blob AttributeDataTable => _attributeData ??= DataBlob(new byte[4], 4);

    /// <summary>The types the attribute data of each factory names have ids (and names, for the Type values asked of them); true when any is new.</summary>
    bool RequestAttributeData()
    {
        if (_attributeData == null) return false;
        bool any = false;
        foreach (var (f, (ctor, v)) in _attributeValues.ToList())
        {
            if (!_attributeDataIds.Add(f)) continue;
            any = true;
            NeedAttributeType(ctor.OwningType);
            foreach (var p in ctor.Signature) NeedAttributeType(p);
            foreach (var a in v.FixedArguments) NeedAttributeValue(a);
            foreach (var na in v.NamedArguments) { NeedAttributeType(na.Type); NeedAttributeValue(new CustomAttributeTypedArgument<TypeDesc>(na.Type, na.Value)); }
        }
        return any;
    }

    void NeedAttributeType(TypeDesc t)
    {
        if (t is ParameterizedType pt) NeedAttributeType(pt.ParameterType);
        TypeId(t);
        Reflectable(t);
    }

    void NeedAttributeValue(CustomAttributeTypedArgument<TypeDesc> a)
    {
        NeedAttributeType(a.Type);
        if (a.Value is TypeDesc td) NeedAttributeType(td);
        else if (a.Value is ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items) foreach (var x in items) NeedAttributeValue(x);
    }

    /// <summary>The table, when the ids are final.</summary>
    void FillAttributeData(Func<TypeDesc, int> final)
    {
        if (_attributeData == null) return;
        var entries = _attributeValues.Where(kv => _attributeDataIds.Contains(kv.Key) && kv.Key.TableRoot)
            .Select(kv => (Slot: Module.TableSlot(kv.Key) + 1, kv.Value)).OrderBy(x => x.Slot).ToList();
        var bytes = new List<byte>(BitConverter.GetBytes(entries.Count));
        var relocs = new List<(int, IAddress)>();
        foreach (var (slot, (ctor, v)) in entries)
        {
            bytes.AddRange(BitConverter.GetBytes(slot));
            relocs.Add((bytes.Count, AttributeRecord(ctor, v, final)));
            bytes.AddRange(BitConverter.GetBytes(0));
        }
        _attributeData.Bytes = [.. bytes];
        _attributeData.Relocs = relocs;
    }

    Blob AttributeRecord(MethodDesc ctor, CustomAttributeValue<TypeDesc> v, Func<TypeDesc, int> final)
    {
        var w = new List<int>();
        var relocs = new List<(int, IAddress)>();
        w.Add(final(ctor.OwningType));
        w.Add(ctor.Signature.Length);
        foreach (var p in ctor.Signature) w.Add(final(p));
        w.Add(v.FixedArguments.Length);
        for (int i = 0; i < v.FixedArguments.Length; i++) AttributeValueWords(w, relocs, v.FixedArguments[i], ctor.Signature[i], final);
        w.Add(v.NamedArguments.Length);
        foreach (var na in v.NamedArguments)
        {
            w.Add(na.Kind == CustomAttributeNamedArgumentKind.Field ? 1 : 0);
            relocs.Add((w.Count * 4, StringLiteral(na.Name)));
            w.Add(0);
            w.Add(final(na.Type));
            AttributeValueWords(w, relocs, new CustomAttributeTypedArgument<TypeDesc>(na.Type, na.Value), na.Type, final);
        }
        var blob = DataBlob([.. w.SelectMany(BitConverter.GetBytes)], 4);
        blob.Relocs = relocs;
        return blob;
    }

    /// <summary>The 4 words of a value (an object parameter's is reported as the type its value has, as .NET does).</summary>
    void AttributeValueWords(List<int> w, List<(int, IAddress)> relocs, CustomAttributeTypedArgument<TypeDesc> a, TypeDesc declared, Func<TypeDesc, int> final)
    {
        var t = a.Type;
        w.Add(final(t));
        var u = t.IsEnum ? t.UnderlyingType : t;
        int kind = t.IsEnum ? 17 : u.Category switch
        {
            TypeFlags.Boolean => 1, TypeFlags.Char => 2, TypeFlags.SByte => 3, TypeFlags.Byte => 4, TypeFlags.Int16 => 5, TypeFlags.UInt16 => 6,
            TypeFlags.Int32 => 7, TypeFlags.UInt32 => 8, TypeFlags.Int64 => 9, TypeFlags.UInt64 => 10, TypeFlags.Single => 11, TypeFlags.Double => 12,
            _ => t.IsString ? 13 : t is ArrayType { IsSzArray: true } ? 15 : 14,
        };
        w.Add(kind);
        switch (kind)
        {
            case 13:
                if (a.Value is string s) relocs.Add((w.Count * 4, StringLiteral(s)));
                w.Add(0); w.Add(0);
                break;
            case 14:
                w.Add(a.Value is TypeDesc td ? final(td) : -1); w.Add(0);
                break;
            case 15:
            {
                var sz = (ArrayType)t;
                if (a.Value is not ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items) { w.Add(-1); w.Add(0); break; }
                var ew = new List<int>();
                var er = new List<(int, IAddress)>();
                foreach (var x in items) AttributeValueWords(ew, er, x, sz.ElementType, final);
                var eb = DataBlob([.. ew.SelectMany(BitConverter.GetBytes)], 4);
                eb.Relocs = er;
                w.Add(items.Length);
                relocs.Add((w.Count * 4, eb));
                w.Add(0);
                break;
            }
            case 11: w.Add(BitConverter.SingleToInt32Bits(Convert.ToSingle(a.Value ?? 0f))); w.Add(0); break;
            case 12: { long bits = BitConverter.DoubleToInt64Bits(Convert.ToDouble(a.Value ?? 0.0)); w.Add((int)bits); w.Add((int)(bits >> 32)); break; }
            case 10: { ulong x = Convert.ToUInt64(a.Value ?? 0UL); w.Add((int)x); w.Add((int)(x >> 32)); break; }
            default:
            {
                // (bool, char, the integers and an enum's underlying value, as a 64-bit signed or unsigned number)
                long x = a.Value switch { bool b => b ? 1 : 0, char c => c, null => 0, ulong ul => unchecked((long)ul), _ => Convert.ToInt64(a.Value) };
                w.Add((int)x); w.Add((int)(x >> 32));
                break;
            }
        }
    }
}
