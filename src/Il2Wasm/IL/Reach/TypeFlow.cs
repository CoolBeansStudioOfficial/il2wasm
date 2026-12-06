#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using System.Reflection.Metadata;

// The type flow follows the trimming analysis of ILLink and NativeAOT (dotnet/runtime src/tools/illink/src/ILLink.Shared/TrimAnalysis: HandleCallAction,
// IntrinsicId; src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/Dataflow; MIT, (c) .NET Foundation and Contributors): the reflection intrinsics
// (GetField/GetMethod/... with their names and binding flags, GetNestedType, GetMember, Type.GetType("name"), Type.BaseType, Enum.GetValues,
// Activator), DynamicallyAccessedMembers on parameters, receivers, fields, returns and generic parameters. il2wasm's code, written to that design;
// where it differs: a call it cannot follow warns and keeps the members of the types the program constructs, where ILLink keeps nothing.
namespace Il2Wasm.IL.Reach;

/// <summary>What a reflection query asks for (SPEC 6.6): a kind of member.</summary>
public enum QKind : byte { Field, Property, Method, Ctor, Event, Member, Nested, Array }

/// <summary>A reflection query resolved to a type: the members of Target (null: not known, any type the program
/// constructs) of this kind, the name asked for (null: any name) and the binding scope (Scope: bits 4 instance, 8
/// static, 16 public, 32 non-public, as BindingFlags); Arity: the parameter count of the constructors asked for (-1: any).</summary>
public readonly record struct MemberQuery(TypeDesc? Target, QKind Kind, string? Name, int Scope, int Arity = -1);

/// <summary>A place a Type object can be held: a parameter (method, argument index; the receiver is 0), a method's
/// return (index -1) or a field (-2).</summary>
public readonly record struct FlowLoc(object Owner, int Slot);

/// <summary>The Type objects a value can be (the trimming analysis' dataflow, over Type values only): types the code
/// names (typeof), the places it comes from (parameters, fields, returns: filled in by the whole-program solve), the
/// static types of objects whose GetType() it is, or unknown (anything).</summary>
public sealed class FlowExpr
{
    public readonly HashSet<TypeDesc> Types = [];
    public readonly HashSet<FlowLoc> Locs = [];
    public readonly HashSet<TypeDesc> Instances = [];
    /// <summary>Type.BaseType of these (ILLink's Type_get_BaseType: the base types of the types the receiver can be).</summary>
    public readonly List<FlowExpr> BaseOf = [];
    /// <summary>Type.MakeGenericType of these (ILLink's Type_MakeGenericType: the definition and the arguments, each a flow).</summary>
    public readonly List<FlowMake> Makes = [];
    /// <summary>Type.GetInterface(name) and an element of GetInterfaces() of these (ILLink: the interfaces of the types the receiver can be).</summary>
    public readonly List<(FlowExpr Receiver, string? Name)> Interfaces = [];
    /// <summary>Objects of a call's argument (TypeDescriptor.GetProperties(object)): the types the type sets say the argument has at that call, else its static type's cone.</summary>
    public readonly List<(MethodDesc Caller, Node Node)> ObjectRefs = [];
    public bool Unknown;
    public static readonly FlowExpr UnknownExpr = new() { Unknown = true };
    public void Add(FlowExpr o)
    {
        Types.UnionWith(o.Types); Locs.UnionWith(o.Locs); Instances.UnionWith(o.Instances); Unknown |= o.Unknown;
        foreach (var b in o.BaseOf) if (!BaseOf.Contains(b)) BaseOf.Add(b);
        foreach (var k in o.Makes) if (!Makes.Contains(k)) Makes.Add(k);
        foreach (var k in o.Interfaces) if (!Interfaces.Contains(k)) Interfaces.Add(k);
        foreach (var k in o.ObjectRefs) if (!ObjectRefs.Contains(k)) ObjectRefs.Add(k);
    }
    /// <summary>The places this expression reads, those under a BaseType included.</summary>
    public IEnumerable<FlowLoc> AllLocs() => Locs.Concat(BaseOf.SelectMany(b => b.AllLocs())).Concat(Makes.SelectMany(k => k.AllLocs())).Concat(Interfaces.SelectMany(k => k.Receiver.AllLocs()));
    public bool IsEmpty => !Unknown && Types.Count == 0 && Locs.Count == 0 && Instances.Count == 0 && Makes.Count == 0 && Interfaces.Count == 0 && ObjectRefs.Count == 0;
}

/// <summary>A MethodInfo the code gets from Type.GetMethod(name, flags) of a Type flow (the methods it can be, found when the flow is solved), or
/// does not know.</summary>
public sealed class MethodExpr
{
    public readonly List<(FlowExpr Receiver, string? Name, int Scope)> Sources = [];
    public bool Unknown;
}

/// <summary>MakeGenericType (Def: the Type it is called on; Method null) or MakeGenericMethod (Method: the MethodInfo it is called on) over the
/// arguments the code gives (null: an array the flow cannot follow), where it is (Site) and whether it is in the library.</summary>
public sealed class FlowMake(FlowExpr? def, MethodExpr? method, FlowExpr[]? args, string site, bool lib)
{
    public readonly FlowExpr? Def = def;
    public readonly MethodExpr? Method = method;
    public readonly FlowExpr[]? Args = args;
    public readonly string Site = site;
    public readonly bool Lib = lib;
    public IEnumerable<FlowLoc> AllLocs()
    {
        if (Def != null) foreach (var l in Def.AllLocs()) yield return l;
        if (Method != null) foreach (var src in Method.Sources) foreach (var l in src.Receiver.AllLocs()) yield return l;
        if (Args != null) foreach (var a in Args) foreach (var l in a.AllLocs()) yield return l;
    }
}

/// <summary>A reflection call of the known shapes (Type.GetField, GetMethods, Activator.CreateInstance, ...): its kind,
/// name and scope, and the Type it asks of, with where it is.</summary>
public sealed record FlowSink(QKind Kind, string? Name, int Scope, FlowExpr Receiver, string Site, bool Lib, int Arity = -1, MethodDesc? At = null);

/// <summary>Type flow's facts of one method (built from its first import, with the constants the propagation found).</summary>
public sealed class FlowFacts
{
    public readonly List<(FlowLoc Dst, FlowExpr Src, MethodDesc Caller)> Edges = [];
    public readonly List<FlowSink> Sinks = [];
    public readonly List<TypeDesc> NamedTypes = [];
    public readonly List<FlowMake> Makes = [];
    public bool Any => Edges.Count > 0 || Sinks.Count > 0 || NamedTypes.Count > 0 || Makes.Count > 0;
}

/// <summary>The local part of the type flow: from one method's SSA body, the Type values its reflection calls ask of
/// and the places Type values go.</summary>
sealed class FlowBuilder
{
    readonly Body _body;
    readonly Sccp _s;
    readonly MethodDesc _m;
    readonly Dictionary<Node, FlowExpr> _memo = new();
    readonly HashSet<Node> _active = [];
    Dictionary<long, List<Node>>? _varStores;
    public readonly FlowFacts Facts = new();
    public readonly List<TypeDesc> NamedTypes = [];

    /// <summary>The type of a full name ("Ns.Outer+Inner", with an assembly part after a comma left out) among the
    /// assemblies of the context; null when there is none, or the name is a generic instance, array or by-ref.</summary>
    internal static TypeDesc? FindType(TypeSystemContext ctx, string name)
    {
        int comma = name.IndexOf(',');
        string assembly = comma >= 0 ? name[(comma + 1)..].Trim() : "";
        if (comma >= 0) name = name[..comma].Trim();
        if (name.Length == 0 || name.IndexOfAny(['[', ']', '&', '*']) >= 0) return null;
        if (assembly.Contains(',')) assembly = assembly[..assembly.IndexOf(',')].Trim();
        var parts = name.Split('+');
        int dot = parts[0].LastIndexOf('.');
        string ns = dot < 0 ? "" : parts[0][..dot], first = dot < 0 ? parts[0] : parts[0][(dot + 1)..];
        if (ctx is not Il2Wasm.IL.Types.IlContext ic) return null;
        foreach (var m in ic.Modules.OrderBy(x => x.Assembly.GetName().Name, StringComparer.Ordinal))
        {
            if (assembly.Length > 0 && m.Assembly.GetName().Name != assembly) continue;
            if (m.GetType(System.Text.Encoding.UTF8.GetBytes(ns), System.Text.Encoding.UTF8.GetBytes(first), NotFoundBehavior.ReturnNull) is not MetadataType t) continue;
            for (int i = 1; i < parts.Length && t != null; i++) t = t.GetNestedType(System.Text.Encoding.UTF8.GetBytes(parts[i]));
            if (t != null) return t;
        }
        return null;
    }

    public FlowBuilder(Body body, Sccp s) { _body = body; _s = s; _m = body.Method; }

    static bool IsTypeType(TypeDesc? t) => t is MetadataType { Name: var _ } m && m.GetNamespace() == "System" && m.GetName() is "Type" or "RuntimeType"
        || t is MetadataType m2 && m2.GetNamespace() == "System.Reflection" && m2.GetName() == "TypeInfo";

    public static bool IsTypeObject(TypeDesc t) => IsTypeType(t);

    Dictionary<long, List<Node>> VarStores()
    {
        if (_varStores != null) return _varStores;
        _varStores = new();
        foreach (var b in _body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarSt && n.A.Length > 0)
                {
                    if (!_varStores.TryGetValue(n.I, out var l)) _varStores[n.I] = l = [];
                    l.Add(n.A[0]);
                }
        return _varStores;
    }

    /// <summary>The Type values of a node.</summary>
    public FlowExpr Eval(Node n)
    {
        if (_memo.TryGetValue(n, out var r)) return r;
        if (!_active.Add(n)) return new FlowExpr();   // (a loop: what it adds the rest of the union has)
        // (a chain deeper than any real one is not followed: no deep recursion in the compiler)
        r = _active.Count > 200 ? FlowExpr.UnknownExpr : EvalCore(n);
        _active.Remove(n);
        return _memo[n] = r;
    }

    FlowExpr EvalCore(Node n)
    {
        var v = _s.ValueOf(n);
        if (v.Obj is TypeDesc known && v.State == Val.S.NonNull) return Named(known);
        switch (n.Op)
        {
            case Opc.TypeOf: return n.X is TypeDesc t && n.I == 0 ? Named(t) : FlowExpr.UnknownExpr;
            case Opc.LdNull: return new FlowExpr();
            case Opc.Const: return new FlowExpr();
            // (an element of Type.GetInterfaces(): one of the interfaces of the types the receiver can be)
            case Opc.LdElem when n.A.Length > 0 && n.A[0].Op == Opc.Call && n.A[0].X is MethodDesc gi && gi.GetName() == "GetInterfaces" && !gi.Signature.IsStatic && IsTypeType(gi.OwningType) && n.A[0].A.Length == 1:
            {
                var ie = new FlowExpr();
                ie.Interfaces.Add((Eval(n.A[0].A[0]), null));
                return ie;
            }
            case Opc.Arg: { var e = new FlowExpr(); e.Locs.Add(new FlowLoc(_m, (int)n.I)); return e; }
            case Opc.Phi: { var e = new FlowExpr(); foreach (var a in n.A) e.Add(Eval(a)); return e; }
            case Opc.CastClass: case Opc.IsInst: return n.A.Length > 0 ? Eval(n.A[0]) : FlowExpr.UnknownExpr;
            case Opc.VarLd:
            {
                var e = new FlowExpr();
                if (!VarStores().TryGetValue(n.I, out var stores)) return FlowExpr.UnknownExpr;
                foreach (var st in stores) e.Add(Eval(st));
                return e;
            }
            case Opc.LdFld: case Opc.LdSFld:
                if (n.X is FieldDesc f && IsTypeType(f.FieldType)) { var e = new FlowExpr(); e.Locs.Add(new FlowLoc(f.GetTypicalFieldDefinition() == f ? f : f, -2)); return e; }
                return FlowExpr.UnknownExpr;
            case Opc.Call when n.X is MethodDesc c:
                return EvalCall(n, c);
        }
        return FlowExpr.UnknownExpr;
    }

    static FlowExpr Named(TypeDesc t)
    {
        var e = new FlowExpr();
        if (!t.IsGenericDefinition && t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) e.Unknown = true;
        else e.Types.Add(t);
        return e;
    }

    FlowExpr EvalCall(Node n, MethodDesc c)
    {
        string name = c.GetName();
        var owner = c.OwningType as MetadataType;
        string ons = owner?.GetNamespace() ?? "", on = owner?.GetName() ?? "";
        if (name == "GetType" && c.Signature.Length == 0 && !c.Signature.IsStatic && ons == "System" && on == "Object" && n.A.Length == 1)
        {
            var e = new FlowExpr();
            var rv = _s.ValueOf(n.A[0]);
            var st = rv.Type ?? n.A[0].Type;
            if (rv.Type != null && rv.State is Val.S.NonNull or Val.S.Typed && rv.Obj == null && !rv.Type.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) e.Types.Add(rv.Type);
            // (an object of static type object can be of any type: not followed, rather than every type the program constructs)
            else if (st == null || st.IsObject || st.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) e.Unknown = true;
            else e.Instances.Add(st);
            return e;
        }
        // (GetTypeInfo, AsType, UnderlyingSystemType: the same Type object)
        if (c.Signature.Length == 0 && !c.Signature.IsStatic && n.A.Length == 1 && name is "AsType" or "get_UnderlyingSystemType" && IsTypeType(owner))
            return Eval(n.A[0]);
        if (name == "GetTypeInfo" && c.Signature.IsStatic && c.Signature.Length == 1 && n.A.Length == 1 && (on is "IntrospectionExtensions" or "RuntimeReflectionExtensions"))
            return Eval(n.A[0]);
        // (Type.GetType("Ns.Name"), a name the code gives: the type of that name in the program's assemblies and the framework)
        if (name == "GetType" && c.Signature.IsStatic && ons == "System" && on == "Type" && c.Signature.Length >= 1 && c.Signature[0].IsString && n.A.Length >= 1 && StringArg(n, 0) is { } tn)
        {
            if (FindType(c.Context, tn) is { } found) { NamedTypes.Add(found); return Named(found); }
            return new FlowExpr();   // (no such type: null)
        }
        if (name == "GetInterface" && !c.Signature.IsStatic && IsTypeType(owner) && n.A.Length >= 2 && c.Signature.Length >= 1 && c.Signature[0].IsString)
        {
            var ie = new FlowExpr();
            ie.Interfaces.Add((Eval(n.A[0]), StringArg(n, 1)));
            return ie;
        }
        if (name == "MakeGenericType" && !c.Signature.IsStatic && IsTypeType(owner) && n.A.Length == 2)
        {
            var me = new FlowExpr();
            me.Makes.Add(MakeOf(n, c));
            return me;
        }
        if (name == "get_BaseType" && !c.Signature.IsStatic && IsTypeType(owner) && n.A.Length == 1)
        {
            var be = new FlowExpr();
            be.BaseOf.Add(Eval(n.A[0]));
            return be;
        }
        if (IsTypeType(c.Signature.ReturnType) && (CallKind)n.Sub == CallKind.Direct && !ProgramFacts.Opaque(c))
        {
            var e = new FlowExpr();
            e.Locs.Add(new FlowLoc(c, -1));
            return e;
        }
        return FlowExpr.UnknownExpr;
    }

    readonly Dictionary<Node, FlowMake> _makes = new();

    /// <summary>The MakeGenericType call of a node (one object for the call, whoever asks).</summary>
    FlowMake MakeOf(Node n, MethodDesc c)
    {
        if (!_makes.TryGetValue(n, out var mk))
        {
            _makes[n] = mk = new FlowMake(Eval(n.A[0]), null, ArrayElems(n.A[1]), Site(n, c), Lib);
            Facts.Makes.Add(mk);
        }
        return mk;
    }

    /// <summary>The elements of an array made in place (new Type[n] and its stores of constant indexes): a flow each; null when it is made
    /// otherwise (a parameter, a field, Type.EmptyTypes) or an element is not stored here.</summary>
    /// <summary>The node a local read stands for when the local is stored once.</summary>
    Node Origin(Node n)
    {
        for (int i = 0; i < 8 && n.Op == Opc.VarLd && VarStores().TryGetValue(n.I, out var st) && st.Count == 1; i++) n = st[0];
        return n;
    }

    FlowExpr[]? ArrayElems(Node arr)
    {
        if (arr.Op == Opc.LdNull) return [];
        if (arr.Op == Opc.VarLd && VarStores().TryGetValue(arr.I, out var vst) && vst.Count == 1) return ArrayElems(vst[0]);
        if (arr.Op != Opc.NewArr || arr.A.Length != 1 || arr.A[0].Op != Opc.Const || arr.A[0].I is < 0 or > 16) return null;
        var r = new FlowExpr?[(int)arr.A[0].I];
        foreach (var b in _body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.StElem && n.A.Length == 3 && Origin(n.A[0]) == arr)
                {
                    if (n.A[1].Op != Opc.Const || n.A[1].I < 0 || n.A[1].I >= r.Length) return null;
                    var e = Eval(n.A[2]);
                    var cur = r[(int)n.A[1].I];
                    if (cur == null) r[(int)n.A[1].I] = e; else cur.Add(e);
                }
        if (r.Any(x => x == null)) return null;
        return r!;
    }

    readonly Dictionary<Node, MethodExpr> _mmemo = new();
    readonly HashSet<Node> _mactive = [];

    /// <summary>The MethodInfo values of a node: those Type.GetMethod(name, flags) gives, through locals, phis and casts.</summary>
    MethodExpr EvalMethod(Node n)
    {
        if (_mmemo.TryGetValue(n, out var r)) return r;
        if (!_mactive.Add(n) || _mactive.Count > 100) return new MethodExpr();
        r = EvalMethodCore(n);
        _mactive.Remove(n);
        return _mmemo[n] = r;
    }

    static MethodExpr UnknownMethod() => new() { Unknown = true };

    MethodExpr EvalMethodCore(Node n)
    {
        switch (n.Op)
        {
            case Opc.LdNull: return new MethodExpr();
            case Opc.Phi: { var e = new MethodExpr(); foreach (var a in n.A) Merge(e, EvalMethod(a)); return e; }
            case Opc.CastClass: case Opc.IsInst: return n.A.Length > 0 ? EvalMethod(n.A[0]) : UnknownMethod();
            case Opc.VarLd:
            {
                var e = new MethodExpr();
                if (!VarStores().TryGetValue(n.I, out var stores)) return UnknownMethod();
                foreach (var st in stores) Merge(e, EvalMethod(st));
                return e;
            }
            case Opc.Call when n.X is MethodDesc c && c.GetName() == "GetMethod" && !c.Signature.IsStatic && IsTypeType(c.OwningType) && c.Signature.Length > 0 && c.Signature[0].IsString && n.A.Length >= 2:
            {
                var e = new MethodExpr();
                e.Sources.Add((Eval(n.A[0]), StringArg(n, 1), ScopeOfCall(n, c, 1, DefaultScope)));
                return e;
            }
        }
        return UnknownMethod();
    }

    static void Merge(MethodExpr d, MethodExpr s) { d.Sources.AddRange(s.Sources); d.Unknown |= s.Unknown; }

    // -------------------------------------------------------------------------------------------------- queries

    const int IgnoreCase = 1, Instance = 4, Static = 8, Public = 16, NonPublic = 32;
    const int DefaultScope = Instance | Static | Public;

    /// <summary>The flow facts of the body: the places Type values go and the reflection calls that ask of them.</summary>
    public FlowFacts Build()
    {
        foreach (var b in _s.ExecutableBlocks)
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.Call when n.X is MethodDesc c:
                        CallFacts(n, c);
                        break;
                    case Opc.NewObj when n.X is MethodDesc ctor:
                        Args(n, ctor, 1);
                        break;
                    case Opc.StFld or Opc.StSFld when n.X is FieldDesc sf && IsTypeType(sf.FieldType):
                        Facts.Edges.Add((new FlowLoc(sf, -2), Eval(n.A[^1]), _m));
                        break;
                    case Opc.Ret when n.A.Length > 0 && IsTypeType(_m.Signature.ReturnType):
                        Facts.Edges.Add((new FlowLoc(_m, -1), Eval(n.A[0]), _m));
                        break;
                }
            }
        Facts.NamedTypes.AddRange(NamedTypes);
        return Facts;
    }

    /// <summary>The Type values passed to a callee's parameters: edges to its parameter places (an argument for a Type
    /// parameter; for an object parameter only a Type the code names or makes with GetType).</summary>
    void Args(Node n, MethodDesc c, int first)
    {
        var sig = c.Signature;
        for (int j = 0; j < sig.Length && j < n.A.Length; j++)
        {
            var pt = sig[j];
            int raw = j + first;
            if (IsTypeType(pt)) Facts.Edges.Add((new FlowLoc(c, raw), Eval(n.A[j]), _m));
        }
    }

    void CallFacts(Node n, MethodDesc c)
    {
        var sig = c.Signature;
        int off = sig.IsStatic ? 0 : 1;
        // (every Type argument goes to its parameter, a Type receiver to the callee's `this`)
        // (Activator.CreateInstance(Type) and (Type, bool) are served by the activation switch, not by records)
        bool activation = c.Signature.IsStatic && c.OwningType is MetadataType { Name: var _ } ao && ao.GetName() == "Activator" && ao.GetNamespace() == "System" && c.GetName() == "CreateInstance"
            && sig.Length >= 1 && IsTypeType(sig[0]) && (sig.Length == 1 || sig.Length == 2 && sig[1].IsWellKnownType(WellKnownType.Boolean));
        int skipEdge = Narrowed(n, c);
        for (int j = 0; j < sig.Length && j + off < n.A.Length; j++)
        {
            var pt = sig[j];
            var a = n.A[j + off];
            if (activation || j + off == skipEdge) continue;
            if (IsTypeType(pt)) Facts.Edges.Add((new FlowLoc(c, j + off), Eval(a), _m));
            else if (pt.IsObject && (a.Op == Opc.TypeOf || a.Op == Opc.Call && a.X is MethodDesc gm && gm.GetName() == "GetType" && !gm.Signature.IsStatic))
            {
                var ev = Eval(a);
                if (!ev.Unknown) Facts.Edges.Add((new FlowLoc(c, j + off), ev, _m));
            }
        }
        // (Type.MakeGenericType: made whether or not its result is looked at)
        if (c.GetName() == "MakeGenericType" && !sig.IsStatic && n.A.Length == 2 && IsTypeType(c.OwningType)) MakeOf(n, c);
        // (MethodInfo.MakeGenericMethod: the instantiations of the method it is called on that the arguments name)
        if (c.GetName() == "MakeGenericMethod" && !sig.IsStatic && n.A.Length == 2 && c.OwningType is MetadataType { Name: var _ } mo && mo.GetNamespace() == "System.Reflection" && mo.GetName() is "MethodInfo" or "RuntimeMethodInfo")
            Facts.Makes.Add(new FlowMake(null, EvalMethod(n.A[0]), ArrayElems(n.A[1]), Site(n, c), Lib));
        TypeDescriptorQuery(n, c);
        // (a reflection call of a known shape is a sink; the receiver of another call on a Type goes to the callee's own annotation)
        if (!Sink(n, c) && !sig.IsStatic && n.A.Length > 0 && IsTypeType(c.OwningType)) Facts.Edges.Add((new FlowLoc(c, 0), Eval(n.A[0]), _m));
    }

    /// <summary>The calls ILLink follows more narrowly than the annotation of their Type parameter says (HandleCallAction: Activator.CreateInstance with
    /// arguments, Expression.New, Field, Property, Call): their own sinks, with the names, binding flags and parameter counts they give. Returns the
    /// index of the argument whose annotation edge is then not needed (-1: none).</summary>
    static readonly bool s_noCtorArity = Environment.GetEnvironmentVariable("IL2WASM_NO_CTOR_ARITY") == "1";

    int Narrowed(Node n, MethodDesc c)
    {
        if (c.OwningType is not MetadataType o || !c.Signature.IsStatic) return -1;
        string ons = o.GetNamespace(), on = o.GetName(), name = c.GetName();
        var sig = c.Signature;
        if (ons == "System" && on == "Activator" && name == "CreateInstance" && sig.Length >= 2 && IsTypeType(sig[0]) && n.A.Length == sig.Length && !(sig.Length == 2 && sig[1].IsWellKnownType(WellKnownType.Boolean)))
        {
            // (CreateInstance(Type, params object[]), (Type, object[], object[]), (Type, BindingFlags, Binder, object[], CultureInfo[, object[]]))
            int argsAt = sig.Length <= 3 ? 1 : 3;
            if (!sig[argsAt].IsSzArray) return -1;
            int scope = sig.Length > 3 ? (sig[1] is MetadataType { Name: var _ } bt && bt.GetName() == "BindingFlags" && ConstArg(n, 1) is { } bf ? Instance | ScopeOf(bf) : Instance | Public | NonPublic) : Instance | Public;
            var elems = ArrayElems(n.A[argsAt]);
            Facts.Sinks.Add(new FlowSink(QKind.Ctor, null, scope, Eval(n.A[0]), Site(n, c), Lib, elems?.Length ?? -1));
            return 0;
        }
        if (ons == "System.Linq.Expressions" && on == "Expression")
        {
            if (name == "New" && sig.Length >= 1 && IsTypeType(sig[0]) && n.A.Length == sig.Length)
                Facts.Sinks.Add(new FlowSink(QKind.Ctor, null, Instance | Public | NonPublic, Eval(n.A[0]), Site(n, c), Lib));
            else if (name is "Field" or "Property" && sig.Length == 3 && IsTypeType(sig[1]) && sig[2].IsString && n.A.Length == 3 && StringArg(n, 2) is { } member)
            {
                int scope = n.A[0].Op == Opc.LdNull ? Static | Public | NonPublic : Instance | Static | Public | NonPublic;
                Facts.Sinks.Add(new FlowSink(name == "Field" ? QKind.Field : QKind.Property, member, scope, Eval(n.A[1]), Site(n, c), Lib));
                return 1;
            }
            else if (name == "Call" && sig.Length == 4 && IsTypeType(sig[0]) && sig[1].IsString && n.A.Length == 4 && StringArg(n, 1) is { } method)
            {
                const int scope = Static | Public | NonPublic;
                var recv = Eval(n.A[0]);
                Facts.Sinks.Add(new FlowSink(QKind.Method, method, scope, recv, Site(n, c), Lib));
                // (with type arguments, the generic method over them, as MakeGenericMethod)
                var targs = ArrayElems(n.A[2]);
                if (targs == null || targs.Length > 0)
                {
                    var me = new MethodExpr();
                    me.Sources.Add((recv, method, scope));
                    Facts.Makes.Add(new FlowMake(null, me, targs, Site(n, c), Lib));
                }
                return 0;
            }
        }
        return -1;
    }

    static int ScopeOf(long bf) => (int)(bf & (IgnoreCase | Instance | Static | Public | NonPublic));

    /// <summary>An argument's integer constant (a BindingFlags), when the propagation has one.</summary>
    long? ConstArg(Node n, int i)
    {
        var v = _s.Operand(n, i);
        return v.IsConst ? v.V : null;
    }

    string? StringArg(Node n, int i)
    {
        var a = n.A[i];
        if (a.Op == Opc.LdStr && a.X is string s) return s;
        var v = _s.Operand(n, i);
        return v.Obj as string;
    }

    /// <summary>The binding scope of a call's BindingFlags argument; the default when it has none; -1 when it is not a
    /// constant (any scope).</summary>
    int ScopeOfCall(Node n, MethodDesc c, int off, int dflt)
    {
        var sig = c.Signature;
        for (int j = 0; j < sig.Length; j++)
            if (sig[j] is MetadataType { Name: var _ } pt && pt.GetName() == "BindingFlags" && pt.GetNamespace() == "System.Reflection")
                return ConstArg(n, j + off) is { } v ? ScopeOf(v) : Instance | Static | Public | NonPublic;
        return dflt;
    }

    static readonly Dictionary<string, (QKind Kind, bool Named)> s_typeQueries = new()
    {
        ["GetField"] = (QKind.Field, true), ["GetFields"] = (QKind.Field, false),
        ["GetProperty"] = (QKind.Property, true), ["GetProperties"] = (QKind.Property, false),
        ["GetMethod"] = (QKind.Method, true), ["GetMethods"] = (QKind.Method, false),
        ["GetConstructor"] = (QKind.Ctor, false), ["GetConstructors"] = (QKind.Ctor, false),
        ["GetEvent"] = (QKind.Event, true), ["GetEvents"] = (QKind.Event, false),
        ["GetMember"] = (QKind.Member, true), ["GetMembers"] = (QKind.Member, false),
        ["GetNestedType"] = (QKind.Nested, true), ["GetNestedTypes"] = (QKind.Nested, false),
        ["InvokeMember"] = (QKind.Member, true),
        ["GetDefaultMembers"] = (QKind.Member, false),
    };

    // (the wrappers a program calls: TypeInfo's declared members, RuntimeReflectionExtensions' runtime members)
    static readonly Dictionary<string, (QKind Kind, bool Named, bool Declared)> s_infoQueries = new()
    {
        ["get_DeclaredFields"] = (QKind.Field, false, true), ["GetDeclaredField"] = (QKind.Field, true, true), ["GetRuntimeFields"] = (QKind.Field, false, false), ["GetRuntimeField"] = (QKind.Field, true, false),
        ["get_DeclaredProperties"] = (QKind.Property, false, true), ["GetDeclaredProperty"] = (QKind.Property, true, true), ["GetRuntimeProperties"] = (QKind.Property, false, false), ["GetRuntimeProperty"] = (QKind.Property, true, false),
        ["get_DeclaredMethods"] = (QKind.Method, false, true), ["GetDeclaredMethod"] = (QKind.Method, true, true), ["GetDeclaredMethods"] = (QKind.Method, true, true), ["GetRuntimeMethods"] = (QKind.Method, false, false), ["GetRuntimeMethod"] = (QKind.Method, true, false),
        ["get_DeclaredConstructors"] = (QKind.Ctor, false, true),
        ["get_DeclaredEvents"] = (QKind.Event, false, true), ["GetDeclaredEvent"] = (QKind.Event, true, true), ["GetRuntimeEvents"] = (QKind.Event, false, false), ["GetRuntimeEvent"] = (QKind.Event, true, false),
        ["get_DeclaredMembers"] = (QKind.Member, false, true),
    };

    bool Lib => _m.OwningType is MetadataType lm && lm.Module == lm.Context.SystemModule;
    string Site(Node n, MethodDesc c) => $"{_m} calls {c.OwningType}.{c.GetName()}";

    static readonly bool s_noTypeDescriptor = Environment.GetEnvironmentVariable("IL2WASM_NO_TYPEDESCRIPTOR_PROPERTIES") == "1";

    /// <summary>TypeDescriptor.GetProperties / GetEvents / GetDefaultProperty / GetDefaultEvent of a component or a Type: reflection over the public properties
    /// or events of what the argument is (the component's types from the type sets at the call, or its static type's cone; a Type's from its flow).</summary>
    void TypeDescriptorQuery(Node n, MethodDesc c)
    {
        if (s_noTypeDescriptor || !c.Signature.IsStatic || c.OwningType is not MetadataType { } o || o.GetName() != "TypeDescriptor" || o.GetNamespace() != "System.ComponentModel" || n.A.Length == 0) return;
        var kind = c.GetName() switch { "GetProperties" or "GetDefaultProperty" => QKind.Property, "GetEvents" or "GetDefaultEvent" => QKind.Event, _ => (QKind?)null };
        if (kind is not { } k) return;
        var first = c.Signature[0];
        FlowExpr recv;
        if (IsTypeType(first)) recv = Eval(n.A[0]);
        else if (first.IsObject) { recv = new FlowExpr(); recv.ObjectRefs.Add((_m, n.A[0])); }
        else return;
        Facts.Sinks.Add(new FlowSink(k, null, Instance | Static | Public, recv, Site(n, c), Lib));
    }

    bool Sink(Node n, MethodDesc c)
    {
        if (c.OwningType is not MetadataType owner) return false;
        string ons = owner.GetNamespace(), on = owner.GetName(), name = c.GetName();
        int off = c.Signature.IsStatic ? 0 : 1;
        if (ons == "System" && on == "Type" && !c.Signature.IsStatic && s_typeQueries.TryGetValue(name, out var q) && n.A.Length > 0)
        {
            string? nm = q.Named && c.Signature.Length > 0 && c.Signature[0] is { IsString: true } && n.A.Length > 1 ? StringArg(n, 1) : null;
            if (nm != null && q.Kind == QKind.Member && nm.Contains('*')) nm = null;
            int dflt = q.Kind == QKind.Ctor ? Instance | Public : q.Kind == QKind.Nested ? Public : DefaultScope;
            int scope = name == "InvokeMember" ? ScopeOf(ConstArg(n, 2) ?? (Instance | Static | Public | NonPublic)) : ScopeOfCall(n, c, off, dflt);
            // (GetConstructor(Type[]) and its overloads return a constructor of the parameter count of the array they are given: Type.EmptyTypes,
            // or an array made in place; a call that cannot say asks for any. IL2WASM_NO_CTOR_ARITY=1: any, as before)
            int arity = -1;
            if (q.Kind == QKind.Ctor && name == "GetConstructor" && !s_noCtorArity)
                for (int i = 0; i < c.Signature.Length; i++)
                    if (c.Signature[i] is ArrayType { IsSzArray: true } pat && IsTypeType(pat.ElementType) && n.A.Length > i + off)
                    {
                        var arr = Origin(n.A[i + off]);
                        arity = arr.Op == Opc.LdSFld && arr.X is FieldDesc ef && ef.GetName() == "EmptyTypes" && ef.OwningType is MetadataType { } eo && eo.GetNamespace() == "System" && eo.GetName() == "Type" ? 0 : ArrayElems(n.A[i + off])?.Length ?? -1;
                        break;
                    }
            Facts.Sinks.Add(new FlowSink(q.Kind, nm, scope, Eval(n.A[0]), Site(n, c), Lib, arity, q.Named ? null : _m));
            return true;
        }
        // Enum.GetValues(Type) makes an array of the enum type (ILLink's Enum_GetValues: the array type of each enum the Type can be)
        if (ons == "System" && on == "Enum" && name == "GetValues" && c.Signature.IsStatic && c.Signature.Length == 1 && IsTypeType(c.Signature[0]) && n.A.Length == 1)
        {
            Facts.Sinks.Add(new FlowSink(QKind.Array, null, 0, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        // (Type.GetEnumValues makes the same array, of the enum type it is called on)
        if (ons == "System" && on == "Type" && name == "GetEnumValues" && !c.Signature.IsStatic && c.Signature.Length == 0 && n.A.Length == 1)
        {
            Facts.Sinks.Add(new FlowSink(QKind.Array, null, 0, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        if (ons == "System.Reflection" && on == "TypeInfo" && s_infoQueries.TryGetValue(name, out var iq) && n.A.Length > 0)
        {
            string? nm = iq.Named && n.A.Length > 1 ? StringArg(n, 1) : null;
            Facts.Sinks.Add(new FlowSink(iq.Kind, nm, iq.Kind == QKind.Ctor ? Instance | Static | Public | NonPublic : Instance | Static | Public | NonPublic, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        if (ons == "System.Reflection" && on == "RuntimeReflectionExtensions" && s_infoQueries.TryGetValue(name, out var rq) && n.A.Length > 0)
        {
            string? nm = rq.Named && n.A.Length > 1 ? StringArg(n, 1) : null;
            Facts.Sinks.Add(new FlowSink(rq.Kind, nm, Instance | Static | Public, Eval(n.A[0]), Site(n, c), Lib));
            return true;
        }
        return false;
    }
}

/// <summary>The whole-program part: the places Type values go and the reflection calls, closed over the places.</summary>
public sealed class FlowSolver
{
    readonly List<(FlowLoc Dst, FlowExpr Src, MethodDesc Caller)> _edges = [];
    readonly List<FlowSink> _sinks = [];
    readonly List<FlowMake> _makes = [];
    /// <summary>The generic types and methods the MakeGenericType and MakeGenericMethod calls make (as of the last Resolve), when the
    /// definitions and the arguments can be followed.</summary>
    public readonly List<TypeDesc> MadeTypes = [];
    public readonly List<MethodDesc> MadeMethods = [];
    /// <summary>The generic type definitions a MakeGenericType call can be made on whose arguments cannot be followed (a dependency-injection container
    /// makes `Repo<T>` of the service type's argument): the compiler instantiates each over the reference types the program names as arguments of the
    /// instances of the interfaces and bases of the definition (Lower/OpenGenerics.cs).</summary>
    public readonly HashSet<TypeDesc> OpenDefs = [];
    /// <summary>A MakeGenericType call whose definition cannot be followed either (a Type read from a collection): any generic definition the code names with typeof.</summary>
    public bool OpenUnknownDef;
    /// <summary>A MakeGenericMethod call (outside the core library) is on a MethodInfo the flow cannot follow (one found in a lookup of Type.GetMethods' results, as
    /// Queryable's EnumerableRewriter does): any generic method a record lists may be made, so each is served by shared canonical code.</summary>
    public bool OpenUnknownMethod;
    /// <summary>The generic method definitions a MakeGenericMethod call may be made on whose type arguments cannot be followed: shared canonical code makes them for any reference arguments.</summary>
    public readonly HashSet<MethodDesc> OpenMethodDefs = [];
    /// <summary>The type system's: a generic definition over arguments (null when it is not valid); the generic method definitions a
    /// type has (by name and scope); a generic method definition over arguments.</summary>
    /// <summary>The exact types a value has in a method's body (the type sets), or null when not known.</summary>
    public Func<MethodDesc, Node, IEnumerable<TypeDesc>?> ExactTypes = (_, _) => null;
    /// <summary>The type sets were solved for this round: before that an object's types are not known, and are left to the round that has them.</summary>
    public Func<bool> TypeSetsReady = () => false;
    public Func<TypeDesc, TypeDesc[], TypeDesc?> MakeType = (_, _) => null;
    public Func<TypeDesc, string?, int, IEnumerable<MethodDesc>> GenericMethods = (_, _, _) => [];
    public Func<MethodDesc, TypeDesc[], MethodDesc?> MakeMethod = (_, _) => null;

    public void Add(FlowFacts f) { _edges.AddRange(f.Edges); _sinks.AddRange(f.Sinks); _makes.AddRange(f.Makes); }
    /// <summary>Code that can run makes the array of an enum type by reflection (Enum.GetValues, Type.GetEnumValues).</summary>
    public bool HasEnumArraySinks => _sinks.Any(s => s.Kind == QKind.Array);

    sealed class Value { public readonly HashSet<TypeDesc> Types = []; public readonly HashSet<TypeDesc> Instances = []; public readonly HashSet<TypeDesc> Expanded = []; public readonly HashSet<TypeDesc> Fallback = []; public bool Unknown; }

    /// <summary>The queries of the last Resolve that come only from an object argument whose types the type sets could not give (the cone of its static type): a later round
    /// with the sets does not carry them.</summary>
    public readonly HashSet<MemberQuery> FallbackQueries = [];

    /// <summary>The methods (outside the core library) whose Type query takes no name (GetMembers, GetMethods, not a GetProperty whose name is not known) and asks of a Type the flow cannot follow, in the last Resolve
    /// (Lower/MemberRecords.cs: one marked [RequiresUnreferencedCode] finds framework members by the names its library holds).</summary>
    public readonly HashSet<MethodDesc> UnknownUnnamedSinks = [];

    /// <summary>The queries the flows resolve to. <paramref name="indirect"/>: whether a method is reached other than by
    /// calls the analysis saw (its parameters are then unknown unless annotated). <paramref name="annotated"/>: the
    /// DynamicallyAccessedMembers mask of a place (0: none). <paramref name="derived"/>: the types an object of a
    /// static type can be. <paramref name="warn"/>: where a flow could not be followed.</summary>
    public List<MemberQuery> Resolve(Func<MethodDesc, bool> indirect, Func<FlowLoc, int> annotated, Func<TypeDesc, IEnumerable<TypeDesc>> derivedOf, Action<string> warn)
    {
        // (the types an object of a static type can be: asked once for each)
        var derivedMemo = new Dictionary<TypeDesc, TypeDesc[]>();
        IEnumerable<TypeDesc> derived(TypeDesc st) => derivedMemo.TryGetValue(st, out var d) ? d : derivedMemo[st] = [.. derivedOf(st)];
        var annotatedMemo = new Dictionary<FlowLoc, int>();
        var annotatedFn = annotated;
        annotated = l => annotatedMemo.TryGetValue(l, out var m) ? m : annotatedMemo[l] = annotatedFn(l);
        var values = new Dictionary<FlowLoc, Value>();
        Value Of(FlowLoc l)
        {
            if (!values.TryGetValue(l, out var v))
            {
                values[l] = v = new Value();
                // (a parameter of a method reached other than by the calls seen: unknown, unless the annotation promises its callers)
                if (l.Slot >= 0 && l.Owner is MethodDesc m && indirect(m) && annotated(l) == 0) v.Unknown = true;
            }
            return v;
        }
        // (the closure: a place holds what its edges bring; an edge is looked at again when a place it reads changes)
        var readers = new Dictionary<FlowLoc, List<int>>();
        for (int i = 0; i < _edges.Count; i++)
            foreach (var l in _edges[i].Src.AllLocs())
            {
                if (!readers.TryGetValue(l, out var rl)) readers[l] = rl = [];
                rl.Add(i);
            }
        var queue = new Queue<int>(Enumerable.Range(0, _edges.Count));
        var queued = new bool[_edges.Count];
        Array.Fill(queued, true);
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            queued[i] = false;
            var (dst, src, _) = _edges[i];
            if (Merge(Of(dst), src, Of, derived) && readers.TryGetValue(dst, out var rs))
                foreach (var j in rs) if (!queued[j]) { queued[j] = true; queue.Enqueue(j); }
        }
        ResolveMakes(Of, derived, warn);
        var result = new List<MemberQuery>();
        var seen = new HashSet<MemberQuery>();
        FallbackQueries.Clear();
        UnknownUnnamedSinks.Clear();
        void Emit(MemberQuery q) { FallbackQueries.Remove(q); if (seen.Add(q)) result.Add(q); }
        void EmitFallback(MemberQuery q) { if (seen.Add(q)) { result.Add(q); FallbackQueries.Add(q); } }
        foreach (var sk in _sinks)
        {
            var tmp = new Value();
            Merge(tmp, sk.Receiver, Of, derived);
            foreach (var t in tmp.Types) Emit(new MemberQuery(t, sk.Kind, sk.Name, sk.Scope, sk.Arity));
            foreach (var t in tmp.Fallback) EmitFallback(new MemberQuery(t, sk.Kind, sk.Name, sk.Scope, sk.Arity));
            if (tmp.Unknown && !sk.Lib)
            {
                warn(sk.Site + ": the Type it asks of cannot be followed; the members of the types the program constructs are kept");
                Emit(new MemberQuery(null, sk.Kind, sk.Name, sk.Scope, sk.Arity));
                if (sk.Name == null && sk.At != null) UnknownUnnamedSinks.Add(sk.At);
            }
        }
        // (an argument that cannot be followed into a parameter annotated for reflection: where the call is)
        foreach (var (dst, src, caller) in _edges)
        {
            int dm = annotated(dst);
            if (dm == 0 || caller.OwningType is MetadataType cm && cm.Module == cm.Context.SystemModule) continue;
            var tmp = new Value();
            Merge(tmp, src, Of, derived);
            if (!tmp.Unknown) continue;
            warn($"{caller}: an argument for {dst.Owner} cannot be followed, and it is annotated for reflection; the members of the types the program constructs are kept");
            DamQueries(null, dm, Emit);
        }
        // (a place with an annotation: its types keep what it says)
        foreach (var (loc, v) in values)
        {
            int mask = annotated(loc);
            if (mask == 0) continue;
            foreach (var t in v.Types) DamQueries(t, mask, Emit);
            foreach (var t in v.Instances) foreach (var d in derived(t)) DamQueries(d, mask, Emit);
        }
        return result;
    }

    bool Merge(Value d, FlowExpr src, Func<FlowLoc, Value> of, Func<TypeDesc, IEnumerable<TypeDesc>> derived)
    {
        bool ch = false;
        foreach (var mk in src.Makes) ch |= ExpandType(d, mk, of, derived);
        foreach (var t in src.Types) ch |= d.Types.Add(t);
        foreach (var t in src.Instances) ch |= d.Instances.Add(t);
        if (TypeSetsReady())
        foreach (var (caller, node) in src.ObjectRefs)
        {
            if (ExactTypes(caller, node) is { } exact) { if (s_trace) Console.Error.WriteLine($"typedescriptor: {caller} arg {node.Id}: {string.Join(',', exact.Take(12))}"); foreach (var t in exact) ch |= d.Types.Add(t); }
            else if (node.Type is { } st) { if (s_trace) Console.Error.WriteLine($"typedescriptor: {caller} arg {node.Id}: static {st}"); foreach (var t in derived(st)) ch |= d.Fallback.Add(t); }
            else if (!d.Unknown) { d.Unknown = true; ch = true; }
        }
        if (src.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
        foreach (var l in src.Locs)
        {
            var s = of(l);
            if (ReferenceEquals(s, d)) continue;
            foreach (var t in s.Types) ch |= d.Types.Add(t);
            foreach (var t in s.Instances) ch |= d.Instances.Add(t);
            if (s.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
        }
        // (the base types of what a receiver can be)
        foreach (var sub in src.BaseOf)
        {
            var tmp = new Value();
            Merge(tmp, sub, of, derived);
            foreach (var t in tmp.Types) if (t.BaseType is { } bt) ch |= d.Types.Add(bt);
            if (tmp.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
        }
        // (the interfaces of what a receiver can be)
        foreach (var (recv, iname) in src.Interfaces)
        {
            var tmp = new Value();
            Merge(tmp, recv, of, derived);
            if (tmp.Unknown && !d.Unknown) { d.Unknown = true; ch = true; }
            foreach (var t in tmp.Types.Concat(tmp.Instances.SelectMany(st => derived(st))))
                foreach (var it in t.RuntimeInterfaces)
                    if (iname == null || InterfaceNamed(it, iname)) ch |= d.Types.Add(it);
        }
        // (the objects' types: the types an object of the static type can be, added to the types themselves)
        if (d.Instances.Count > d.Expanded.Count)
            foreach (var st in d.Instances.ToList())
                if (d.Expanded.Add(st))
                    foreach (var t in derived(st)) ch |= d.Types.Add(t);
        return ch;
    }

    /// <summary>Whether Type.GetInterface(name) finds the interface: by its full name (a name with a dot) or its name, as a mangled generic name.</summary>
    static bool InterfaceNamed(TypeDesc it, string name)
    {
        if (it is not MetadataType m) return false;
        var def = (MetadataType)m.GetTypeDefinition();
        string simple = def.GetName(), full = def.GetNamespace().Length > 0 ? def.GetNamespace() + "." + simple : simple;
        return string.Equals(name.Contains('.') ? full : simple, name, StringComparison.OrdinalIgnoreCase) || name == simple || name == full;
    }

    /// <summary>The types a MakeGenericType call can make, added to d: each generic definition the receiver can be over each combination
    /// of the arguments (as many as 64), as ILLink follows typeof(Foo&lt;&gt;).MakeGenericType(typeof(X)); not followed: d is unknown.</summary>
    bool ExpandType(Value d, FlowMake mk, Func<FlowLoc, Value> of, Func<TypeDesc, IEnumerable<TypeDesc>> derived)
    {
        bool ch = false;
        var defs = new Value();
        Merge(defs, mk.Def!, of, derived);
        var args = ArgValues(mk.Args, of, derived);
        if (defs.Unknown || args == null) { if (!d.Unknown) { d.Unknown = true; ch = true; } }
        if (args == null) return ch;
        foreach (var def in defs.Types)
        {
            if (!def.IsGenericDefinition || def.Instantiation.Length != args.Count) continue;
            foreach (var combo in Combos(args))
                if (MakeType(def, combo) is { } made) ch |= d.Types.Add(made);
        }
        return ch;
    }

    /// <summary>The values of the arguments of a Make call; null when the array is not followed or an argument is unknown.</summary>
    List<Value>? ArgValues(FlowExpr[]? args, Func<FlowLoc, Value> of, Func<TypeDesc, IEnumerable<TypeDesc>> derived)
    {
        if (args == null) return null;
        var r = new List<Value>();
        foreach (var a in args)
        {
            var v = new Value();
            Merge(v, a, of, derived);
            if (v.Unknown) return null;
            r.Add(v);
        }
        return r;
    }

    static IEnumerable<TypeDesc[]> Combos(List<Value> args)
    {
        var sets = args.Select(a => a.Types.Where(t => !t.IsByRef && !t.IsPointer && !t.IsFunctionPointer && !t.IsVoid && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && t is not DefType { IsByRefLike: true }).ToArray()).ToList();
        if (sets.Any(x => x.Length == 0)) yield break;
        var idx = new int[sets.Count];
        for (int made = 0; made < 64; made++)
        {
            yield return [.. sets.Select((x, i) => x[idx[i]])];
            int k = sets.Count - 1;
            while (k >= 0 && ++idx[k] == sets[k].Length) idx[k--] = 0;
            if (k < 0) yield break;
        }
    }

    /// <summary>The Make calls, resolved: the types and the methods they make (MadeTypes, MadeMethods), and where one cannot be followed.</summary>
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_MEMBERS_TRACE") == "1";

    void ResolveMakes(Func<FlowLoc, Value> of, Func<TypeDesc, IEnumerable<TypeDesc>> derived, Action<string> warn)
    {
        MadeTypes.Clear(); MadeMethods.Clear(); OpenDefs.Clear(); OpenMethodDefs.Clear(); OpenUnknownDef = false; OpenUnknownMethod = false;
        var seenT = new HashSet<TypeDesc>(); var seenM = new HashSet<MethodDesc>();
        foreach (var mk in _makes)
        {
            if (s_trace) Console.Error.WriteLine($"make: {mk.Site} method={mk.Method != null} args={(mk.Args == null ? "?" : mk.Args.Length.ToString())}");
            if (mk.Method == null)
            {
                var tmp = new Value();
                var one = new FlowExpr(); one.Makes.Add(mk);
                Merge(tmp, one, of, derived);
                foreach (var t in tmp.Types) if (seenT.Add(t)) MadeTypes.Add(t);
                if (tmp.Unknown && mk.Def != null)
                {
                    var dv = new Value();
                    Merge(dv, mk.Def, of, derived);
                    foreach (var dt in dv.Types) if (dt.IsGenericDefinition && !dt.IsInterface) OpenDefs.Add(dt);
                    if (dv.Unknown) OpenUnknownDef = true;
                }
                if (tmp.Unknown && !mk.Lib) warn(mk.Site + ": the generic type or its arguments cannot be followed; only the instances the program makes exist");
                continue;
            }
            var args = ArgValues(mk.Args, of, derived);
            bool unknown = mk.Method.Unknown || args == null;
            if ((mk.Method.Unknown || mk.Method.Sources.Count == 0) && !mk.Lib) OpenUnknownMethod = true;
            // (the definitions are found even when the arguments cannot be followed: shared canonical code serves them)
            if (true)
                foreach (var (receiver, name, scope) in mk.Method.Sources)
                {
                    var rv = new Value();
                    Merge(rv, receiver, of, derived);
                    unknown |= rv.Unknown;
                    foreach (var t in rv.Types)
                        foreach (var def in GenericMethods(t, name, scope))
                        {
                            if ((unknown || args == null) && name != null && def.Instantiation.Length == (mk.Args?.Length ?? def.Instantiation.Length)) OpenMethodDefs.Add(def); // (a method named by a string: its definition is what the call may be made on)
                            if (args == null || def.Instantiation.Length != args.Count) continue;
                            foreach (var combo in Combos(args))
                                if (MakeMethod(def, combo) is { } made && seenM.Add(made)) MadeMethods.Add(made);
                        }
                }
            if (unknown && !mk.Lib) warn(mk.Site + ": the generic method or its arguments cannot be followed; only the instances the program makes exist");
        }
    }

    /// <summary>DynamicallyAccessedMemberTypes: what a mask keeps.</summary>
    internal static void DamQueries(TypeDesc? t, int mask, Action<MemberQuery> emit)
    {
        const int PI = Instance | Public, NPI = Instance | NonPublic;
        if ((mask & 0x3) != 0) emit(new MemberQuery(t, QKind.Ctor, null, Instance | Public));       // (PublicParameterlessConstructor, PublicConstructors)
        if ((mask & 0x4) != 0) emit(new MemberQuery(t, QKind.Ctor, null, Instance | NonPublic));
        if ((mask & 0x8) != 0) emit(new MemberQuery(t, QKind.Method, null, Instance | Static | Public));
        if ((mask & 0x10) != 0) emit(new MemberQuery(t, QKind.Method, null, Instance | Static | NonPublic));
        if ((mask & 0x20) != 0) emit(new MemberQuery(t, QKind.Field, null, Instance | Static | Public));
        if ((mask & 0x40) != 0) emit(new MemberQuery(t, QKind.Field, null, Instance | Static | NonPublic));
        if ((mask & 0x200) != 0) emit(new MemberQuery(t, QKind.Property, null, Instance | Static | Public));
        if ((mask & 0x400) != 0) emit(new MemberQuery(t, QKind.Property, null, Instance | Static | NonPublic));
        if ((mask & 0x800) != 0) emit(new MemberQuery(t, QKind.Event, null, Instance | Static | Public));
        if ((mask & 0x1000) != 0) emit(new MemberQuery(t, QKind.Event, null, Instance | Static | NonPublic));
        _ = PI; _ = NPI;
    }

    const int Instance = 4, Static = 8, Public = 16, NonPublic = 32;

    /// <summary>DynamicallyAccessedMembers' mask on a method's parameter (slot 0 is the receiver: the method's own
    /// attribute), a return (-1) or a field (-2); 0 when it has none.</summary>
    public static int Annotation(FlowLoc l)
    {
        try
        {
            switch (l.Owner)
            {
                case FieldDesc f when f.GetTypicalFieldDefinition() is EcmaField ef:
                    return MaskOf(ef.Module, ef.MetadataReader.GetFieldDefinition(ef.Handle).GetCustomAttributes());
                case MethodDesc m when m.GetTypicalMethodDefinition() is EcmaMethod em:
                {
                    var md = em.MetadataReader;
                    var def = md.GetMethodDefinition(em.Handle);
                    // (a method's own attribute annotates its receiver; the return and the parameters have their own)
                    if (l.Slot == 0 && !m.Signature.IsStatic) return MaskOf(em.Module, def.GetCustomAttributes());
                    int seq = l.Slot == -1 ? 0 : l.Slot - (m.Signature.IsStatic ? 0 : 1) + 1;
                    if (seq < 0) return 0;
                    foreach (var ph in def.GetParameters())
                    {
                        var p = md.GetParameter(ph);
                        if (p.SequenceNumber == seq) return MaskOf(em.Module, p.GetCustomAttributes());
                    }
                    return 0;
                }
            }
        }
        catch (Exception e) when (e is BadImageFormatException or TypeSystemException) { }
        return 0;
    }

    internal static int MaskOf(EcmaModule module, CustomAttributeHandleCollection attrs)
    {
        var md = module.MetadataReader;
        foreach (var h in attrs)
        {
            var ca = md.GetCustomAttribute(h);
            if (module.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
            if (ctor.OwningType is not MetadataType { Name: var _ } at || at.GetName() != "DynamicallyAccessedMembersAttribute" || at.GetNamespace() != "System.Diagnostics.CodeAnalysis") continue;
            var v = ca.DecodeValue(new CustomAttributeTypeProvider(module));
            if (v.FixedArguments.Length == 1 && v.FixedArguments[0].Value is int mask) return mask;
        }
        return 0;
    }
}
