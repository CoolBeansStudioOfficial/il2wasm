#nullable enable
using System;
using System.Collections.Generic;
using Internal.IL;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Ir;

/// <summary>A primitive's address taken only to call one of its own methods (`sum.ToString()`, `"n=" + n`, `x.Equals(y)`,
/// `d.CompareTo(e)`): C# compiles the call as `ldloca v; ...; call instance T::M`, and an IL variable whose address is
/// taken lives in the frame for the whole method (FindSlots), so every other use of it is a load and a store of memory:
/// a loop's `sum += x` through memory, a chain of stores and loads a turn (frames-threads' churn parts kept its running
/// sum so, because the result is printed with `+ sum`). A primitive is a readonly struct: its methods cannot write
/// `this`, and none of them keeps the address past the call, so the call may be given a copy of the value (as C# itself
/// does for a readonly variable, and the JIT for an address that does not escape): the variable stays an SSA value, and
/// each such address is the address of a frame copy written just before it. Only where every address of the variable
/// is such a call's `this`, with nothing between the address and the call but instructions that push one value each and
/// cannot change the variable (constants, loads of variables, arguments and statics, calls of static getters), in one
/// block. IL2WASM_NO_COPY_THIS=1: the variable in the frame, as before.</summary>
public sealed partial class Importer
{
    static readonly bool s_noCopyThis = Environment.GetEnvironmentVariable("IL2WASM_NO_COPY_THIS") == "1";
    /// <summary>The IL variables kept SSA whose addresses are copies (see the class), with the copy's variable.</summary>
    readonly Dictionary<int, int> _copyThis = new();

    /// <summary>The variables of this method that qualify (FindSlots, before the frame variables are chosen).</summary>
    HashSet<int> FindCopyThis()
    {
        var good = new HashSet<int>();
        if (s_noCopyThis) return good;
        var bad = new HashSet<int>();
        var rd = new ILReader(_code);
        while (rd.HasNext)
        {
            var op = rd.ReadILOpcode();
            int v;
            switch (op)
            {
                case ILOpcode.ldloca_s: v = _nArgs + rd.ReadILByte(); break;
                case ILOpcode.ldloca: v = _nArgs + rd.ReadILUInt16(); break;
                case ILOpcode.ldarga_s: v = rd.ReadILByte(); break;
                case ILOpcode.ldarga: v = rd.ReadILUInt16(); break;
                default: rd.Skip(op); continue;
            }
            if (!bad.Contains(v) && CopyableSite(v, rd.Offset)) good.Add(v); else bad.Add(v);
        }
        good.ExceptWith(bad);
        return good;
    }

    /// <summary>The address of v pushed just before `next` is the `this` of a call of a method of v's own primitive type.</summary>
    bool CopyableSite(int v, int next)
    {
        var t = VarType(v);
        if (!t.IsPrimitive || t.IsByRef) return false;
        var rd = new ILReader(_code, next);
        int pushed = 0;
        TypeDesc? constrained = null;
        while (rd.HasNext)
        {
            // (a branch may come here: the address would not be the one this path pushed)
            if (_blockAt.ContainsKey(rd.Offset)) return false;
            var op = rd.ReadILOpcode();
            switch (op)
            {
                case ILOpcode.ldc_i4_m1: case ILOpcode.ldc_i4_0: case ILOpcode.ldc_i4_1: case ILOpcode.ldc_i4_2: case ILOpcode.ldc_i4_3:
                case ILOpcode.ldc_i4_4: case ILOpcode.ldc_i4_5: case ILOpcode.ldc_i4_6: case ILOpcode.ldc_i4_7: case ILOpcode.ldc_i4_8:
                case ILOpcode.ldnull:
                case ILOpcode.ldloc_0: case ILOpcode.ldloc_1: case ILOpcode.ldloc_2: case ILOpcode.ldloc_3:
                case ILOpcode.ldarg_0: case ILOpcode.ldarg_1: case ILOpcode.ldarg_2: case ILOpcode.ldarg_3:
                    pushed++; continue;
                case ILOpcode.ldc_i4_s: case ILOpcode.ldloc_s: case ILOpcode.ldarg_s: rd.ReadILByte(); pushed++; continue;
                case ILOpcode.ldloc: case ILOpcode.ldarg: rd.ReadILUInt16(); pushed++; continue;
                case ILOpcode.ldc_i4: case ILOpcode.ldc_r4: case ILOpcode.ldstr: case ILOpcode.ldsfld: rd.ReadILUInt32(); pushed++; continue;
                case ILOpcode.ldc_i8: case ILOpcode.ldc_r8: rd.ReadILUInt64(); pushed++; continue;
                case ILOpcode.constrained:
                    if (constrained != null) return false;
                    constrained = _il.GetObject(rd.ReadILToken()) as TypeDesc;
                    if (constrained != t) return false;
                    continue;
                case ILOpcode.call: case ILOpcode.callvirt:
                {
                    if (_il.GetObject(rd.ReadILToken()) is not MethodDesc m) return false;
                    if (m.Signature.IsStatic)
                    {
                        // (a static getter between: CultureInfo.InvariantCulture)
                        if (constrained != null || m.Signature.Length != 0 || m.Signature.ReturnType.IsVoid) return false;
                        pushed++;
                        continue;
                    }
                    if (m.Signature.Length != pushed) return false;
                    if (op == ILOpcode.callvirt && constrained == null) return false;
                    return constrained != null || m.OwningType == t;
                }
                default: return false;
            }
        }
        return false;
    }
}
