#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// The Owned store (docs/design/SHIFT-2.md 2.5, StoreReason.Owned): a store `c.k = v` after which no path leads from v back
// to c, so the new reference closes no cycle (MEMORY-IR 5.1's order argument: no reference goes up). One reason with the
// case it was proven by (OwnedBy), which replaces the old Fresh, Construction, FreshParameter and Iso reasons:
//
// - Container, Construction, Parameter: c is detached at the store (no heap slot refers to it: this body made it and has
//   not let it out, a constructor's own `this`, a parameter every caller passes fresh). Nothing v reaches is c. The
//   local fresh flow (Groups.cs BodyScan.Flow) decides, as before.
// - Isolated: v is detached and refers to nothing (the same flow's Empty).
// - Tree: v is a call's result whose every target returns a detached object holding only what the call made or frozen
//   values (OwnerFacts: MethodOwners.ResultProv detached and ResultIsolated), and this store is v's only use. Nothing
//   between the call and the store reached into v's structure, so c is not in it, and v leads to nothing old. It is the
//   speed-tree branch's tree store (a recursive builder's `e.Kids[i] = Build(d - 1)`), read off the core's summaries.
// - Root (the detached-root rule): v is detached at the store (OwnerFacts DetachedAt, or the fresh flow), c's access
//   path is a root and Unique, owning steps, and the root is not below v and not v (a Unique static; a detached value or
//   a parameter callers pass detached that may not alias v). Each object on the path is in exactly one owning slot, the
//   path's, so a path from v to c would have to pass the root, which v does not reach. The path is read in the store's
//   block with no write or call between its first load and the store, so it is the heap's at the store.
// - Depth (the depth rule): v and c have paths from one root by Unique, owning steps, c's shorter. With in-degree one,
//   an object's depth under the root is unique, and anything below v is deeper than v. Same window as Root.
//
// Root and Depth count owning in-edges only (Unique, SHIFT-2.md 2.3's first refinement), so a back edge (KeyEdge.Back) from
// v's structure to c is not ruled out by them: they are refused when a Back key's slot is reachable in the type graph from
// v's type (a part's U is uncounted and keeps its protocol, but a Back key Groups does not make a part is a counted edge;
// a back edge elsewhere cannot close a cycle through v's structure). Tree needs no such care: v's structure holds only
// fresh or frozen values.
//
// While OwnerFacts.IsTop (the core's stub, IL2WASM_NO_OWNERS=1) only the first four cases fire, exactly the old reasons'
// sites, so the modules are the same as before. Switches: IL2WASM_NO_OWNED_STORES=1 (only the four detached cases: main's
// coverage), IL2WASM_OWNED_STORES_BREAK=1 (every store of a value that is not the container, that no earlier rule proves,
// is taken as Owned by Root: the cycles suite's negatives leak). IL2WASM_GROUPS_TRACE reports the cases.
public sealed partial class ProgramSolution
{
    sealed partial class GroupBuilder
    {
        static readonly bool s_noOwnedStores = Environment.GetEnvironmentVariable("IL2WASM_NO_OWNED_STORES") == "1";
        static readonly bool s_ownedStoresBreak = Environment.GetEnvironmentVariable("IL2WASM_OWNED_STORES_BREAK") == "1";

        OwnerFacts? _owners;
        readonly Dictionary<TypeDesc, bool> _backBelow = new();

        /// <summary>The program's ownership facts (SHIFT-2.md 3.1), solved on first use.</summary>
        OwnerFacts Owners => _owners ??= OwnerFacts.Of(S);

        /// <summary>A slot whose key is a back edge (KeyEdge.Back) is reachable in the type graph from the types a value of
        /// this static type can be: Root and Depth do not see in-edges from it, so a store of such a value is refused by
        /// them. A hub's key: its field's, or its array type's element key; a box or a dependent handle counts as one.</summary>
        bool BackBelow(TypeDesc? t)
        {
            if (t == null) return true;
            if (_backBelow.TryGetValue(t, out bool r)) return r;
            r = false;
            var o = Owners;
            var seen = new HashSet<int>();
            var work = new Stack<int>(ConeIds(t));
            while (work.Count > 0 && !r)
            {
                int x = work.Pop();
                if (!seen.Add(x)) continue;
                if (_hubOfNode[x] is { } h)
                {
                    int key = h.Kind switch
                    {
                        HubKind.Field when h.Field is { IsStatic: false } f => S.Keys.Intern(MemKey.Field(f)),
                        HubKind.Elem when h.Type is ArrayType at => S.Keys.Intern(MemKey.Elem(at.ElementType)),
                        _ => -1,
                    };
                    if (key < 0 || o.Edge(key) == KeyEdge.Back) { r = true; break; }
                }
                foreach (int y in _adj[x]) work.Push(y);
            }
            _backBelow[t] = r;
            return r;
        }

        /// <summary>Per case of the Owned store, its sites (IL2WASM_GROUPS_TRACE).</summary>
        string OwnedReport()
        {
            var by = _sites.Where(s => s.Reason == StoreReason.Owned).GroupBy(s => s.Owned).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}").ToList();
            return $"groups: Owned stores by case: {(by.Count == 0 ? "none" : string.Join(", ", by))}{(Owners.IsTop ? " (ownership facts: top)" : "")}\n";
        }

        sealed partial class BodyScan
        {
            BodyOwners? _bodyOwners;

            BodyOwners BodyFacts() => _bodyOwners ??= G.Owners.Body(new PlanContext(M, B, G.S, Variant.Entry));

            /// <summary>The detached cases (Container, Construction, Parameter, Isolated): the old Fresh, Construction,
            /// FreshParameter and Iso, from the body's fresh flow, with their switches (IL2WASM_NO_FRESH_STORES,
            /// IL2WASM_NO_ISO_STORES, IL2WASM_NO_CONSTRUCTION_EDGES, IL2WASM_NO_FRESH_PARAMS) and break twins
            /// (IL2WASM_FRESH_BREAK, IL2WASM_ISO_BREAK).</summary>
            OwnedBy OwnedDetached(Site s, Node? bo, Node? v, Node? self, Dictionary<(Node, Node), (bool Fresh, bool Empty)>? atSite)
            {
                OwnedBy Of(Node c) => c == self ? OwnedBy.Construction : c.Op == Opc.Arg ? OwnedBy.Parameter : OwnedBy.Container;
                if (Groups.FreshBreak && bo != null) return Of(bo);
                if (bo != null && atSite != null && atSite.TryGetValue((s.N, bo), out var cf) && cf.Fresh && !Groups.NoFresh && v != bo) return Of(bo);
                if (v != null && v != bo && atSite != null && atSite.TryGetValue((s.N, v), out var vf) && vf.Fresh && (vf.Empty || Groups.IsoBreak) && !Groups.NoIso)
                    return OwnedBy.Isolated;
                return OwnedBy.None;
            }

            /// <summary>The cases that read the ownership facts (Tree, Root, Depth), for a direct field or element store not
            /// proven otherwise.</summary>
            OwnedBy OwnedSteps(Site s, Node? bo, Node? v, Dictionary<(Node, Node), (bool Fresh, bool Empty)>? atSite)
            {
                if (s_noOwnedStores || Groups.NoChainProofs || s.Shape != Shape.Direct || bo == null || v == null || v == bo || v.Kind != VK.Ref || bo.Kind != VK.Ref) return OwnedBy.None;
                if (s.N.Op is not (Opc.StFld or Opc.StElem)) return OwnedBy.None;
                if (s_ownedStoresBreak) return OwnedBy.Root;
                var o = G.Owners;
                if (o.IsTop) return OwnedBy.None;
                int k = StoreKey(s.N);
                if (k < 0 || o.Edge(k) == KeyEdge.Back) return OwnedBy.None;
                var bf = BodyFacts();
                if (TreeValue(s.N, v, o)) return OwnedBy.Tree;
                if (G.BackBelow(v.Type)) return OwnedBy.None;
                bool detached = bf.DetachedAt(v, s.N) || atSite != null && atSite.TryGetValue((s.N, v), out var vf) && vf.Fresh;
                if (detached && DetachedRoot(s.N, bo, v, o, bf, atSite)) return OwnedBy.Root;
                if (DepthStore(s.N, bo, v, o, bf)) return OwnedBy.Depth;
                return OwnedBy.None;
            }

            /// <summary>The key a field or element store writes (-1: none the facts name).</summary>
            int StoreKey(Node st) => st.Op switch
            {
                Opc.StFld when st.X is FieldDesc f && !f.IsStatic => G.S.Keys.Intern(MemKey.Field(f)),
                Opc.StElem when st.X is TypeDesc et => G.S.Keys.Intern(MemKey.Elem(et)),
                _ => -1,
            };

            /// <summary>Tree: v is a call's result, every target's result detached and isolated, and the store is v's only use.</summary>
            bool TreeValue(Node st, Node v, OwnerFacts o)
            {
                if (v.Op != Opc.Call || v.X is not MethodDesc cm) return false;
                var targets = v.Sub == (byte)CallKind.Direct ? [cm] : G.S.CallTargetsOf(M, v.Id) ?? G.S.CallTargets(v);
                if (targets.Count == 0) return false;
                foreach (var t in targets)
                    if (o.Method(t) is not { ResultIsolated: true } mo || !mo.ResultProv.IsDetached) return false;
                int uses = 0;
                foreach (var (u, _) in UsersOf(v))
                {
                    if (u.Op is Opc.Retain or Opc.Release) continue;
                    if (u != st) return false;
                    uses++;
                }
                return uses == 1;
            }

            /// <summary>Root: c's path is a root and Unique, owning steps, read in the store's window, and the root is not v
            /// and not below it.</summary>
            bool DetachedRoot(Node st, Node c, Node v, OwnerFacts o, BodyOwners bf, Dictionary<(Node, Node), (bool Fresh, bool Empty)>? atSite)
            {
                if (bf.Path(c) is not { } pc || !OwningSteps(pc, o)) return false;
                var pv = bf.Path(v) ?? new AccessPath(PathRoot.Val, v.Id, []);
                var rootPath = new AccessPath(pc.Root, pc.Index, []);
                switch (pc.Root)
                {
                    case PathRoot.Static:
                        // (a Unique static's object is in no other heap slot: not in v's structure; v, detached, is in no static)
                        if (!o.Unique(pc.Index)) return false;
                        break;
                    case PathRoot.Val:
                    {
                        // (a detached value is in no heap slot: not below v; it must not be v)
                        if (pc.Index == v.Id || NodeById(pc.Index) is not { } r) return false;
                        bool rd = bf.DetachedAt(r, st) || atSite != null && atSite.TryGetValue((st, r), out var rf) && rf.Fresh;
                        if (!rd || o.MayAlias(rootPath, pv, bf)) return false;
                        break;
                    }
                    case PathRoot.Arg:
                    {
                        var pp = o.Method(M).ParamProv;
                        if (pc.Index < 0 || pc.Index >= pp.Length || !pp[pc.Index].IsDetached || o.MayAlias(rootPath, pv, bf)) return false;
                        break;
                    }
                    default: return false;
                }
                return Window(st, [c]);
            }

            /// <summary>Depth: v and c have paths from one root by Unique, owning steps, c's shorter, read in the store's window.</summary>
            bool DepthStore(Node st, Node c, Node v, OwnerFacts o, BodyOwners bf)
            {
                if (bf.Path(c) is not { } pc || bf.Path(v) is not { } pv) return false;
                if (pc.Root != pv.Root || pc.Index != pv.Index || pc.Root is not (PathRoot.Arg or PathRoot.Val or PathRoot.Static)) return false;
                if (pc.Steps.Length >= pv.Steps.Length || !OwningSteps(pc, o) || !OwningSteps(pv, o)) return false;
                return Window(st, [c, v]);
            }

            static bool OwningSteps(AccessPath p, OwnerFacts o)
            {
                if (p.Root == PathRoot.Any) return false;
                foreach (var s in p.Steps) if (!o.Unique(s.Key) || o.Edge(s.Key) != KeyEdge.Owning) return false;
                return true;
            }

            Dictionary<int, Node>? _byId;

            Node? NodeById(int id)
            {
                if (_byId == null)
                {
                    _byId = new();
                    foreach (var a in B.Args) _byId[a.Id] = a;
                    foreach (var bl in B.Blocks) { foreach (var n in bl.Phis) _byId[n.Id] = n; foreach (var n in bl.Code) _byId[n.Id] = n; }
                }
                return _byId.GetValueOrDefault(id);
            }

            /// <summary>The loads that give each value (field, element and static reads, through casts) are in the store's
            /// block, and between the first of them and the store nothing writes the heap or calls: the paths are the
            /// heap's at the store. A phi, an argument or any other definition ends a chain (its object does not change).</summary>
            bool Window(Node st, Node[] values)
            {
                var blk = st.Block;
                int first = blk.Code.IndexOf(st);
                if (first < 0) return false;
                int end = first;
                foreach (var v0 in values)
                    for (var x = v0; ;)
                    {
                        if (x.Op is not (Opc.LdFld or Opc.LdElem or Opc.LdSFld or Opc.CastClass or Opc.IsInst)) break;
                        if (x.Block != blk) return false;
                        int i = blk.Code.IndexOf(x);
                        if (i < 0 || i > end) return false;
                        first = Math.Min(first, i);
                        if (x.Op == Opc.LdSFld) break;
                        if (x.A.Length == 0 || x.A[0].Kind != VK.Ref) return false;
                        x = x.A[0];
                    }
                for (int i = first; i < end; i++)
                    if (blk.Code[i].Op is not (Opc.Const or Opc.Select or Opc.TypeIs or Opc.Bin or Opc.Un or Opc.Cmp or Opc.Conv or Opc.LdNull or Opc.LdStr
                        or Opc.LdToken or Opc.TypeOf or Opc.SizeOf or Opc.LdLen or Opc.LdElem or Opc.LdFld or Opc.LdSFld or Opc.CastClass or Opc.IsInst or Opc.VarLd))
                        return false;
                return true;
            }
        }
    }
}
