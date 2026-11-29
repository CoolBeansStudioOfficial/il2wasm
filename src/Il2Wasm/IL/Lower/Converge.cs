#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;
using Il2Wasm.Wasm;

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


    /// <summary>The iteration of the facts is not monotone: a fact a round proved (an argument constant, a field's type)
    /// can be given up by the next one and proved again by the one after it, a chain of calls passing the value on one
    /// step a round (hello: ArgumentException._paramName through ThrowNullOrEmptyException's arguments). A fact that went
    /// from more to less precise after having gained precision is held at the weaker value from then on, so each fact
    /// changes finitely often and the iteration ends; the facts stay sound (weaker is always sound).</summary>
    sealed class Hysteresis
    {
        readonly HashSet<(object, int)> _gained = [];
        readonly Dictionary<(object, int), Il2Wasm.IL.Reach.Val> _frozen = new();
        readonly HashSet<FieldDesc> _gainedW = [], _frozenW = [];
        public int Frozen => _frozen.Count + _frozenW.Count;
        static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_NOHYST") == "1";

        Il2Wasm.IL.Reach.Val One((object, int) key, Il2Wasm.IL.Reach.Val old, bool hadOld, Il2Wasm.IL.Reach.Val nw)
        {
            if (_frozen.TryGetValue(key, out var fz)) { nw = Il2Wasm.IL.Reach.Val.Meet(nw, fz); _frozen[key] = nw; return nw; }
            if (!hadOld || old.Equals(nw)) return nw;
            var m = Il2Wasm.IL.Reach.Val.Meet(old, nw);
            if (m.Equals(old)) { _gained.Add(key); return nw; }          // (nw is more precise)
            if (_gained.Contains(key)) { _frozen[key] = m; return m; }    // (given up after a gain: held)
            return nw;
        }

        public void Adjust(Il2Wasm.IL.Reach.RoundFacts prev, Il2Wasm.IL.Reach.RoundFacts nf)
        {
            if (s_off) return;
            foreach (var (m, arr) in nf.Args)
            {
                prev.Args.TryGetValue(m, out var p);
                for (int i = 0; i < arr.Length; i++) arr[i] = One((m, i), p != null && i < p.Length ? p[i] : default, p != null && i < p.Length, arr[i]);
            }
            foreach (var m in nf.Returns.Keys.ToList())
            {
                bool had = prev.Returns.TryGetValue(m, out var old);
                nf.Returns[m] = One((m, -1), old, had, nf.Returns[m]);
            }
            foreach (var f in nf.Fields.Keys.ToList())
            {
                bool had = prev.Fields.TryGetValue(f, out var old);
                nf.Fields[f] = One((f, -2), old, had, nf.Fields[f]);
            }
            foreach (var f in prev.WrittenStatics) if (!nf.WrittenStatics.Contains(f)) _gainedW.Add(f);
            foreach (var f in nf.WrittenStatics) if (!prev.WrittenStatics.Contains(f) && _gainedW.Contains(f)) _frozenW.Add(f);
            nf.WrittenStatics.UnionWith(_frozenW);
            nf.Refingerprint();
        }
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
        foreach (var (m, sum) in sv.ReachedSummaries())
            if (st.Taken.Contains(m) || !st.Reached.Contains(m)) s.Facts.Merge(sum);
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_KEY") is { Length: > 0 } key)
            foreach (var (m, sum) in sv.ReachedSummaries())
            {
                foreach (var (c, av) in sum.ArgMeets)
                    if (c.ToString()!.Contains(key)) Console.Error.WriteLine($"key round {round}: {m} calls {c}({string.Join(", ", av.Select(x => x.ToString()))}){(st.Taken.Contains(m) || !st.Reached.Contains(m) ? "" : " [not merged]")}");
                foreach (var (f, v, addr) in sum.FieldStores)
                    if (f.ToString()!.Contains(key)) Console.Error.WriteLine($"key round {round}: {m} stores {f} = {v}{(addr ? " (address)" : "")}{(st.Taken.Contains(m) || !st.Reached.Contains(m) ? "" : " [not merged]")}");
            }
        foreach (var m in st.Indirect) s.Facts.MarkIndirect(m);
        var cons = sv.ConstructedList;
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
        var hyst = new Hysteresis();
        if (trace) Console.Error.WriteLine($"converge: round 0 (whole): {r0._functions.Count} methods, {facts}, at {PhaseLog.Stamp} s");
        r0 = null;
        int round = 1, wholes = 0;
        for (; ; wholes++)
        {
            int reachOnly = 0;
            for (; round < ConvergeBound; round++)
            {
                var nf = ReachOnly(round, entry, facts, st);
                hyst.Adjust(facts, nf);
                bool same = SameFacts(nf, facts);
                reachOnly++;
                if (Environment.GetEnvironmentVariable("IL2WASM_IL_CONVERGE_DUMP") is { Length: > 0 } dump) System.IO.File.WriteAllText(dump + "." + round, FieldsText(nf));
                if (trace) Console.Error.WriteLine($"converge: round {round} (reach only): {nf}{(same ? " (fixed point)" : "")} [held {hyst.Frozen}]{CacheText()} at {PhaseLog.Stamp} s");
                facts = nf;
                if (same) break;
            }
            round++;
            if (!gate || wholes >= ConvergeWholeBound) break;
            var w = FreshRound(round, false);
            w.Facts.Previous = facts; w._seedMethods = st.Seeds; w._seedTypes = st.SeedTypes;
            w.Reach(entry);
            var wf = w.Facts.Close(w.SlotImplementations(), w._constructedOrder);
            hyst.Adjust(facts, wf);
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
