#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;
using Il2Wasm.Wasm;
using Il2Wasm.IL.Lower.Preinit;

namespace Il2Wasm.IL.Lower;

// IL2WASM_IL_CONVERGE=1: the facts to their fixed point without the rounds' whole-program phases. A whole round (reach,
// solve, plan, lower) tells which methods lowering takes, which slots it dispatches, and what only it reaches (late
// imports, the types it constructs, the methods it marks indirect). Between whole rounds the facts are iterated by
// reach alone: each method imported (the import cache keeps those whose reads did not change), its summary merged when
// lowering took it in the whole round before (or when that round did not reach it at all), the slots' implementations
// over the types constructed. When the facts stop changing, a whole round from them either gives the same facts (they
// are the fixed point of the real map) or other ones (the iteration goes on from those). The module is then made by
// one more whole round, the final one (memory passes, inlining), from the converged facts.
public sealed partial class IlCompiler
{
    static readonly bool s_converge = Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE") == "1";
    const int ConvergeBound = 60, ConvergeWholeBound = 8;

    /// <summary>What a whole round saw that the reach-only rounds cannot.</summary>
    sealed class WholeState
    {
        public HashSet<MethodDesc> Taken = [], Reached = [], Slots = [], SlotsSeen = [];
        public List<MethodDesc> Seeds = [], Indirect = [];
        public List<TypeDesc> SeedTypes = [];
    }

    static WholeState Capture(IlCompiler c, Il2Wasm.IL.Reach.RoundFacts facts)
    {
        var sv = c._solver!;
        return new WholeState
        {
            Taken = sv.LoweredSet(), Reached = sv.ReachedSet(), Slots = [.. c._stubs.Keys], SlotsSeen = [.. sv.SlotList],
            Seeds = (c._seedMethods ?? []).Where(sv.WasLowered).Concat(sv.LateMethods).Distinct().ToList(),
            SeedTypes = c._constructedOrder.Where(t => !sv.IsConstructed(t)).ToList(),
            Indirect = facts.Indirect.ToList(),
        };
    }


    static bool SameFacts(Il2Wasm.IL.Reach.RoundFacts a, Il2Wasm.IL.Reach.RoundFacts b) => a.SameAs(b) && FieldsText(a) == FieldsText(b);

    /// <summary>One round of reach alone from the facts: the facts the program reached gives.</summary>
    Il2Wasm.IL.Reach.RoundFacts ReachOnly(int round, MethodDesc? entry, Il2Wasm.IL.Reach.RoundFacts facts, WholeState st)
    {
        var s = FreshRound(round, false);
        s.Facts.Previous = facts;
        s._seedMethods = st.Seeds; s._seedTypes = st.SeedTypes;
        s.ReachPhase(entry);
        var sv = s._solver!;
        var owners = new HashSet<TypeDesc>(sv.InitializedTypes());
        foreach (var (m, sum) in sv.ReachedSummaries())
            if (st.Taken.Contains(m) || !st.Reached.Contains(m)) { s.Facts.Merge(sum); foreach (var sf in sum.StaticsRead) owners.Add(sf.OwningType); foreach (var c in sum.Calls) if (c.Signature.IsStatic) owners.Add(c.OwningType); }
            else if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_KEY3") is { Length: > 0 } k3 && sum.StaticsRead.Any(f => f.OwningType.ToString()!.Contains(k3))) Console.Error.WriteLine($"not merged but reads statics of {k3}: {m}");
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_KEY") is { Length: > 0 } key)
            foreach (var (m, sum) in sv.ReachedSummaries())
            {
                foreach (var (c, av) in sum.ArgMeets)
                    if (c.ToString()!.Contains(key)) Console.Error.WriteLine($"key round {round}: {m} calls {c}({string.Join(", ", av.Select(x => x.ToString()))}){(st.Taken.Contains(m) || !st.Reached.Contains(m) ? "" : " [not merged]")}");
                foreach (var (f, v, addr) in sum.FieldStores)
                    if (f.ToString()!.Contains(key)) Console.Error.WriteLine($"key round {round}: {m} stores {f} = {v}{(addr ? " (address)" : "")}{(st.Taken.Contains(m) || !st.Reached.Contains(m) ? "" : " [not merged]")}");
            }
        foreach (var m in st.Indirect) s.Facts.MarkIndirect(m);
        var cons = new List<TypeDesc>(sv.ConstructedList);
        s.PreinitFactEdges(owners, cons);
        var idx = new DispatchIndex(s._dispatchDefs);
        var impls = new Dictionary<MethodDesc, MethodDesc[]>();
        foreach (var slot in sv.SlotList)
        {
            if (!(st.Slots.Contains(slot) || !st.SlotsSeen.Contains(slot))) continue;
            impls[slot] = idx.Candidates(cons, slot.OwningType, 0, cons.Count).Select(i => s.Implementation(cons[i], slot)).Where(x => x != null).Distinct().ToArray()!;
        }
        return s.Facts.Close(impls, cons);
    }

    byte[] CompileConverge(MethodDesc? entry)
    {
        bool trace = Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1";
        bool gate = Il2Wasm.IL.Memory.Pipeline.Planned;
        var r0 = FreshRound(0, !gate);
        r0.Reach(entry);
        Warnings.AddRange(r0.Warnings);
        var facts = r0.Facts.Close(r0.SlotImplementations(), r0._constructedOrder);
        var st = Capture(r0, facts);
        if (trace) Console.Error.WriteLine($"converge: round 0 (whole): {r0._functions.Count} methods, {facts}, at {PhaseLog.Stamp} s");
        r0 = null;
        int round = 1, wholes = 0;
        for (; ; wholes++)
        {
            int reachOnly = 0;
            for (; round < ConvergeBound; round++)
            {
                var nf = ReachOnly(round, entry, facts, st);
                bool same = SameFacts(nf, facts);
                reachOnly++;
                if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_DUMP") is { Length: > 0 } dump) System.IO.File.WriteAllText(dump + "." + round, FieldsText(nf));
                if (trace) Console.Error.WriteLine($"converge: round {round} (reach only): {nf}{(same ? " (fixed point)" : "")}{CacheText()} at {PhaseLog.Stamp} s");
                facts = nf;
                if (same) break;
            }
            round++;
            if (!gate || wholes >= ConvergeWholeBound) break;
            var w = FreshRound(round, false);
            w.Facts.Previous = facts; w._seedMethods = st.Seeds; w._seedTypes = st.SeedTypes;
            w.Reach(entry);
            var wf = w.Facts.Close(w.SlotImplementations(), w._constructedOrder);
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_DUMP") is { Length: > 0 } dump2) System.IO.File.WriteAllText(dump2 + "." + round, FieldsText(wf));
            bool settled = SameFacts(wf, facts);
            if (trace) Console.Error.WriteLine($"converge: round {round} (whole): {w._functions.Count} methods, {wf}{(settled ? " (settled)" : "")}{CacheText()} at {PhaseLog.Stamp} s");
            if (settled) break;
            st = Capture(w, wf);
            facts = wf;
            w = null;
            round++;
        }
        // (the module: a final round from the converged facts; one more when its solve was too optimistic)
        IlCompiler? last = null;
        WasmFunction? main = null;
        for (int extra = 0; ; extra++)
        {
            last = FreshRound(round, true);
            last.Facts.Previous = facts; last._seedMethods = st.Seeds; last._seedTypes = st.SeedTypes;
            main = last.Reach(entry);
            if (trace) Console.Error.WriteLine($"converge: round {round} (final): {last._functions.Count} methods{CacheText()} at {PhaseLog.Stamp} s");
            if (last._solver?.NeedsAnotherRound != true || extra >= ExtraRounds) break;
            facts = last.Facts.Close(last.SlotImplementations(), last._constructedOrder);
            st = Capture(last, facts);
            round++;
        }
        Facts.Cache = null;
        last._solver?.CheckEncodable();
        var bytes = last.Emit(main!);
        Warnings.AddRange(last.Warnings);
        FinalTypes = last.FinalTypeMap(); FinalEscape = last._escape;
        return bytes;
    }
}

public sealed partial class IlCompiler
{
    /// <summary>What lowering adds to the facts when it makes the static block of a type with a preinitialized
    /// constructor (Preinit/Emit.cs RegisterPreinit): the types of the objects the constructor left in data are
    /// constructed, and each of their tracked fields has the stored value. The reach-only rounds see these as edges: for
    /// each type whose constructor a reached method may start (the solver's initialized types).</summary>
    internal void PreinitFactEdges(HashSet<TypeDesc> owners, List<TypeDesc> constructed)
    {
        if (PreinitOff) return;
        var have = new HashSet<TypeDesc>(constructed);
        var seen = new HashSet<PObj>(ReferenceEqualityComparer.Instance);
        foreach (var t in owners)
        {
            if (t is not MetadataType { HasStaticConstructor: true } mt) continue;
            var res = PreMgr.Scan(mt);
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_KEY2") is { Length: > 0 } k2 && mt.ToString()!.Contains(k2)) Console.Error.WriteLine($"reach-only preinit {mt}: ok {res.Ok} why {res.Why}");
            if (!res.Ok || res.Statics == null) continue;
            var prev = Facts.Previous;
            bool refused = false;
            if (prev != null)
                foreach (var (f, v) in res.Statics)
                    if (v != null && Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType) && prev.Written(f)) { refused = true; break; }
            if (refused) continue;
            var found = new List<PObj>();
            bool bad = false;
            void Walk(object? v)
            {
                if (bad) return;
                switch (v)
                {
                    case float fl when float.IsNaN(fl): bad = true; return;
                    case double db when double.IsNaN(db): bad = true; return;
                    case PStruct st: foreach (var x in st.F.Values) Walk(x); return;
                    case PObj o:
                        if (!seen.Add(o)) return;
                        found.Add(o);
                        switch (o)
                        {
                            case PTypeObj: bad = true; break;
                            case PCls c: foreach (var x in c.F.Values) Walk(x); break;
                            case PArr a: foreach (var x in a.E) Walk(x); break;
                            case PBox b: Walk(b.V); break;
                        }
                        return;
                }
            }
            foreach (var v in res.Statics.Values) Walk(v);
            if (bad) continue;
            foreach (var o in found)
                switch (o)
                {
                    case PCls c:
                        if (have.Add(c.Type)) constructed.Add(c.Type);
                        if (!s_noPreinitFactsC)
                            foreach (var (f, v) in c.F)
                                if (Il2Wasm.IL.Reach.RoundFacts.FieldTracked(f) && PreMgr.ValOf(v, f.FieldType) is { } fv) Facts.NotePreinitStore(f, fv);
                        break;
                    case PArr a: if (have.Add(a.Type)) constructed.Add(a.Type); break;
                }
        }
    }
    static readonly bool s_noPreinitFactsC = Environment.GetEnvironmentVariable("IL2WASM_NO_PREINIT_FACTS") == "1";
}
