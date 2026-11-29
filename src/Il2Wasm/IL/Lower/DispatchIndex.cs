#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

/// <summary>The constructed types that can implement a dispatch slot, without asking every (type, slot) pair: a type
/// can be cast to the slot's owner only when the owner's type definition is one of its base types' definitions or one
/// of its interfaces' (variance changes the instantiation, never the definition; a generic delegate is in its own base
/// chain). The pairs a slot is resolved over are then those of its owner's definition, in the order the types were
/// constructed, which is the order the full scan over every constructed type found them in (the rest answered "not
/// related" and no implementation). Arrays, pointers and the like, and slots owned by object or Nullable (which anything
/// can be cast to), are candidates of every slot. IL2WASM_VERIFY_DISPATCH=1 checks each answer against the full
/// scan.</summary>
public sealed class DispatchIndex
{
    /// <summary>A type's owner definitions (shared by the rounds of one compilation: a function of the type alone).</summary>
    public sealed class Defs
    {
        readonly Dictionary<TypeDesc, TypeDesc[]?> _of = new();
        readonly Dictionary<(TypeDesc, TypeDesc), bool> _casts = new();
        /// <summary>The cast memo stops growing here (memory: each entry is two references and a bool in a dictionary).</summary>
        const int s_castCap = 3_000_000;
        static readonly bool s_noCastMemo = Environment.GetEnvironmentVariable("IL2WASM_NO_CAST_MEMO") == "1";

        public int CastsKept { get { lock (_casts) return _casts.Count; } }
        public int ImplicitOwners;

        /// <summary>a.CanCastTo(b), kept for the rounds of the compilation (a function of the two types).</summary>
        public bool CanCast(TypeDesc a, TypeDesc b)
        {
            if (s_noCastMemo) return a.CanCastTo(b);
            lock (_casts)
            {
                if (_casts.TryGetValue((a, b), out var r)) return r;
            }
            bool v = a.CanCastTo(b);
            lock (_casts) { if (_casts.Count < s_castCap) _casts[(a, b)] = v; }
            return v;
        }

        /// <summary>The definitions the type can be cast to, or null when the type is a candidate of every slot.</summary>
        public TypeDesc[]? Of(TypeDesc x)
        {
            TypeDesc[]? r;
            lock (_of)
            {
                if (_of.TryGetValue(x, out r)) return r;
            }
            r = Compute(x);
            lock (_of) _of[x] = r;
            return r;
        }

        static TypeDesc[]? Compute(TypeDesc x)
        {
            if (!x.IsDefType || x.IsArray || x.IsInterface) return null;
            var set = new HashSet<TypeDesc>();
            // (an owner without variance is matched by the very type, so that the instantiations of a generic interface are
            // not each other's candidates; one with variance by its definition)
            for (var c = x; c != null; c = c.BaseType) { set.Add(c); set.Add(c.GetTypeDefinition()); }
            foreach (var i in x.RuntimeInterfaces) { set.Add(i); set.Add(i.GetTypeDefinition()); }
            var r = new TypeDesc[set.Count];
            set.CopyTo(r);
            return r;
        }
    }

    readonly Defs _defs;
    readonly Dictionary<TypeDesc, List<int>> _byDef = new();
    readonly List<int> _always = [];
    int _synced;
    static readonly List<int> s_none = [];
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_DISPATCH_INDEX") == "1";
    public static readonly bool Verify = Environment.GetEnvironmentVariable("IL2WASM_VERIFY_DISPATCH") == "1";

    public DispatchIndex(Defs defs) { _defs = defs; }

    void Sync(List<TypeDesc> constructed)
    {
        for (; _synced < constructed.Count; _synced++)
        {
            var ds = _defs.Of(constructed[_synced]);
            if (ds == null) { _always.Add(_synced); continue; }
            foreach (var d in ds)
            {
                if (!_byDef.TryGetValue(d, out var l)) _byDef[d] = l = [];
                l.Add(_synced);
            }
        }
    }

    static bool EverythingCasts(TypeDesc owner) => owner.IsObject || owner.IsNullable || !owner.IsDefType;

    /// <summary>The positions in <paramref name="constructed"/>, from <paramref name="from"/> up to (not including)
    /// <paramref name="to"/>, of the types that may be cast to the slot's owner, in order.</summary>
    public IEnumerable<int> Candidates(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (!Verify) return Off || EverythingCasts(owner) ? Find(constructed, owner, from, to) : Related(constructed, owner, from, to);
        var got = Related(constructed, owner, from, to).ToList();
        var set = new HashSet<int>(got);
        for (int i = from; i < to; i++)
            if (!set.Contains(i) && constructed[i].CanCastTo(owner))
                throw new InvalidOperationException($"dispatch index: {constructed[i]} casts to {owner} but is not a candidate of it");
        return got;
    }

    sealed class OwnerList { public readonly List<int> Pos = []; public int Scanned; }
    readonly Dictionary<TypeDesc, OwnerList> _owners = new();

    /// <summary>The candidates that really cast to the owner, kept per owner (the slots of one owner share them, and a
    /// variant owner's definition has many instantiations that do not): each type is asked the cast once per owner.</summary>
    IEnumerable<int> Related(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (!_owners.TryGetValue(owner, out var ol)) _owners[owner] = ol = new OwnerList();
        if (ol.Scanned < to)
        {
            foreach (int i in Find(constructed, owner, ol.Scanned, to)) if (constructed[i].CanCastTo(owner)) ol.Pos.Add(i);
            ol.Scanned = to;
        }
        for (int k = Lower(ol.Pos, from); k < ol.Pos.Count && ol.Pos[k] < to; k++) yield return ol.Pos[k];
    }

    IEnumerable<int> Find(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (Off || EverythingCasts(owner)) { for (int i = from; i < to; i++) yield return i; yield break; }
        Sync(constructed);
        var a = _byDef.GetValueOrDefault(owner.HasVariance ? owner.GetTypeDefinition() : owner) ?? s_none;
        var b = _always;
        int ia = Lower(a, from), ib = Lower(b, from);
        for (; ; )
        {
            int va = ia < a.Count ? a[ia] : int.MaxValue, vb = ib < b.Count ? b[ib] : int.MaxValue;
            int v = Math.Min(va, vb);
            if (v >= to) yield break;
            if (va <= vb) ia++; else ib++;
            yield return v;
        }
    }

    static int Lower(List<int> l, int v)
    {
        int lo = 0, hi = l.Count;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (l[mid] < v) lo = mid + 1; else hi = mid; }
        return lo;
    }
}
