#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Lower.Preinit;

// The interpreter of a type's static constructor (SPEC 3, docs/PREINIT.md). After NativeAOT's TypePreinit.cs
// (src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/TypePreinit.cs, MIT, Copyright (c) .NET Foundation): the
// constructor's IL is run at compile time over a model of the heap; anything the model does not cover (a call it
// cannot interpret, a store into another type's statics, a throw, a finally it cannot run, a delegate) fails the
// interpretation and the constructor stays lazy, exactly as today. The interpreted program has no side effects but
// the type's own statics and the objects it allocates, so the module's data holds what the run would have made.
//
// Differences from NativeAOT's: il2wasm has no GC, so objects hold references freely (no frozen-region rule); the
// interpreter works on boxed .NET values rather than byte arrays; try/finally is run (a leave runs the finally blocks
// it leaves); exceptions never happen (a throw fails the interpretation, so a constructor that throws stays lazy and
// its TypeInitializationException is the run-time one).
internal sealed class Interp
{
    readonly PreinitManager _mgr;
    readonly MetadataType _type;
    readonly Dictionary<FieldDesc, object?> _statics;
    int _count, _depth;
    const int MaxInstructions = 200_000, MaxDepth = 64, MaxArray = 1 << 14;

    public Interp(PreinitManager mgr, MetadataType type, Dictionary<FieldDesc, object?> statics) { _mgr = mgr; _type = type; _statics = statics; }

    static PreinitFail Fail(string why) => new(why);

    // ------------------------------------------------------------------ values

    internal static object? Default(TypeDesc t)
    {
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Char: case TypeFlags.SByte: case TypeFlags.Byte:
            case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.UInt32:
            case TypeFlags.IntPtr: case TypeFlags.UIntPtr: case TypeFlags.Pointer: case TypeFlags.FunctionPointer:
                return 0;
            case TypeFlags.Int64: case TypeFlags.UInt64: return 0L;
            case TypeFlags.Single: return 0f;
            case TypeFlags.Double: return 0.0;
            case TypeFlags.Enum: return Default(t.UnderlyingType);
            case TypeFlags.ValueType: case TypeFlags.Nullable: return NewStruct(t);
            default: return null;
        }
    }

    internal static PStruct NewStruct(TypeDesc t)
    {
        if (t is MetadataType { IsExplicitLayout: true } or MetadataType { IsInlineArray: true }) throw Fail("a type with explicit layout or an inline array: " + t);
        var s = new PStruct(t);
        foreach (var f in ((DefType)t).GetFields()) if (!f.IsStatic) s.F[f] = Default(f.FieldType);
        return s;
    }

    static object NewStruct1(TypeDesc t) => t.Category is TypeFlags.IntPtr or TypeFlags.UIntPtr ? 0 : NewStruct(t);

    PCls NewObject(DefType t)
    {
        if (t is MetadataType { IsExplicitLayout: true } or MetadataType { IsInlineArray: true }) throw Fail("a type with explicit layout or an inline array: " + t);
        var o = new PCls(t) { Owner = this };
        for (TypeDesc? c = t; c != null; c = c.BaseType)
            foreach (var f in c.GetFields()) if (!f.IsStatic) o.F[f] = Default(f.FieldType);
        return o;
    }

    /// <summary>A value stored into a location of the type: small integers truncated (and kept as int), floats rounded.</summary>
    internal static object? Norm(TypeDesc t, object? v)
    {
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: return v is int b ? (int)(byte)b : v;
            case TypeFlags.SByte: return v is int sb ? (int)(sbyte)sb : v;
            case TypeFlags.Int16: return v is int s ? (int)(short)s : v;
            case TypeFlags.UInt16: case TypeFlags.Char: return v is int us ? (int)(ushort)us : v;
            case TypeFlags.Single: return v switch { double d => (float)d, int i => (float)i, _ => v };
            case TypeFlags.Double: return v switch { float f => (double)f, int i => (double)i, _ => v };
            case TypeFlags.Int64: case TypeFlags.UInt64: return v is int l ? (long)l : v is long or null ? v : throw Fail("a " + v.GetType().Name + " stored as " + t);
            case TypeFlags.Enum: return Norm(t.UnderlyingType, v);
            default: return v;
        }
    }

    /// <summary>A value read from a location for the stack: a struct is copied.</summary>
    static object? Rd(object? v) => v is PStruct s ? s.Clone() : v;

    static void Assign(PLoc loc, object? v)
    {
        if (v is PStruct nv && loc.Load() is PStruct cur) cur.CopyFrom(nv); else loc.Store(v);
    }

    static void AssignCell(object?[] cells, int i, object? v)
    {
        if (v is PStruct nv && cells[i] is PStruct cur) cur.CopyFrom(nv); else cells[i] = v;
    }

    TypeDesc ExactType(object? o) => o switch
    {
        PCls c => c.Type, PArr a => a.Type, PStr => _type.Context.GetWellKnownType(WellKnownType.String), PBox b => b.Type,
        PTypeObj => _mgr.RuntimeTypeType,
        _ => throw Fail("not an object"),
    };

    // ------------------------------------------------------------------ entry

    /// <summary>Runs the type's static constructor; the statics are the interpreter's own (a failure leaves them half
    /// made: the caller drops them).</summary>
    public void RunCctor()
    {
        var cctor = _type.GetStaticConstructor() ?? throw Fail("no static constructor");
        Invoke(cctor, []);
    }

    // ------------------------------------------------------------------ calls

    static MethodIL? ILOf(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod typical) return null;
        var il = EcmaMethodIL.Create(typical);
        if (il == null) return null;
        return m != typical ? new InstantiatedMethodIL(m, il) : il;
    }

    object? Invoke(MethodDesc m, object?[] args)
    {
        if (++_depth > MaxDepth) throw Fail("call depth");
        try { return InvokeCore(m, args); }
        // (where it failed, the first few frames: what to look at to teach the interpreter more)
        catch (PreinitFail e) when (e.Depth < 3) { throw new PreinitFail(e.Message + " < " + m.OwningType.ToString().Split(']').Last() + "." + m.GetName(), e.Depth + 1); }
        finally { _depth--; }
    }

    object? InvokeCore(MethodDesc m, object?[] args)
    {
        if (TryIntrinsic(m, args, out var r)) return r;
        // (what the importer folds to a constant: the runtime's switches, the target's facts, ILLink substitutions)
        if (Constants.OfIntrinsic(m) is long cv && m.Signature.Length == 0) return ConstOf(m.Signature.ReturnType, cv);
        if (Constants.Known(m) is long kv) return ConstOf(m.Signature.ReturnType, kv);
        if (_mgr.Substitutions.Method(m) is { } stub) return stub.HasValue ? ConstOf(m.Signature.ReturnType, stub.Value) : null;
        if (m.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            if (em.IsPInvoke || em.IsInternalCall || em.IsRuntimeImplemented || em.HasCustomAttribute("Il2Wasm.Runtime", "IntrinsicAttribute")
                || em.HasCustomAttribute("Il2Wasm.Runtime", "ImportAttribute") || em.HasCustomAttribute("System.Runtime.CompilerServices", "UnsafeAccessorAttribute"))
                throw Fail("native or intrinsic method " + m);
        }
        else throw Fail("no IL: " + m);
        if (Il2Wasm.IL.Lower.IlCompiler.IsUpstreamIntrinsic(m)) throw Fail("upstream intrinsic " + m);
        if (m.IsAbstract) throw Fail("abstract " + m);
        var il = ILOf(m) ?? throw Fail("no body " + m);
        return Run(m, il, args);
    }

    static object? ConstOf(TypeDesc t, long v) => t.Category switch
    {
        TypeFlags.Int64 or TypeFlags.UInt64 => v,
        TypeFlags.Void => null,
        _ => (int)v,
    };

    bool TryIntrinsic(MethodDesc m, object?[] a, out object? result)
    {
        result = null;
        if (m.OwningType is not MetadataType ot) return false;
        var ns = ot.GetNamespace();
        var tn = ot.GetName();
        var name = m.GetName();
        if (ns == "System" && tn == "String" && m.OwningType.IsString)
        {
            switch (name)
            {
                case "get_Length" when a.Length == 1:
                    result = a[0] is PStr s0 ? s0.S.Length : throw Fail("string length of null");
                    return true;
                case "get_Chars" when a.Length == 2:
                    if (a[0] is not PStr s1 || a[1] is not int i1 || (uint)i1 >= (uint)s1.S.Length) throw Fail("string index");
                    result = (int)s1.S[i1];
                    return true;
                case "ToCharArray" when a.Length == 1 && m.Signature.Length == 0 && a[0] is PStr tca:
                {
                    var chars = new object?[tca.S.Length];
                    for (int i = 0; i < chars.Length; i++) chars[i] = (int)tca.S[i];
                    result = new PArr(_type.Context.GetWellKnownType(WellKnownType.Char).MakeArrayType(), chars) { Owner = this };
                    return true;
                }
                case "IsNullOrEmpty" when a.Length == 1:
                    result = a[0] == null || a[0] is PStr { S.Length: 0 } ? 1 : 0;
                    return true;
                case "op_Equality" when a.Length == 2:
                case "Equals" when a.Length == 2 && m.Signature.IsStatic:
                    result = StrEq(a[0], a[1]);
                    return true;
                case "op_Inequality" when a.Length == 2:
                    result = (int)StrEq(a[0], a[1]) ^ 1;
                    return true;
                case "Equals" when a.Length == 2 && !m.Signature.IsStatic && m.Signature[0].IsString:
                    if (a[0] == null) throw Fail("null this");
                    result = StrEq(a[0], a[1]);
                    return true;
                case "Concat" when m.Signature.IsStatic && m.Signature.Length is 2 or 3 && Enumerable.Range(0, m.Signature.Length).All(i => m.Signature[i].IsString):
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var x in a) if (x is PStr xs) sb.Append(xs.S); else if (x != null) throw Fail("concat");
                    result = _mgr.NewString(sb.ToString());
                    return true;
                }
            }
            return false;
        }
        if (ns == "System" && tn == "Array" && m.Signature.IsStatic && (name == "Copy" && a.Length is 3 or 5 || name == "Clear" && a.Length is 1 or 3) && a[0] is PArr or null)
        {
            // (Array.Copy between arrays of one element type, or of references to the destination's; Array.Clear: the defaults.
            // Anything else, and every failure the real method would throw, fails the interpretation)
            if (a[0] is not PArr src) throw Fail("Array method on null");
            if (name == "Clear")
            {
                int cs = a.Length == 3 ? (a[1] is int c1 ? c1 : throw Fail("Array.Clear")) : 0, cn = a.Length == 3 ? (a[2] is int c2 ? c2 : throw Fail("Array.Clear")) : src.E.Length;
                if (cs < 0 || cn < 0 || cs + cn > src.E.Length) throw Fail("Array.Clear range");
                Owned(src);
                for (int i = cs; i < cs + cn; i++) src.E[i] = Default(src.Type.ElementType);
                return true;
            }
            int si = 0, di = 0, len;
            PArr dst;
            if (a.Length == 3) { dst = a[1] as PArr ?? throw Fail("Array.Copy to null"); len = a[2] is int l3 ? l3 : throw Fail("Array.Copy length"); }
            else
            {
                if (a[1] is not int s5 || a[2] is not PArr d5 || a[3] is not int di5 || a[4] is not int l5) throw Fail("Array.Copy arguments");
                si = s5; dst = d5; di = di5; len = l5;
            }
            var se = src.Type.ElementType; var de = dst.Type.ElementType;
            if (se != de && (se.IsValueType || de.IsValueType || !se.CanCastTo(de))) throw Fail("Array.Copy between " + se + " and " + de);
            if (len < 0 || si < 0 || di < 0 || si + len > src.E.Length || di + len > dst.E.Length) throw Fail("Array.Copy range");
            Owned(dst); Owned(src);
            // (overlapping: as memmove does)
            var tmp = new object?[len];
            for (int i = 0; i < len; i++) tmp[i] = Rd(src.E[si + i]);
            for (int i = 0; i < len; i++) AssignCell(dst.E, di + i, tmp[i]);
            return true;
        }
        if (ns == "System" && tn == "Type")
        {
            if (name == "GetTypeFromHandle" && a.Length == 1 && a[0] is PTypeHandle th) { result = _mgr.TypeObject(th.T); return true; }
            if (name is "get_IsValueType" or "get_IsEnum" or "get_IsInterface" or "get_IsClass" or "get_IsArray" or "get_IsPrimitive" && a.Length == 1 && a[0] is PTypeObj to && !to.T.ContainsSignatureVariables())
            {
                var tt = to.T;
                result = (name switch
                {
                    "get_IsValueType" => tt.IsValueType, "get_IsEnum" => tt.IsEnum, "get_IsInterface" => tt.IsInterface,
                    "get_IsClass" => !tt.IsValueType && !tt.IsInterface && !tt.IsArray && !tt.IsPointer && !tt.IsByRef,
                    "get_IsArray" => tt.IsArray, _ => tt.IsPrimitive,
                }) ? 1 : 0;
                return true;
            }
            if (name is "op_Equality" or "op_Inequality" && a.Length == 2 && (a[0] is PTypeObj or null) && (a[1] is PTypeObj or null))
            {
                bool eq = ReferenceEquals(a[0], a[1]);
                result = (name == "op_Equality" ? eq : !eq) ? 1 : 0;
                return true;
            }
        }
        if (ns == "Il2Wasm.Runtime" && tn == "Generics" && m.HasInstantiation && !m.Instantiation[0].ContainsSignatureVariables())
        {
            // (the tests lowering folds to constants, and New: `new Open<T>()`, as IlCompiler's intrinsic cases make them)
            var t = m.Instantiation[0];
            MetadataType? Named() => a.Length == 1 && a[0] is PStr ps && ps.S.LastIndexOf('.') is > 0 and var dot
                ? m.Context.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(ps.S[..dot]), System.Text.Encoding.UTF8.GetBytes(ps.S[(dot + 1)..]), throwIfNotFound: false) as MetadataType
                : null;
            switch (name)
            {
                case "IsNullable" when a.Length == 0: result = t.IsNullable ? 1 : 0; return true;
                case "IsEnum" when a.Length == 0: result = t.IsEnum ? 1 : 0; return true;
                case "Implements" when Named() is { } gi:
                    result = t.CanCastTo(gi.MakeInstantiatedType(t)) ? 1 : 0;
                    return true;
                case "New" or "NewOfNullableArg" when Named() is { } gd:
                {
                    var targs = Enumerable.Range(0, m.Instantiation.Length).Select(i => m.Instantiation[i]).ToArray();
                    if (name == "NewOfNullableArg") { if (!t.IsNullable) throw Fail("NewOfNullableArg of " + t); targs = [t.Instantiation[0]]; }
                    if (targs.Length != gd.Instantiation.Length) throw Fail("Generics." + name + " arity");
                    var made = (DefType)gd.MakeInstantiatedType(targs);
                    var ctor = made.GetDefaultConstructor() ?? throw Fail("no default constructor " + made);
                    if (made is not MetadataType mt || mt.IsAbstract || made.IsValueType) throw Fail("Generics.New of " + made);
                    EnsureInitForCall(made);
                    if (!_mgr.CanAllocate(mt, out var why)) throw Fail(why);
                    var o = NewObject(mt);
                    Invoke(ctor, [o]);
                    result = o;
                    return true;
                }
            }
            return false;
        }
        if (ns == "System" && tn == "Object" && name == "GetType" && a.Length == 1 && a[0] is PObj gto and not PTypeObj)
        {
            result = _mgr.TypeObject(ExactType(gto));
            return true;
        }
        if (ns == "System.Runtime.CompilerServices")
        {
            if (tn == "RuntimeHelpers" && name == "InitializeArray" && a.Length == 2)
            {
                if (a[0] is not PArr arr || a[1] is not PFieldHandle fh || fh.Field.GetTypicalFieldDefinition() is not EcmaField ef) throw Fail("InitializeArray");
                Owned(arr);
                var data = ef.GetFieldRvaData();
                var et = arr.Type.ElementType;
                if (!et.IsPrimitive && !et.IsEnum) throw Fail("InitializeArray of " + et);
                int es = Kinds.SizeOf(et);
                if (data.Length < es * arr.E.Length) throw Fail("InitializeArray size");
                for (int i = 0; i < arr.E.Length; i++) arr.E[i] = ReadElement(et, data, i * es);
                return true;
            }
            if (tn == "RuntimeHelpers" && name == "IsReferenceOrContainsReferences" && m.Instantiation.Length == 1)
            {
                var t = m.Instantiation[0];
                result = t.IsGCPointer || t.IsValueType && ((DefType)t).ContainsGCPointers ? 1 : 0;
                return true;
            }
            if (tn == "Unsafe" && name == "As" && m.Instantiation.Length == 1 && a.Length == 1 && a[0] is PObj or null)
            {
                result = a[0];
                return true;
            }
        }
        return false;
    }

    static int StrEq(object? x, object? y)
    {
        if (ReferenceEquals(x, y)) return 1;
        if (x is PStr a && y is PStr b) return string.Equals(a.S, b.S, StringComparison.Ordinal) ? 1 : 0;
        return 0;
    }

    static object ReadElement(TypeDesc t, byte[] d, int at)
    {
        if (t.IsEnum) t = t.UnderlyingType;
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: return (int)d[at];
            case TypeFlags.SByte: return (int)(sbyte)d[at];
            case TypeFlags.Int16: return (int)BitConverter.ToInt16(d, at);
            case TypeFlags.UInt16: case TypeFlags.Char: return (int)BitConverter.ToUInt16(d, at);
            case TypeFlags.Int32: case TypeFlags.UInt32: return BitConverter.ToInt32(d, at);
            case TypeFlags.Int64: case TypeFlags.UInt64: return BitConverter.ToInt64(d, at);
            case TypeFlags.Single: return BitConverter.ToSingle(d, at);
            case TypeFlags.Double: return BitConverter.ToDouble(d, at);
            default: throw Fail("element " + t);
        }
    }

    /// <summary>A type whose static constructor must have run before this code does: it is preinitialized, or the
    /// interpretation fails.</summary>
    void EnsureInit(TypeDesc t)
    {
        if (t is not MetadataType mt || !mt.HasStaticConstructor || mt == _type) return;
        var r = _mgr.Scan(mt);
        if (!r.Ok) throw Fail($"static constructor of {t}: {r.Why}");
    }

    // ------------------------------------------------------------------ the interpreter proper

    sealed class Frame
    {
        public MethodDesc Method = null!;
        public MethodIL IL = null!;
        public object?[] Args = null!;
        public object?[] Locals = null!;
        public List<object?> Stack = new();
        public byte[] Bytes = null!;
        public ILExceptionRegion[] Eh = [];
    }

    static TypeDesc ArgType(MethodDesc m, int i)
    {
        if (!m.Signature.IsStatic)
        {
            if (i == 0) return m.OwningType.IsValueType ? m.OwningType.MakeByRefType() : m.OwningType;
            i--;
        }
        return m.Signature[i];
    }

    object? Run(MethodDesc m, MethodIL il, object?[] args)
    {
        var f = new Frame { Method = m, IL = il, Args = args, Bytes = il.GetILBytes(), Eh = il.GetExceptionRegions() ?? [] };
        var locals = il.GetLocals();
        f.Locals = new object?[locals.Length];
        for (int i = 0; i < locals.Length; i++) f.Locals[i] = Default(locals[i].Type);
        var (kind, value) = RunFrom(f, 0, false);
        if (kind != Exit.Return) throw Fail("fell off " + m);
        return value;
    }

    enum Exit { Return, EndFinally }

    object? Pop(Frame f) { var s = f.Stack; if (s.Count == 0) throw Fail("stack underflow"); var v = s[^1]; s.RemoveAt(s.Count - 1); return v; }
    static void Push(Frame f, object? v) => f.Stack.Add(v);

    (Exit, object?) RunFrom(Frame f, int start, bool inFinally)
    {
        var il = f.IL;
        var reader = new ILReader(f.Bytes);
        reader.Seek(start);
        var m = f.Method;
        var ctx = m.Context;
        while (reader.HasNext)
        {
            if (++_count > MaxInstructions) throw Fail("instruction limit");
            TypeDesc? constrained = null;
        again:
            int opOffset = reader.Offset;
            var op = reader.ReadILOpcode();
            switch (op)
            {
                case ILOpcode.nop: case ILOpcode.break_: break;
                case ILOpcode.volatile_: case ILOpcode.unaligned: case ILOpcode.readonly_: case ILOpcode.tail:
                    if (op == ILOpcode.unaligned) reader.ReadILByte();
                    if (op == ILOpcode.tail) throw Fail("tail call");
                    goto again;
                case ILOpcode.no: reader.ReadILByte(); goto again;
                case ILOpcode.constrained: constrained = (TypeDesc)il.GetObject(reader.ReadILToken()); goto again;

                // ---- constants
                case ILOpcode.ldc_i4_m1: Push(f, -1); break;
                case ILOpcode.ldc_i4_0: case ILOpcode.ldc_i4_1: case ILOpcode.ldc_i4_2: case ILOpcode.ldc_i4_3: case ILOpcode.ldc_i4_4:
                case ILOpcode.ldc_i4_5: case ILOpcode.ldc_i4_6: case ILOpcode.ldc_i4_7: case ILOpcode.ldc_i4_8:
                    Push(f, op - ILOpcode.ldc_i4_0); break;
                case ILOpcode.ldc_i4_s: Push(f, (int)(sbyte)reader.ReadILByte()); break;
                case ILOpcode.ldc_i4: Push(f, (int)reader.ReadILUInt32()); break;
                case ILOpcode.ldc_i8: Push(f, (long)reader.ReadILUInt64()); break;
                case ILOpcode.ldc_r4: Push(f, reader.ReadILFloat()); break;
                case ILOpcode.ldc_r8: Push(f, reader.ReadILDouble()); break;
                case ILOpcode.ldnull: Push(f, null); break;
                case ILOpcode.ldstr: Push(f, _mgr.Literal((string)il.GetObject(reader.ReadILToken()))); break;
                case ILOpcode.sizeof_:
                {
                    var t = (TypeDesc)il.GetObject(reader.ReadILToken());
                    Push(f, t.IsValueType ? Kinds.SizeOf(t) : 4);
                    break;
                }

                // ---- stack
                case ILOpcode.dup: { var v = f.Stack.Count > 0 ? f.Stack[^1] : throw Fail("dup"); Push(f, Rd(v)); break; }
                case ILOpcode.pop: Pop(f); break;

                // ---- locals and arguments
                case ILOpcode.ldloc_0: case ILOpcode.ldloc_1: case ILOpcode.ldloc_2: case ILOpcode.ldloc_3:
                    Push(f, Rd(f.Locals[op - ILOpcode.ldloc_0])); break;
                case ILOpcode.ldloc_s: Push(f, Rd(f.Locals[reader.ReadILByte()])); break;
                case ILOpcode.ldloc: Push(f, Rd(f.Locals[reader.ReadILUInt16()])); break;
                case ILOpcode.stloc_0: case ILOpcode.stloc_1: case ILOpcode.stloc_2: case ILOpcode.stloc_3:
                    StoreLocal(f, op - ILOpcode.stloc_0, Pop(f)); break;
                case ILOpcode.stloc_s: StoreLocal(f, reader.ReadILByte(), Pop(f)); break;
                case ILOpcode.stloc: StoreLocal(f, reader.ReadILUInt16(), Pop(f)); break;
                case ILOpcode.ldloca_s: Push(f, new PRef(new PCell(f.Locals, reader.ReadILByte()))); break;
                case ILOpcode.ldloca: Push(f, new PRef(new PCell(f.Locals, reader.ReadILUInt16()))); break;
                case ILOpcode.ldarg_0: case ILOpcode.ldarg_1: case ILOpcode.ldarg_2: case ILOpcode.ldarg_3:
                    Push(f, Rd(f.Args[op - ILOpcode.ldarg_0])); break;
                case ILOpcode.ldarg_s: Push(f, Rd(f.Args[reader.ReadILByte()])); break;
                case ILOpcode.ldarg: Push(f, Rd(f.Args[reader.ReadILUInt16()])); break;
                case ILOpcode.starg_s: StoreArg(f, reader.ReadILByte(), Pop(f)); break;
                case ILOpcode.starg: StoreArg(f, reader.ReadILUInt16(), Pop(f)); break;
                case ILOpcode.ldarga_s: Push(f, new PRef(new PCell(f.Args, reader.ReadILByte()))); break;
                case ILOpcode.ldarga: Push(f, new PRef(new PCell(f.Args, reader.ReadILUInt16()))); break;

                // ---- arithmetic
                case ILOpcode.add: case ILOpcode.sub: case ILOpcode.mul: case ILOpcode.div: case ILOpcode.div_un: case ILOpcode.rem: case ILOpcode.rem_un:
                case ILOpcode.and: case ILOpcode.or: case ILOpcode.xor:
                case ILOpcode.add_ovf: case ILOpcode.add_ovf_un: case ILOpcode.sub_ovf: case ILOpcode.sub_ovf_un: case ILOpcode.mul_ovf: case ILOpcode.mul_ovf_un:
                { var b = Pop(f); var a = Pop(f); Push(f, Binary(op, a, b)); break; }
                case ILOpcode.shl: case ILOpcode.shr: case ILOpcode.shr_un:
                { var n = Pop(f); var v = Pop(f); Push(f, Shift(op, v, n)); break; }
                case ILOpcode.neg:
                { var v = Pop(f); Push(f, v switch { int i => -i, long l => -l, float x => -x, double d => -d, _ => throw Fail("neg") }); break; }
                case ILOpcode.not:
                { var v = Pop(f); Push(f, v switch { int i => ~i, long l => ~l, _ => throw Fail("not") }); break; }

                // ---- conversions
                case ILOpcode.conv_i1: case ILOpcode.conv_i2: case ILOpcode.conv_i4: case ILOpcode.conv_i8: case ILOpcode.conv_r4: case ILOpcode.conv_r8:
                case ILOpcode.conv_u1: case ILOpcode.conv_u2: case ILOpcode.conv_u4: case ILOpcode.conv_u8: case ILOpcode.conv_i: case ILOpcode.conv_u: case ILOpcode.conv_r_un:
                case ILOpcode.conv_ovf_i1: case ILOpcode.conv_ovf_u1: case ILOpcode.conv_ovf_i2: case ILOpcode.conv_ovf_u2: case ILOpcode.conv_ovf_i4: case ILOpcode.conv_ovf_u4:
                case ILOpcode.conv_ovf_i8: case ILOpcode.conv_ovf_u8: case ILOpcode.conv_ovf_i: case ILOpcode.conv_ovf_u:
                case ILOpcode.conv_ovf_i1_un: case ILOpcode.conv_ovf_u1_un: case ILOpcode.conv_ovf_i2_un: case ILOpcode.conv_ovf_u2_un: case ILOpcode.conv_ovf_i4_un: case ILOpcode.conv_ovf_u4_un:
                case ILOpcode.conv_ovf_i8_un: case ILOpcode.conv_ovf_u8_un: case ILOpcode.conv_ovf_i_un: case ILOpcode.conv_ovf_u_un:
                    Push(f, Convert(op, Pop(f))); break;

                // ---- comparisons and branches
                case ILOpcode.ceq: { var b = Pop(f); var a = Pop(f); Push(f, Compare(CmpKind.Eq, a, b) ? 1 : 0); break; }
                case ILOpcode.cgt: { var b = Pop(f); var a = Pop(f); Push(f, Compare(CmpKind.Gt, a, b) ? 1 : 0); break; }
                case ILOpcode.cgt_un: { var b = Pop(f); var a = Pop(f); Push(f, Compare(CmpKind.GtUn, a, b) ? 1 : 0); break; }
                case ILOpcode.clt: { var b = Pop(f); var a = Pop(f); Push(f, Compare(CmpKind.Lt, a, b) ? 1 : 0); break; }
                case ILOpcode.clt_un: { var b = Pop(f); var a = Pop(f); Push(f, Compare(CmpKind.LtUn, a, b) ? 1 : 0); break; }
                case ILOpcode.br_s: case ILOpcode.br: reader.Seek(reader.ReadBranchDestination(op)); break;
                case ILOpcode.brfalse_s: case ILOpcode.brfalse:
                { int d = reader.ReadBranchDestination(op); if (!Truth(Pop(f))) reader.Seek(d); break; }
                case ILOpcode.brtrue_s: case ILOpcode.brtrue:
                { int d = reader.ReadBranchDestination(op); if (Truth(Pop(f))) reader.Seek(d); break; }
                case ILOpcode.beq_s: case ILOpcode.beq: case ILOpcode.bge_s: case ILOpcode.bge: case ILOpcode.bgt_s: case ILOpcode.bgt:
                case ILOpcode.ble_s: case ILOpcode.ble: case ILOpcode.blt_s: case ILOpcode.blt: case ILOpcode.bne_un_s: case ILOpcode.bne_un:
                case ILOpcode.bge_un_s: case ILOpcode.bge_un: case ILOpcode.bgt_un_s: case ILOpcode.bgt_un:
                case ILOpcode.ble_un_s: case ILOpcode.ble_un: case ILOpcode.blt_un_s: case ILOpcode.blt_un:
                {
                    int d = reader.ReadBranchDestination(op);
                    var b = Pop(f); var a = Pop(f);
                    bool take = op switch
                    {
                        ILOpcode.beq or ILOpcode.beq_s => Compare(CmpKind.Eq, a, b),
                        ILOpcode.bne_un or ILOpcode.bne_un_s => !Compare(CmpKind.Eq, a, b) || IsNaN(a) || IsNaN(b),
                        ILOpcode.bgt or ILOpcode.bgt_s => Compare(CmpKind.Gt, a, b),
                        ILOpcode.bge or ILOpcode.bge_s => Compare(CmpKind.Ge, a, b),
                        ILOpcode.blt or ILOpcode.blt_s => Compare(CmpKind.Lt, a, b),
                        ILOpcode.ble or ILOpcode.ble_s => Compare(CmpKind.Le, a, b),
                        ILOpcode.bgt_un or ILOpcode.bgt_un_s => Compare(CmpKind.GtUn, a, b),
                        ILOpcode.bge_un or ILOpcode.bge_un_s => Compare(CmpKind.GeUn, a, b),
                        ILOpcode.blt_un or ILOpcode.blt_un_s => Compare(CmpKind.LtUn, a, b),
                        _ => Compare(CmpKind.LeUn, a, b),
                    };
                    if (take) reader.Seek(d);
                    break;
                }
                case ILOpcode.switch_:
                {
                    uint n = reader.ReadILUInt32();
                    int baseOff = reader.Offset + (int)n * 4;
                    var targets = new int[n];
                    for (int i = 0; i < n; i++) targets[i] = (int)reader.ReadILUInt32() + baseOff;
                    var v = Pop(f);
                    if (v is not int idx) throw Fail("switch");
                    reader.Seek((uint)idx < n ? targets[idx] : baseOff);
                    break;
                }

                // ---- returns, leaves
                case ILOpcode.ret:
                {
                    var rt = m.Signature.ReturnType;
                    if (rt.IsVoid) return (Exit.Return, null);
                    return (Exit.Return, Pop(f));
                }
                case ILOpcode.leave_s: case ILOpcode.leave:
                {
                    int target = reader.ReadBranchDestination(op);
                    f.Stack.Clear();
                    RunFinallies(f, opOffset, target);
                    reader.Seek(target);
                    break;
                }
                case ILOpcode.endfinally:
                    if (!inFinally) throw Fail("endfinally outside a finally");
                    return (Exit.EndFinally, null);
                case ILOpcode.throw_: throw Fail("throw in " + m);
                case ILOpcode.rethrow: case ILOpcode.endfilter: throw Fail("exception handling");

                // ---- fields
                case ILOpcode.ldfld: LoadField(f, (FieldDesc)il.GetObject(reader.ReadILToken()), false); break;
                case ILOpcode.ldflda: LoadField(f, (FieldDesc)il.GetObject(reader.ReadILToken()), true); break;
                case ILOpcode.stfld: StoreField(f, (FieldDesc)il.GetObject(reader.ReadILToken())); break;
                case ILOpcode.ldsfld: case ILOpcode.ldsflda: LoadStatic(f, (FieldDesc)il.GetObject(reader.ReadILToken()), op == ILOpcode.ldsflda); break;
                case ILOpcode.stsfld: StoreStatic(f, (FieldDesc)il.GetObject(reader.ReadILToken())); break;

                // ---- indirect
                case ILOpcode.ldind_i1: case ILOpcode.ldind_u1: case ILOpcode.ldind_i2: case ILOpcode.ldind_u2: case ILOpcode.ldind_i4: case ILOpcode.ldind_u4:
                case ILOpcode.ldind_i8: case ILOpcode.ldind_i: case ILOpcode.ldind_r4: case ILOpcode.ldind_r8: case ILOpcode.ldind_ref:
                {
                    if (Pop(f) is not PRef r) throw Fail("ldind of a non-reference");
                    var v = r.Get();
                    // (a read through a view narrower than the location is modelled only when the value is the same in it)
                    bool ok = op switch
                    {
                        ILOpcode.ldind_i1 => v is int a1 && a1 >= sbyte.MinValue && a1 <= sbyte.MaxValue,
                        ILOpcode.ldind_u1 => v is int a2 && a2 >= 0 && a2 <= byte.MaxValue,
                        ILOpcode.ldind_i2 => v is int a3 && a3 >= short.MinValue && a3 <= short.MaxValue,
                        ILOpcode.ldind_u2 => v is int a4 && a4 >= 0 && a4 <= ushort.MaxValue,
                        ILOpcode.ldind_i4 or ILOpcode.ldind_u4 or ILOpcode.ldind_i => v is int,
                        ILOpcode.ldind_i8 => v is long,
                        ILOpcode.ldind_r4 => v is float,
                        ILOpcode.ldind_r8 => v is double,
                        _ => v is null or PObj,
                    };
                    if (!ok) throw Fail("ldind view");
                    Push(f, v);
                    break;
                }
                case ILOpcode.stind_i1: case ILOpcode.stind_i2: case ILOpcode.stind_i4: case ILOpcode.stind_i8: case ILOpcode.stind_r4: case ILOpcode.stind_r8:
                case ILOpcode.stind_ref: case ILOpcode.stind_i:
                {
                    var v = Pop(f);
                    if (Pop(f) is not PRef r) throw Fail("stind to a non-reference");
                    bool ok = op switch
                    {
                        ILOpcode.stind_i1 => v is int a1 && a1 >= 0 && a1 <= sbyte.MaxValue,
                        ILOpcode.stind_i2 => v is int a2 && a2 >= 0 && a2 <= short.MaxValue,
                        ILOpcode.stind_i4 or ILOpcode.stind_i => v is int,
                        ILOpcode.stind_i8 => v is long,
                        ILOpcode.stind_r4 => v is float,
                        ILOpcode.stind_r8 => v is double,
                        _ => v is null or PObj,
                    };
                    if (!ok) throw Fail("stind view");
                    Assign(r.Loc, v);
                    break;
                }
                case ILOpcode.ldobj:
                {
                    il.GetObject(reader.ReadILToken());
                    if (Pop(f) is not PRef r) throw Fail("ldobj");
                    Push(f, Rd(r.Get()));
                    break;
                }
                case ILOpcode.stobj:
                {
                    var t = (TypeDesc)il.GetObject(reader.ReadILToken());
                    var v = Pop(f);
                    if (Pop(f) is not PRef r) throw Fail("stobj");
                    Assign(r.Loc, Norm(t, v));
                    break;
                }
                case ILOpcode.initobj:
                {
                    var t = (TypeDesc)il.GetObject(reader.ReadILToken());
                    if (Pop(f) is not PRef r) throw Fail("initobj");
                    var d = Default(t);
                    Assign(r.Loc, d);
                    break;
                }
                case ILOpcode.cpobj: case ILOpcode.cpblk: case ILOpcode.initblk: case ILOpcode.localloc: throw Fail("block operation " + op);

                // ---- arrays
                case ILOpcode.newarr:
                {
                    var et = (TypeDesc)il.GetObject(reader.ReadILToken());
                    if (Pop(f) is not int n) throw Fail("newarr length");
                    if (n < 0 || n > MaxArray) throw Fail("array length " + n);
                    var at = et.MakeArrayType();
                    var elems = new object?[n];
                    for (int i = 0; i < n; i++) elems[i] = Default(et);
                    Push(f, new PArr(at, elems) { Owner = this });
                    break;
                }
                case ILOpcode.ldlen:
                {
                    if (Pop(f) is not PArr a) throw Fail("ldlen of null");
                    Push(f, a.E.Length);
                    break;
                }
                case ILOpcode.ldelema:
                {
                    il.GetObject(reader.ReadILToken());
                    var (a, i) = ArrayAt(f, true);
                    Push(f, new PRef(new PCell(a.E, i)));
                    break;
                }
                case ILOpcode.ldelem_i1: case ILOpcode.ldelem_u1: case ILOpcode.ldelem_i2: case ILOpcode.ldelem_u2: case ILOpcode.ldelem_i4: case ILOpcode.ldelem_u4:
                case ILOpcode.ldelem_i8: case ILOpcode.ldelem_i: case ILOpcode.ldelem_r4: case ILOpcode.ldelem_r8: case ILOpcode.ldelem_ref: case ILOpcode.ldelem:
                {
                    if (op == ILOpcode.ldelem) il.GetObject(reader.ReadILToken());
                    var (a, i) = ArrayAt(f);
                    Push(f, Rd(a.E[i]));
                    break;
                }
                case ILOpcode.stelem_i1: case ILOpcode.stelem_i2: case ILOpcode.stelem_i4: case ILOpcode.stelem_i8: case ILOpcode.stelem_r4: case ILOpcode.stelem_r8:
                case ILOpcode.stelem_ref: case ILOpcode.stelem_i: case ILOpcode.stelem:
                {
                    if (op == ILOpcode.stelem) il.GetObject(reader.ReadILToken());
                    var v = Pop(f);
                    var (a, i) = ArrayAt(f, true);
                    var et = a.Type.ElementType;
                    if (!et.IsValueType && v != null && !ExactType(v).CanCastTo(et)) throw Fail("array store type mismatch");
                    AssignCell(a.E, i, Norm(et, v));
                    break;
                }

                // ---- objects
                case ILOpcode.newobj: NewObj(f, (MethodDesc)il.GetObject(reader.ReadILToken())); break;
                case ILOpcode.call: case ILOpcode.callvirt:
                    DoCall(f, (MethodDesc)il.GetObject(reader.ReadILToken()), op == ILOpcode.callvirt, constrained);
                    break;
                case ILOpcode.castclass: case ILOpcode.isinst:
                {
                    var t = (TypeDesc)il.GetObject(reader.ReadILToken());
                    var v = Pop(f);
                    if (v == null) { Push(f, null); break; }
                    if (v is not PObj) throw Fail("cast of a non-object");
                    bool ok = ExactType(v).CanCastTo(t);
                    if (op == ILOpcode.castclass && !ok) throw Fail("InvalidCastException");
                    Push(f, ok ? v : null);
                    break;
                }
                case ILOpcode.box:
                {
                    var t = (TypeDesc)il.GetObject(reader.ReadILToken());
                    var v = Pop(f);
                    if (!t.IsValueType) { Push(f, v); break; }
                    if (t.IsNullable)
                    {
                        var s = (PStruct)v!;
                        var fields = ((DefType)t).GetFields().Where(x => !x.IsStatic).ToList();
                        if (fields.Count != 2) throw Fail("Nullable layout");
                        bool has = (int)s.F[fields[0]]! != 0;
                        Push(f, has ? new PBox(t.Instantiation[0], Rd(s.F[fields[1]])) { Owner = this } : null);
                        break;
                    }
                    Push(f, new PBox(t, Rd(v)) { Owner = this });
                    break;
                }
                case ILOpcode.unbox: case ILOpcode.unbox_any:
                {
                    var t = (TypeDesc)il.GetObject(reader.ReadILToken());
                    var v = Pop(f);
                    if (!t.IsValueType) { if (op == ILOpcode.unbox) throw Fail("unbox of a reference type"); Push(f, v); break; }
                    if (t.IsNullable)
                    {
                        if (op == ILOpcode.unbox) throw Fail("unbox to Nullable");
                        var s = NewStruct(t);
                        var fields = ((DefType)t).GetFields().Where(x => !x.IsStatic).ToList();
                        if (v != null)
                        {
                            if (v is not PBox nb || nb.Type != t.Instantiation[0]) throw Fail("InvalidCastException");
                            s.F[fields[0]] = 1; s.F[fields[1]] = Rd(nb.V);
                        }
                        Push(f, s);
                        break;
                    }
                    if (v is not PBox b) throw Fail(v == null ? "NullReferenceException" : "InvalidCastException");
                    if (b.Type != t) throw Fail("InvalidCastException");
                    if (op == ILOpcode.unbox) { Owned(b); Push(f, new PRef(new PBoxLoc(b))); }
                    else Push(f, Rd(b.V));
                    break;
                }
                case ILOpcode.ldtoken:
                {
                    var tok = il.GetObject(reader.ReadILToken());
                    if (tok is FieldDesc fd) { Push(f, new PFieldHandle(fd)); break; }
                    if (tok is TypeDesc td) { Push(f, new PTypeHandle(td)); break; }
                    throw Fail("ldtoken of " + tok);
                }
                case ILOpcode.ldftn: case ILOpcode.ldvirtftn: case ILOpcode.calli: case ILOpcode.jmp: case ILOpcode.arglist:
                    throw Fail("code pointer: " + op);
                case ILOpcode.mkrefany: case ILOpcode.refanyval: case ILOpcode.refanytype: throw Fail("typed reference");
                case ILOpcode.ckfinite:
                {
                    var v = Pop(f);
                    if (v is double d && !double.IsFinite(d) || v is float x && !float.IsFinite(x)) throw Fail("ArithmeticException");
                    Push(f, v);
                    break;
                }
                default: throw Fail("opcode " + op);
            }
        }
        throw Fail("fell off the end of " + m);
    }

    sealed class PBoxLoc(PBox b) : PLoc
    {
        public override object? Load() => b.V;
        public override void Store(object? v) => b.V = v;
    }

    void StoreLocal(Frame f, int i, object? v) => AssignCell(f.Locals, i, Norm(f.IL.GetLocals()[i].Type, v));
    void StoreArg(Frame f, int i, object? v) => AssignCell(f.Args, i, Norm(ArgType(f.Method, i), v));

    /// <summary>The object was made by this interpretation (the only one that may change it).</summary>
    void Owned(PObj o)
    {
        if (!ReferenceEquals(o.Owner, this)) throw Fail("a change to an object another type's static constructor made");
    }

    (PArr, int) ArrayAt(Frame f, bool write = false)
    {
        var idx = Pop(f);
        var arr = Pop(f);
        if (arr is not PArr a) throw Fail("array access on null");
        if (idx is not int i || (uint)i >= (uint)a.E.Length) throw Fail("IndexOutOfRangeException");
        // (an array another static constructor made may change before this one would run at run time: its elements are not read)
        Owned(a);
        return (a, i);
    }

    void RunFinallies(Frame f, int from, int target)
    {
        foreach (var c in f.Eh)
        {
            if (c.Kind != ILExceptionRegionKind.Finally) continue;
            bool inTry = from >= c.TryOffset && from < c.TryOffset + c.TryLength;
            bool targetIn = target >= c.TryOffset && target < c.TryOffset + c.TryLength;
            if (!inTry || targetIn) continue;
            var saved = f.Stack;
            f.Stack = new List<object?>();
            var (k, _) = RunFrom(f, c.HandlerOffset, true);
            if (k != Exit.EndFinally) throw Fail("finally did not end");
            f.Stack = saved;
        }
    }

    // ------------------------------------------------------------------ fields

    void LoadField(Frame f, FieldDesc field, bool address)
    {
        if (field.IsStatic) throw Fail("ldfld of a static");
        var inst = Pop(f);
        Dictionary<FieldDesc, object?> dict;
        if (inst is PRef r) inst = r.Get();
        // (an IntPtr's one field is the native int itself)
        if (inst is int pv && field.OwningType.Category is TypeFlags.IntPtr or TypeFlags.UIntPtr && !address) { Push(f, pv); return; }
        if (inst is PCls c) dict = c.F;
        else if (inst is PStruct s) dict = s.F;
        else if (inst is PBox b && b.V is PStruct bs) dict = bs.F;
        else throw Fail(inst == null ? "NullReferenceException" : "ldfld on " + inst.GetType().Name);
        if (!dict.ContainsKey(field)) throw Fail("no such field " + field);
        if (address && inst is PObj ao) Owned(ao);
        // (a field of an object another static constructor made is read only when it never changes: initonly)
        if (!address && inst is PCls fc && !ReferenceEquals(fc.Owner, this) && !field.IsInitOnly) throw Fail("read of the mutable field " + field + " of an object another static constructor made");
        if (address) Push(f, new PRef(new PFieldLoc(dict, field)));
        else Push(f, Rd(dict[field]));
    }

    void StoreField(Frame f, FieldDesc field)
    {
        if (field.IsStatic) throw Fail("stfld of a static");
        var v = Pop(f);
        var inst = Pop(f);
        if (inst is PRef r)
        {
            if (r.Get() is int && field.OwningType.Category is TypeFlags.IntPtr or TypeFlags.UIntPtr && v is int) { r.Set(v); return; }
            inst = r.Get();
        }
        Dictionary<FieldDesc, object?> dict = inst switch
        {
            PCls c => c.F, PStruct s => s.F, PBox { V: PStruct bs } => bs.F,
            null => throw Fail("NullReferenceException"),
            _ => throw Fail("stfld on " + inst.GetType().Name),
        };
        if (!dict.ContainsKey(field)) throw Fail("no such field " + field);
        if (inst is PObj so) Owned(so);
        v = Norm(field.FieldType, v);
        if (v is PStruct nv && dict[field] is PStruct cur) cur.CopyFrom(nv); else dict[field] = v;
    }

    void LoadStatic(Frame f, FieldDesc field, bool address)
    {
        if (!field.IsStatic || field.IsLiteral) throw Fail("ldsfld of a non-static");
        if (field.IsThreadStatic) throw Fail("thread static");
        if (field.HasRva) throw Fail("static with data");
        // (string.Empty is the runtime's empty string, never initialized by its type: the importer's literal "")
        if (field.OwningType.IsString && field.GetName() == "Empty" && !address) { Push(f, _mgr.Literal("")); return; }
        if (_mgr.Substitutions.Field(field) is long sv)
        {
            if (address) throw Fail("address of a substituted static");
            Push(f, ConstOf(field.FieldType, sv));
            return;
        }
        Dictionary<FieldDesc, object?> dict;
        if (field.OwningType == _type) dict = _statics;
        else
        {
            if (!field.IsInitOnly) throw Fail("read of the non-readonly static " + field);
            var owner = (MetadataType)field.OwningType;
            if (owner.HasStaticConstructor)
            {
                var r = _mgr.Scan(owner);
                if (!r.Ok) throw Fail($"static constructor of {owner}: {r.Why}");
                dict = r.Statics!;
            }
            else
            {
                // (a readonly static of a type with no static constructor nothing stores: its default)
                if (address) throw Fail("address of a default static");
                Push(f, Default(field.FieldType));
                return;
            }
        }
        if (!dict.ContainsKey(field)) throw Fail("no such static " + field);
        if (address)
        {
            if (field.OwningType != _type) throw Fail("address of another type's static");
            Push(f, new PRef(new PFieldLoc(dict, field)));
        }
        else Push(f, Rd(dict[field]));
    }

    void StoreStatic(Frame f, FieldDesc field)
    {
        if (!field.IsStatic || field.IsLiteral) throw Fail("stsfld of a non-static");
        if (field.OwningType != _type) throw Fail("store into another type's static " + field);
        if (field.IsThreadStatic || field.HasRva) throw Fail("unsupported static");
        var v = Norm(field.FieldType, Pop(f));
        if (!_statics.ContainsKey(field)) throw Fail("no such static " + field);
        if (v is PStruct nv && _statics[field] is PStruct cur) cur.CopyFrom(nv); else _statics[field] = v;
    }

    // ------------------------------------------------------------------ calls and allocation

    void DoCall(Frame f, MethodDesc method, bool virt, TypeDesc? constrained)
    {
        var sig = method.Signature;
        int n = sig.Length + (sig.IsStatic ? 0 : 1);
        var args = new object?[n];
        for (int i = n - 1; i >= 0; i--) args[i] = Pop(f);
        var owner = method.OwningType;

        if (constrained != null && sig.IsStatic)
        {
            // (constrained. T call M of a static virtual: T's implementation)
            method = ResolveOn(constrained, method, true) ?? throw Fail("no implementation of " + method + " on " + constrained);
            owner = method.OwningType; virt = false;
        }
        else if (constrained != null)
        {
            // (constrained. T callvirt M: T's own implementation when T is a value type that has one; a reference type:
            // the virtual call on the object the pointer holds)
            if (args[0] is not PRef cr) throw Fail("constrained without a managed pointer: " + method + " on " + constrained + " got " + args[0]?.GetType().Name);
            if (!constrained.IsValueType)
            {
                args[0] = cr.Get();
            }
            else
            {
                MethodDesc? impl = owner.IsInterface ? constrained.ResolveInterfaceMethodToVirtualMethodOnType(method) : method.IsVirtual ? constrained.FindVirtualFunctionTargetMethodOnObjectType(method) : method;
                if (impl == null || impl.OwningType != constrained) throw Fail("constrained call needs boxing: " + method);
                method = impl; owner = impl.OwningType; virt = false;
            }
        }

        if (virt)
        {
            if (!sig.IsStatic)
            {
                var recv = args[0];
                if (recv is PRef rr0) recv = rr0.Get();
                if (recv == null) throw Fail("NullReferenceException");
                if (method.IsVirtual)
                {
                    if (recv is not PObj ro) throw Fail("virtual call on a value");
                    var exact = ExactType(ro);
                    var impl = _mgr.Implementation(exact, method) ?? throw Fail("no implementation of " + method + " on " + exact);
                    if (impl.OwningType.IsValueType)
                    {
                        if (ro is not PBox bx) throw Fail("value type method on a non-box");
                        Owned(bx);
                        args[0] = new PRef(new PBoxLoc(bx));
                    }
                    else args[0] = ro;
                    method = impl; owner = impl.OwningType;
                }
                else if (args[0] is PObj) { /* non-virtual method called with callvirt: a null check, then a direct call */ }
            }
        }

        // (the type's initializer runs before a static method, a constructor, or a value type's instance method: ECMA-335
        // II.10.5.3.1)
        if ((sig.IsStatic || method.IsConstructor || owner.IsValueType) && !method.IsStaticConstructor) EnsureInitForCall(owner);
        if (!sig.IsStatic && args[0] == null && !owner.IsValueType) throw Fail("NullReferenceException");
        var r = Invoke(method, args);
        if (!sig.ReturnType.IsVoid) Push(f, Rd(r));
    }

    /// <summary>The implementation of an interface or class method on a type (the importer's ResolveOn).</summary>
    static MethodDesc? ResolveOn(TypeDesc ct, MethodDesc m, bool isStatic)
    {
        var def = m.HasInstantiation ? m.GetMethodDefinition() : m;
        var algo = ct.Context.GetVirtualMethodAlgorithmForType(ct);
        MethodDesc? r;
        if (isStatic)
        {
            r = algo.ResolveInterfaceMethodToStaticVirtualMethodOnType(def, ct) ?? algo.ResolveVariantInterfaceMethodToStaticVirtualMethodOnType(def, ct);
            if (r == null && algo.ResolveInterfaceMethodToDefaultImplementationOnType(def, ct, out var dim) == DefaultInterfaceMethodResolution.DefaultImplementation) r = dim;
        }
        else
        {
            r = def.OwningType.IsInterface ? ct.ResolveInterfaceMethodToVirtualMethodOnType(def) ?? ct.ResolveVariantInterfaceMethodToVirtualMethodOnType(def) : ct.FindVirtualFunctionTargetMethodOnObjectType(def);
        }
        if (r != null && m.HasInstantiation) r = ct.Context.GetInstantiatedMethod(r.GetMethodDefinition(), m.Instantiation);
        return r;
    }

    void EnsureInitForCall(TypeDesc owner)
    {
        if (owner is MetadataType { IsBeforeFieldInit: false } mt && mt.HasStaticConstructor && mt != _type) EnsureInit(mt);
    }

    void NewObj(Frame f, MethodDesc ctor)
    {
        var owner = ctor.OwningType;
        var sig = ctor.Signature;
        var args = new object?[sig.Length + 1];
        for (int i = sig.Length - 1; i >= 0; i--) args[i + 1] = Pop(f);
        if (owner is not MetadataType dt || owner.IsString || owner.IsArray || owner.IsDelegate || owner.IsInterface || dt.IsAbstract)
            throw Fail("newobj of " + owner);
        EnsureInitForCall(owner);
        if (owner.IsValueType)
        {
            // (IntPtr and UIntPtr are the stack's native int, with a field _value their constructors set)
            var s = NewStruct1(owner);
            var cells = new object?[] { s };
            args[0] = new PRef(new PCell(cells, 0));
            Invoke(ctor, args);
            Push(f, Rd(cells[0]));
            return;
        }
        if (!_mgr.CanAllocate(dt, out var why)) throw Fail(why);
        var o = NewObject(dt);
        args[0] = o;
        Invoke(ctor, args);
        Push(f, o);
    }

    // ------------------------------------------------------------------ operations

    static bool Truth(object? v) => v switch { int i => i != 0, long l => l != 0, null => false, PRef => true, PObj => true, _ => throw Fail("brtrue on " + v.GetType().Name) };

    static bool IsNaN(object? v) => v is double d && double.IsNaN(d) || v is float f && float.IsNaN(f);

    enum CmpKind { Eq, Gt, GtUn, Lt, LtUn, Ge, GeUn, Le, LeUn }

    static bool Compare(CmpKind k, object? a, object? b)
    {
        switch (a, b)
        {
            case (int x, int y):
                return k switch
                {
                    CmpKind.Eq => x == y, CmpKind.Gt => x > y, CmpKind.Lt => x < y, CmpKind.Ge => x >= y, CmpKind.Le => x <= y,
                    CmpKind.GtUn => (uint)x > (uint)y, CmpKind.LtUn => (uint)x < (uint)y, CmpKind.GeUn => (uint)x >= (uint)y, _ => (uint)x <= (uint)y,
                };
            case (long x, long y):
                return k switch
                {
                    CmpKind.Eq => x == y, CmpKind.Gt => x > y, CmpKind.Lt => x < y, CmpKind.Ge => x >= y, CmpKind.Le => x <= y,
                    CmpKind.GtUn => (ulong)x > (ulong)y, CmpKind.LtUn => (ulong)x < (ulong)y, CmpKind.GeUn => (ulong)x >= (ulong)y, _ => (ulong)x <= (ulong)y,
                };
            case (float x, float y): return CompareF(k, x, y);
            case (double x, double y): return CompareF(k, x, y);
        }
        // (references: equal when the same object; cgt.un against null is the "is not null" test)
        bool ar = a is PObj or null, br = b is PObj or null;
        if (ar && br)
        {
            bool same = ReferenceEquals(a, b);
            return k switch { CmpKind.Eq => same, CmpKind.GtUn => !same && b == null, CmpKind.LtUn => !same && a == null, _ => throw Fail("reference comparison " + k) };
        }
        if (a is PRef pa && b is PRef pb && k == CmpKind.Eq) return pa.Loc.Equals(pb.Loc);
        if (a is PRef && b is int bi && bi == 0 || a is int ai && ai == 0 && b is PRef) return k switch { CmpKind.Eq => false, CmpKind.GtUn => a is PRef, CmpKind.LtUn => b is PRef, _ => throw Fail("pointer comparison") };
        throw Fail($"comparison of {a?.GetType().Name} and {b?.GetType().Name}");
    }

    static bool CompareF(CmpKind k, double x, double y)
    {
        bool un = double.IsNaN(x) || double.IsNaN(y);
        return k switch
        {
            CmpKind.Eq => x == y, CmpKind.Gt => x > y, CmpKind.Lt => x < y, CmpKind.Ge => x >= y, CmpKind.Le => x <= y,
            // (the .un forms are true for unordered operands)
            CmpKind.GtUn => un || x > y, CmpKind.LtUn => un || x < y, CmpKind.GeUn => un || x >= y, _ => un || x <= y,
        };
    }

    static object Binary(ILOpcode op, object? a, object? b)
    {
        try
        {
            switch (a, b)
            {
                case (int x, int y): return BinInt(op, x, y);
                case (long x, long y): return BinLong(op, x, y);
                case (float x, float y): return (float)BinDouble(op, x, y, true);
                case (double x, double y): return BinDouble(op, x, y, false);
            }
        }
        catch (DivideByZeroException) { throw Fail("DivideByZeroException"); }
        catch (OverflowException) { throw Fail("OverflowException"); }
        throw Fail($"{op} on {a?.GetType().Name} and {b?.GetType().Name}");
    }

    static int BinInt(ILOpcode op, int x, int y) => op switch
    {
        ILOpcode.add => x + y, ILOpcode.sub => x - y, ILOpcode.mul => x * y,
        ILOpcode.div => y == -1 && x == int.MinValue ? throw Fail("OverflowException") : x / y,
        ILOpcode.div_un => (int)((uint)x / (uint)y),
        ILOpcode.rem => y == -1 ? 0 : x % y,
        ILOpcode.rem_un => (int)((uint)x % (uint)y),
        ILOpcode.and => x & y, ILOpcode.or => x | y, ILOpcode.xor => x ^ y,
        ILOpcode.add_ovf => checked(x + y), ILOpcode.sub_ovf => checked(x - y), ILOpcode.mul_ovf => checked(x * y),
        ILOpcode.add_ovf_un => (int)checked((uint)x + (uint)y), ILOpcode.sub_ovf_un => (int)checked((uint)x - (uint)y), ILOpcode.mul_ovf_un => (int)checked((uint)x * (uint)y),
        _ => throw Fail("int op " + op),
    };

    static long BinLong(ILOpcode op, long x, long y) => op switch
    {
        ILOpcode.add => x + y, ILOpcode.sub => x - y, ILOpcode.mul => x * y,
        ILOpcode.div => y == -1 && x == long.MinValue ? throw Fail("OverflowException") : x / y,
        ILOpcode.div_un => (long)((ulong)x / (ulong)y),
        ILOpcode.rem => y == -1 ? 0 : x % y,
        ILOpcode.rem_un => (long)((ulong)x % (ulong)y),
        ILOpcode.and => x & y, ILOpcode.or => x | y, ILOpcode.xor => x ^ y,
        ILOpcode.add_ovf => checked(x + y), ILOpcode.sub_ovf => checked(x - y), ILOpcode.mul_ovf => checked(x * y),
        ILOpcode.add_ovf_un => (long)checked((ulong)x + (ulong)y), ILOpcode.sub_ovf_un => (long)checked((ulong)x - (ulong)y), ILOpcode.mul_ovf_un => (long)checked((ulong)x * (ulong)y),
        _ => throw Fail("long op " + op),
    };

    static double BinDouble(ILOpcode op, double x, double y, bool single) => op switch
    {
        ILOpcode.add => single ? (float)x + (float)y : x + y,
        ILOpcode.sub => single ? (float)x - (float)y : x - y,
        ILOpcode.mul => single ? (float)x * (float)y : x * y,
        ILOpcode.div => single ? (float)x / (float)y : x / y,
        ILOpcode.rem => single ? (float)x % (float)y : x % y,
        _ => throw Fail("float op " + op),
    };

    static object Shift(ILOpcode op, object? v, object? n)
    {
        if (n is not int s) throw Fail("shift amount");
        switch (v)
        {
            case int i: return op switch { ILOpcode.shl => i << (s & 31), ILOpcode.shr => i >> (s & 31), _ => (int)((uint)i >> (s & 31)) };
            case long l: return op switch { ILOpcode.shl => l << (s & 63), ILOpcode.shr => l >> (s & 63), _ => (long)((ulong)l >> (s & 63)) };
        }
        throw Fail("shift of " + v?.GetType().Name);
    }

    static object Convert(ILOpcode op, object? v)
    {
        bool un = op is ILOpcode.conv_ovf_i1_un or ILOpcode.conv_ovf_u1_un or ILOpcode.conv_ovf_i2_un or ILOpcode.conv_ovf_u2_un or ILOpcode.conv_ovf_i4_un or ILOpcode.conv_ovf_u4_un
            or ILOpcode.conv_ovf_i8_un or ILOpcode.conv_ovf_u8_un or ILOpcode.conv_ovf_i_un or ILOpcode.conv_ovf_u_un or ILOpcode.conv_r_un;
        bool ovf = op is >= ILOpcode.conv_ovf_i1_un and <= ILOpcode.conv_ovf_u_un or >= ILOpcode.conv_ovf_i1 and <= ILOpcode.conv_ovf_u8 or ILOpcode.conv_ovf_i or ILOpcode.conv_ovf_u;
        bool isFloat = v is float or double;
        if (v is not (int or long or float or double)) throw Fail("conversion of " + v?.GetType().Name);
        double d = v switch { float x => x, double x => x, _ => 0 };
        if (isFloat && double.IsNaN(d)) throw Fail("conversion of NaN");
        // (the source as an exact number)
        decimal val = 0;
        if (!isFloat) val = v is int i ? (un || op is ILOpcode.conv_u8 or ILOpcode.conv_u ? (decimal)(uint)i : (decimal)i) : (un ? (decimal)(ulong)(long)v! : (decimal)(long)v!);
        if (op is ILOpcode.conv_r4 or ILOpcode.conv_r8 or ILOpcode.conv_r_un)
        {
            // (to a float from the integer itself: one rounding, as the target's own instruction does)
            if (isFloat) return op == ILOpcode.conv_r4 ? (float)d : d;
            bool uns = op == ILOpcode.conv_r_un;
            if (v is int ci) return op == ILOpcode.conv_r4 ? (uns ? (float)(uint)ci : (float)ci) : (uns ? (double)(uint)ci : (double)ci);
            long cl = (long)v!;
            return op == ILOpcode.conv_r4 ? (uns ? (float)(ulong)cl : (float)cl) : (uns ? (double)(ulong)cl : (double)cl);
        }
        if (isFloat)
        {
            double t = Math.Truncate(d);
            // (out of the target's range the result is not defined by ECMA-335: not modelled)
            if (Math.Abs(t) >= 9.2233720368547758E+18) throw Fail("float out of range");
            val = (decimal)t;
        }
        (decimal lo, decimal hi, bool wide) = op switch
        {
            ILOpcode.conv_i1 or ILOpcode.conv_ovf_i1 or ILOpcode.conv_ovf_i1_un => ((decimal)sbyte.MinValue, (decimal)sbyte.MaxValue, false),
            ILOpcode.conv_u1 or ILOpcode.conv_ovf_u1 or ILOpcode.conv_ovf_u1_un => (0m, (decimal)byte.MaxValue, false),
            ILOpcode.conv_i2 or ILOpcode.conv_ovf_i2 or ILOpcode.conv_ovf_i2_un => ((decimal)short.MinValue, (decimal)short.MaxValue, false),
            ILOpcode.conv_u2 or ILOpcode.conv_ovf_u2 or ILOpcode.conv_ovf_u2_un => (0m, (decimal)ushort.MaxValue, false),
            ILOpcode.conv_i4 or ILOpcode.conv_i or ILOpcode.conv_ovf_i4 or ILOpcode.conv_ovf_i4_un or ILOpcode.conv_ovf_i or ILOpcode.conv_ovf_i_un => ((decimal)int.MinValue, (decimal)int.MaxValue, false),
            ILOpcode.conv_u4 or ILOpcode.conv_u or ILOpcode.conv_ovf_u4 or ILOpcode.conv_ovf_u4_un or ILOpcode.conv_ovf_u or ILOpcode.conv_ovf_u_un => (0m, (decimal)uint.MaxValue, false),
            ILOpcode.conv_i8 or ILOpcode.conv_ovf_i8 or ILOpcode.conv_ovf_i8_un => ((decimal)long.MinValue, (decimal)long.MaxValue, true),
            _ => (0m, (decimal)ulong.MaxValue, true),
        };
        if (val < lo || val > hi)
        {
            if (ovf || isFloat) throw Fail("OverflowException");
            // (a plain conversion truncates the two's complement bits)
            long bits = v is int vi ? vi : (long)v!;
            return op switch
            {
                ILOpcode.conv_i1 => (int)(sbyte)bits, ILOpcode.conv_u1 => (int)(byte)bits, ILOpcode.conv_i2 => (int)(short)bits, ILOpcode.conv_u2 => (int)(ushort)bits,
                ILOpcode.conv_i8 or ILOpcode.conv_u8 => bits,
                _ => (int)bits,
            };
        }
        if (wide) return val < 0 ? (long)val : unchecked((long)(ulong)val);
        return val > int.MaxValue ? unchecked((int)(uint)val) : (int)val;
    }
}
