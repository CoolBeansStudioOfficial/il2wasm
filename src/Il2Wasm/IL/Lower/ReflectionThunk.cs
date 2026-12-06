#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Internal.IL;
using Internal.IL.Stubs;
using Internal.Text;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Lower;

/// <summary>The call a reflection record makes for a member, as a method of IL: (target: object, args: object[]) -> object.
/// Made like an [UnsafeAccessor]'s body (UnsafeAccessors.cs), so it is imported, planned and lowered as any method: the
/// reference counts, the stores' kinds and the exceptions are the program's own. A field's thunk reads when args is null
/// (the value boxed) and otherwise writes args[0]; a constructor's makes the object (or runs on the target given, a class
/// constructed uninitialized); a literal field's is its constant.</summary>
sealed class ReflectionThunk : ILStubMethod
{
    public enum Kind { Field, Literal, Ctor, Method }

    readonly TypeDesc _owner;
    readonly MethodSignature _sig;
    public readonly Kind What;
    public readonly FieldDesc? Field;
    public readonly MethodDesc? Ctor;

    ReflectionThunk(Kind what, TypeDesc owner, FieldDesc? field, MethodDesc? ctor)
    {
        What = what; _owner = owner; Field = field; Ctor = ctor;
        var ctx = owner.Context;
        var obj = ctx.GetWellKnownType(WellKnownType.Object);
        _sig = new MethodSignature(MethodSignatureFlags.Static, 0, obj, [obj, obj.MakeArrayType()]);
    }

    // (one per member in a context: the rounds of a compilation share them, so a round's seeds name the next round's methods)
    sealed class Made { public readonly Dictionary<object, ReflectionThunk> ByMember = new(); }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeSystemContext, Made> s_made = new();

    public static ReflectionThunk ForField(FieldDesc f)
    {
        var made = s_made.GetOrCreateValue(f.Context);
        lock (made) { if (!made.ByMember.TryGetValue(f, out var t)) made.ByMember[f] = t = new(f.IsLiteral ? Kind.Literal : Kind.Field, f.OwningType, f, null); return t; }
    }

    public static ReflectionThunk ForMethod(MethodDesc m)
    {
        var made = s_made.GetOrCreateValue(m.Context);
        lock (made) { if (!made.ByMember.TryGetValue(m, out var t)) made.ByMember[m] = t = new(Kind.Method, m.OwningType, null, m); return t; }
    }

    public static ReflectionThunk ForCtor(MethodDesc c)
    {
        var made = s_made.GetOrCreateValue(c.Context);
        lock (made) { if (!made.ByMember.TryGetValue(c, out var t)) made.ByMember[c] = t = new(Kind.Ctor, c.OwningType, null, c); return t; }
    }

    public override TypeSystemContext Context => _owner.Context;
    public override TypeDesc OwningType => _owner;
    public override MethodSignature Signature => _sig;
    public override Utf8Span Name => "reflect"u8;
    protected internal override int ClassCode => 1226939381;
    protected internal override int CompareToImpl(MethodDesc other, TypeSystemComparer comparer)
    {
        var o = (ReflectionThunk)other;
        if (What != o.What) return What.CompareTo(o.What);
        return Field != null ? comparer.Compare(Field, o.Field!) : comparer.Compare(Ctor!, o.Ctor!);
    }
    public override string DiagnosticName => ToString();
    public override string ToString() => What switch { Kind.Ctor or Kind.Method => "reflect " + Ctor, _ => "reflect " + Field };

    /// <summary>A field the thunk can reach: not a pointer, a function pointer or a ref-like value (which no object can
    /// box), nor an open generic's.</summary>
    public static bool CanAccess(FieldDesc f)
    {
        var t = f.FieldType;
        if (t.IsPointer || t.IsFunctionPointer || t.IsByRef || t is DefType { IsByRefLike: true } || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return false;
        if (f.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || f.OwningType is DefType { IsByRefLike: true }) return false;
        return true;
    }

    public override MethodIL EmitIL()
    {
        var e = new ILEmitter();
        var c = e.NewCodeStream();
        switch (What)
        {
            case Kind.Field: Field_(e, c, Field!); break;
            case Kind.Literal: Literal(e, c, Field!); break;
            case Kind.Method: Method_(e, c, Ctor!); break;
            default: Ctor_(e, c, Ctor!); break;
        }
        return e.Link(this);
    }

    static void LoadArg(ILEmitter e, ILCodeStream c, int i, TypeDesc t)
    {
        c.EmitLdArg(1); c.EmitLdc(i); c.Emit(ILOpcode.ldelem_ref);
        if (t.IsValueType) c.Emit(ILOpcode.unbox_any, e.NewToken(t));
        // (a parameter of shared canonical code, IEnumerable<__Canon>: the binder checked the argument against the exact type the method was made over)
        else if (!t.IsObject && !t.IsCanonicalSubtype(CanonicalFormKind.Any)) c.Emit(ILOpcode.castclass, e.NewToken(t));
    }

    /// <summary>The target on the stack: a class's object, a struct's box (its data's address).</summary>
    static void Target(ILEmitter e, ILCodeStream c, TypeDesc owner)
    {
        c.EmitLdArg(0);
        // (a Nullable<T>'s box is a T's, or null: the value is unboxed into a copy and its address is the target)
        if (owner.IsNullable) { var tmp = e.NewLocal(owner); c.Emit(ILOpcode.unbox_any, e.NewToken(owner)); c.EmitStLoc(tmp); c.EmitLdLoca(tmp); }
        else if (owner.IsValueType) c.Emit(ILOpcode.unbox, e.NewToken(owner));
        else if (!owner.IsObject) c.Emit(ILOpcode.castclass, e.NewToken(owner));
    }

    static void Field_(ILEmitter e, ILCodeStream c, FieldDesc f)
    {
        var ft = f.FieldType;
        // (a static field of a template: the block of statics of the instance the target names, not the template's own)
        bool shared = f.IsStatic && !f.IsThreadStatic && Il2Wasm.IL.Types.IlContext.IsCanonTemplate(f.OwningType) && f.OwningType.Context.SystemModule.GetType("Il2Wasm.Runtime"u8, "DynTypes"u8, throwIfNotFound: false) != null;
        void StaticAddress()
        {
            var dyn = f.OwningType.Context.SystemModule.GetType("Il2Wasm.Runtime"u8, "DynTypes"u8);
            c.EmitLdArg(0);
            c.EmitLdc(f.Offset.AsInt);
            c.EmitLdc(Il2Wasm.IL.Ir.Kinds.Of(ft) == Il2Wasm.IL.Ir.VK.Ref || Il2Wasm.IL.Ir.Kinds.Of(ft) == Il2Wasm.IL.Ir.VK.Struct && Il2Wasm.IL.Ir.Kinds.Counted(ft) ? 1 : 0);
            c.Emit(ILOpcode.call, e.NewToken(dyn.GetMethods().First(x => x.GetName() == "StaticFieldAddress")));
            c.Emit(ILOpcode.conv_u);
        }
        var write = e.NewCodeLabel();
        c.EmitLdArg(1);
        c.Emit(ILOpcode.brtrue, write);
        // read
        if (shared) { StaticAddress(); c.Emit(ILOpcode.ldobj, e.NewToken(ft)); }
        else if (f.IsStatic) c.Emit(ILOpcode.ldsfld, e.NewToken(f));
        else { Target(e, c, f.OwningType); c.Emit(ILOpcode.ldfld, e.NewToken(f)); }
        if (ft.IsValueType) c.Emit(ILOpcode.box, e.NewToken(ft));
        c.Emit(ILOpcode.ret);
        // write
        c.EmitLabel(write);
        if (shared) StaticAddress();
        else if (!f.IsStatic) Target(e, c, f.OwningType);
        if (ft.IsValueType)
        {
            // (null into a value-type field: the type's default, as .NET does)
            var have = e.NewCodeLabel(); var done = e.NewCodeLabel();
            var tmp = e.NewLocal(ft);
            c.EmitLdArg(1); c.EmitLdc(0); c.Emit(ILOpcode.ldelem_ref);
            c.Emit(ILOpcode.brtrue, have);
            c.EmitLdLoca(tmp); c.Emit(ILOpcode.initobj, e.NewToken(ft)); c.EmitLdLoc(tmp);
            c.Emit(ILOpcode.br, done);
            c.EmitLabel(have);
            LoadArg(e, c, 0, ft);
            c.EmitLabel(done);
        }
        else LoadArg(e, c, 0, ft);
        if (shared) c.Emit(ILOpcode.stobj, e.NewToken(ft));
        else c.Emit(f.IsStatic ? ILOpcode.stsfld : ILOpcode.stfld, e.NewToken(f));
        c.Emit(ILOpcode.ldnull);
        c.Emit(ILOpcode.ret);
    }

    static void Literal(ILEmitter e, ILCodeStream c, FieldDesc f)
    {
        var ft = f.FieldType;
        var cv = ConstantOf((EcmaField)f.GetTypicalFieldDefinition());
        if (cv == null) { c.Emit(ILOpcode.ldnull); c.Emit(ILOpcode.ret); return; }
        var (code, value) = cv.Value;
        switch (code)
        {
            case ConstantTypeCode.Boolean: c.EmitLdc((bool)value ? 1 : 0); break;
            case ConstantTypeCode.Char: c.EmitLdc((char)value); break;
            case ConstantTypeCode.SByte: c.EmitLdc((sbyte)value); break;
            case ConstantTypeCode.Byte: c.EmitLdc((byte)value); break;
            case ConstantTypeCode.Int16: c.EmitLdc((short)value); break;
            case ConstantTypeCode.UInt16: c.EmitLdc((ushort)value); break;
            case ConstantTypeCode.Int32: c.EmitLdc((int)value); break;
            case ConstantTypeCode.UInt32: c.EmitLdc(unchecked((int)(uint)value)); break;
            case ConstantTypeCode.Int64: c.EmitLdcI8((long)value); break;
            case ConstantTypeCode.UInt64: c.EmitLdcI8(unchecked((long)(ulong)value)); break;
            case ConstantTypeCode.Single: c.EmitLdcR4((float)value); break;
            case ConstantTypeCode.Double: c.EmitLdcR8((double)value); break;
            case ConstantTypeCode.String: c.Emit(ILOpcode.ldstr, e.NewToken((string)value)); break;
            default: c.Emit(ILOpcode.ldnull); break;
        }
        // (a constant of an enum type is boxed as the enum; a string or null is itself)
        if (code is not (ConstantTypeCode.String or ConstantTypeCode.NullReference)) c.Emit(ILOpcode.box, e.NewToken(ft));
        c.Emit(ILOpcode.ret);
    }

    /// <summary>A literal field's constant (its type code and value), null when it has none.</summary>
    public static (ConstantTypeCode Code, object Value)? ConstantOf(EcmaField f)
    {
        var md = f.MetadataReader;
        var h = md.GetFieldDefinition(f.Handle).GetDefaultValue();
        if (h.IsNil) return null;
        var k = md.GetConstant(h);
        var r = md.GetBlobReader(k.Value);
        return (k.TypeCode, k.TypeCode == ConstantTypeCode.NullReference ? null! : r.ReadConstant(k.TypeCode)!);
    }

    /// <summary>A method's call: the target, the arguments unboxed from the array (a by-ref value's box is passed by
    /// address and written in place; a by-ref reference through a local, stored back into the array), the result boxed.</summary>
    static void Method_(ILEmitter e, ILCodeStream c, MethodDesc m)
    {
        var sig = m.Signature;
        var owner = m.OwningType;
        if (!sig.IsStatic) Target(e, c, owner);
        var back = LoadArgs(e, c, sig);
        // (a static method of a template runs for the instance its caller names: the thunk's target is that instance's Type)
        if (sig.IsStatic && !m.HasInstantiation && Il2Wasm.IL.Types.IlContext.IsCanonTemplate(owner) && owner.Context.SystemModule.GetType("Il2Wasm.Runtime"u8, "DynTypes"u8, throwIfNotFound: false) is { } dyn)
        {
            c.EmitLdArg(0);
            c.Emit(ILOpcode.call, e.NewToken(dyn.GetMethods().First(x => x.GetName() == "SetContext")));
        }
        c.Emit(!sig.IsStatic && !owner.IsValueType ? ILOpcode.callvirt : ILOpcode.call, e.NewToken(m));
        var rt = sig.ReturnType;
        if (rt.IsVoid) c.Emit(ILOpcode.ldnull);
        else if (rt.IsValueType) c.Emit(ILOpcode.box, e.NewToken(rt));
        StoreBack(c, back);
        c.Emit(ILOpcode.ret);
    }

    /// <summary>The arguments unboxed from the array (a by-ref value's box is passed by address and written in place; a
    /// by-ref reference through a local, which StoreBack stores into the array after the call).</summary>
    static List<(int Index, Internal.IL.Stubs.ILLocalVariable Local)> LoadArgs(ILEmitter e, ILCodeStream c, MethodSignature sig)
    {
        var back = new List<(int Index, Internal.IL.Stubs.ILLocalVariable Local)>();
        for (int i = 0; i < sig.Length; i++)
        {
            if (sig[i] is not ByRefType br) { LoadArg(e, c, i, sig[i]); continue; }
            var et = br.ParameterType;
            if (et.IsValueType) { c.EmitLdArg(1); c.EmitLdc(i); c.Emit(ILOpcode.ldelem_ref); c.Emit(ILOpcode.unbox, e.NewToken(et)); continue; }
            var local = e.NewLocal(et);
            LoadArg(e, c, i, et);
            c.EmitStLoc(local);
            c.EmitLdLoca(local);
            back.Add((i, local));
        }
        return back;
    }

    static void StoreBack(ILCodeStream c, List<(int Index, Internal.IL.Stubs.ILLocalVariable Local)> back)
    {
        foreach (var (i, local) in back) { c.EmitLdArg(1); c.EmitLdc(i); c.EmitLdLoc(local); c.Emit(ILOpcode.stelem_ref); }
    }

    static void Ctor_(ILEmitter e, ILCodeStream c, MethodDesc ctor)
    {
        var t = ctor.OwningType;
        var sig = ctor.Signature;
        if (!t.IsValueType && !t.IsString)
        {
            // (a target: the constructor runs on that object, as Godot's script instances are made)
            var fresh = e.NewCodeLabel();
            c.EmitLdArg(0);
            c.Emit(ILOpcode.brfalse, fresh);
            Target(e, c, t);
            var onTarget = LoadArgs(e, c, sig);
            c.Emit(ILOpcode.call, e.NewToken(ctor));
            StoreBack(c, onTarget);
            c.EmitLdArg(0);
            c.Emit(ILOpcode.ret);
            c.EmitLabel(fresh);
        }
        var back = LoadArgs(e, c, sig);
        c.Emit(ILOpcode.newobj, e.NewToken(ctor));
        if (t.IsValueType) c.Emit(ILOpcode.box, e.NewToken(t));
        StoreBack(c, back);
        c.Emit(ILOpcode.ret);
    }
}
