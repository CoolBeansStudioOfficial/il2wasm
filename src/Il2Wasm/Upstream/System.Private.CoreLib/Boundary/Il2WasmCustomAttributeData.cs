// il2wasm: CustomAttributeData of an attribute the program keeps, built from the record the compiler writes (Compiler: Lower/AttributeData.cs;
// the words are described there). The arguments are made when first asked for.

using System.Collections.Generic;
using System.Collections.ObjectModel;
using Il2Wasm.Runtime;
using RtTypeInfo = Il2Wasm.Runtime.TypeInfo;

namespace System.Reflection
{
    internal sealed class Il2WasmCustomAttributeData : CustomAttributeData
    {
        readonly int _rec;
        ConstructorInfo? _ctor;
        IList<CustomAttributeTypedArgument>? _args;
        IList<CustomAttributeNamedArgument>? _named;

        internal Il2WasmCustomAttributeData(int rec) { _rec = rec; }

        public override Type AttributeType => RtTypeInfo.Type(Meta.I(_rec, 0));

        public override ConstructorInfo Constructor
        {
            get
            {
                if (_ctor != null) return _ctor;
                int n = Meta.I(_rec, 1);
                var types = new Type[n];
                for (int i = 0; i < n; i++) types[i] = RtTypeInfo.Type(Meta.I(_rec, 2 + i));
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                return _ctor = AttributeType.GetConstructor(all, null, types, null)
                    ?? throw RtTypeInfo.NotYet("the constructor of " + AttributeType + " (its members are not kept)");
            }
        }

        public override IList<CustomAttributeTypedArgument> ConstructorArguments
        {
            get
            {
                if (_args != null) return _args;
                int n = Meta.I(_rec, 1);
                int count = Meta.I(_rec, 2 + n), p = _rec + 4 * (3 + n);
                var list = new CustomAttributeTypedArgument[count];
                for (int i = 0; i < count; i++) list[i] = Typed(p + 16 * i);
                return _args = Array.AsReadOnly(list);
            }
        }

        public override IList<CustomAttributeNamedArgument> NamedArguments
        {
            get
            {
                if (_named != null) return _named;
                int n = Meta.I(_rec, 1);
                int fixedCount = Meta.I(_rec, 2 + n);
                int p = _rec + 4 * (3 + n) + 16 * fixedCount;
                int count = Mem.LoadI32(p);
                p += 4;
                var list = new CustomAttributeNamedArgument[count];
                for (int i = 0; i < count; i++)
                {
                    bool isField = Mem.LoadI32(p) != 0;
                    string name = Meta.S(Mem.LoadI32(p + 4));
                    var value = Typed(p + 12);
                    const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    MemberInfo member = (isField ? AttributeType.GetField(name, all) : (MemberInfo?)AttributeType.GetProperty(name, all))
                        ?? throw RtTypeInfo.NotYet("the named argument " + name + " of " + AttributeType + " (its members are not kept)");
                    list[i] = new CustomAttributeNamedArgument(member, value);
                    p += 28;
                }
                return _named = Array.AsReadOnly(list);
            }
        }

        /// <summary>The typed argument of the 4 words [type id, kind, a, b] at addr.</summary>
        static CustomAttributeTypedArgument Typed(int addr)
        {
            Type type = RtTypeInfo.Type(Mem.LoadI32(addr));
            int kind = Mem.LoadI32(addr + 4), a = Mem.LoadI32(addr + 8), b = Mem.LoadI32(addr + 12);
            long wide = (uint)a | ((long)b << 32);
            object? value;
            switch (kind)
            {
                case 1: value = a != 0; break;
                case 2: value = (char)a; break;
                case 3: value = (sbyte)a; break;
                case 4: value = (byte)a; break;
                case 5: value = (short)a; break;
                case 6: value = (ushort)a; break;
                case 7: value = a; break;
                case 8: value = (uint)a; break;
                case 9: value = wide; break;
                case 10: value = (ulong)wide; break;
                case 11: value = BitConverter.Int32BitsToSingle(a); break;
                case 12: value = BitConverter.Int64BitsToDouble(wide); break;
                case 13: value = a == 0 ? null : Meta.S(a); break;
                case 14: value = a == -1 ? null : RtTypeInfo.Type(a); break;
                case 15:
                    if (a == -1) { value = null; break; }
                    var items = new CustomAttributeTypedArgument[a];
                    for (int i = 0; i < a; i++) items[i] = Typed(b + 16 * i);
                    value = Array.AsReadOnly(items);
                    break;
                case 17: value = Enum.ToObject(type, wide); break;
                default: throw RtTypeInfo.NotYet("an attribute value of kind " + kind);
            }
            return new CustomAttributeTypedArgument(type, value);
        }
    }
}
