#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Memory;
using Il2Wasm.IL.Reach;
using Il2Wasm.Wasm;
using Il2Wasm.IL.Lower.Preinit;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

// IL2WASM_IL_WORKLIST=1: the program's facts by one monotone worklist instead of rounds.
// The worklist reaches the program from its roots with the facts as they stand, each read starting from the optimistic
// end (RoundFacts.Optimistic): an argument no call has given is Top, a field of a class no object was made of is Top, a
// slot nothing implements yet is the empty set. A method's import records what it read; when a fact changes, the
// methods that read it are imported again, and only they. More reached code can only make facts weaker (a meet of more
// contributions), so every fact descends and the iteration ends at the unique fixed point, wherever it starts and in
// whatever order the methods are taken. A summary, once merged, is never taken back: the next import of the method has
// at least the same code.
public sealed partial class IlCompiler
{
    static readonly bool s_worklist = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST") == "1";
    Worklist? _wl;

    /// <summary>The worklist's state: the live facts, the solver that reaches, who read what.</summary>
    sealed class Worklist
    {
        readonly IlCompiler _w;
        public readonly ProgramFacts P;
        public readonly RoundFacts V;
        public readonly Solver Sv;
        readonly Dictionary<(char, object), HashSet<MethodDesc>> _readers = new();
        readonly Dictionary<MethodDesc, List<(char, object)>> _readsOf = new();
        readonly Dictionary<TypeDesc, HashSet<MethodDesc>> _thisReaders = new(), _fieldReaders = new();
        readonly Dictionary<MethodDesc, HashSet<MethodDesc>> _implSets = new();
        public int Imports, Requeues;
        public readonly Dictionary<MethodDesc, MethodDesc> Why = new();

        /// <summary>What the whole round before lowered, of what the worklist before reached: a summary only counts when lowering took
        /// the method (or the method is new). The worklist is then run again from nothing, so that no summary is taken back.</summary>
        public HashSet<MethodDesc>? Taken, ReachedBefore;

        public Worklist(IlCompiler w, HashSet<MethodDesc>? taken = null, HashSet<MethodDesc>? reachedBefore = null)
        {
            Taken = taken; ReachedBefore = reachedBefore;
            _w = w;
            P = w.Facts;
            P.NoIdioms = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_NOIDIOMS") == "1";
            P.OnChange = Signal;
            V = P.MakeLiveView();
            P.Previous = V;
            Sv = new Solver(w);
            Sv.OnImported = Imported;
            Sv.OnConstructed = Constructed;
            Sv.OnResolved = Resolved;
            Sv.OnIndirectRoot = m => { if (Environment.GetEnvironmentVariable("IL2WASM_IL_ARG_TRACE") is { Length: > 0 } at && m.ToString()!.Contains(at)) Console.Error.WriteLine($"indirect root {m} from {Sv.Importing}"); P.MarkIndirect(m); };
            Sv.OnInitialize = t => { Init(t); return true; };
        }

        void Requeue(IEnumerable<MethodDesc>? ms)
        {
            if (ms == null) return;
            foreach (var m in ms.ToList()) { Sv.Requeue(m); Requeues++; }
        }

        /// <summary>A fact changed: the imports that read it run again.</summary>
        void Signal(char kind, object key)
        {
            if (kind == 'l')
            {
                // (a type Unsafe.As reinterprets: what its instances' this and fields were)
                if (key is TypeDesc t) { if (_thisReaders.TryGetValue(t, out var a)) Requeue(a); if (_fieldReaders.TryGetValue(t, out var b)) Requeue(b); }
                return;
            }
            if (kind == 'w' && key is FieldDesc wf && _preWatch.TryGetValue(wf, out var pmt) && _refused.Add(pmt) && pmt.GetStaticConstructor() is { } cc) Sv.Root(cc);
            if (_readers.TryGetValue((kind, key), out var rs)) Requeue(rs);
        }

        void Imported(MethodDesc m, ImportedMethod? u)
        {
            Imports++;
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_KEY") is { Length: > 0 } wk && m.ToString()!.Contains(wk)) Console.Error.WriteLine($"imported {m}: summary {(u?.Summary == null ? "none" : "return " + (u.Summary.Return?.ToString() ?? "null"))}, taken {Taken?.Contains(m)}, reachedBefore {ReachedBefore?.Contains(m)}");
            if (u?.Summary is not { } s) return;
            if (_deferred.TryGetValue(m, out var dl)) foreach (var (dm, dt, dd) in dl) { if (dm != null) Sv.Root(dm, dd); if (dt != null) Sv.SeedConstructed(dt); }
            if (Taken == null || Taken.Contains(m) || !ReachedBefore!.Contains(m)) P.Merge(s);
            else P.SetReturnUnknown(m);
            foreach (var c in s.Calls) Why.TryAdd(c, m);
            if (V.ReachedMethods.Add(m)) Signal('x', m);
            // (the static constructor of every type a reached method reads a static of, calls a static method of, or makes an object of: lowering asks the same, and a preinitialized one is not run)
            _cur = m;
            foreach (var sf in s.StaticsRead) Init(sf.OwningType);
            foreach (var sf in s.StaticsWritten) Init(sf.OwningType);
            foreach (var t in s.Initializes) Init(t);
            // (the worklist never solves or lowers a body: the summary is what it keeps, the IR of a reached method goes; this was most of what
            // the passes held, and the final round imports what it lowers itself)
            u.Body = null;
        }

        void Constructed(TypeDesc t)
        {
            V.AddConstructed(t);
            for (TypeDesc? b = t; b != null; b = b.BaseType)
            {
                Signal('c', b);
                if (_thisReaders.TryGetValue(b, out var a)) Requeue(a);
                if (_fieldReaders.TryGetValue(b, out var f)) Requeue(f);
            }
        }

        MethodDesc? _cur;
        readonly Dictionary<MethodDesc, List<(MethodDesc? M, TypeDesc? T, bool Direct)>> _deferred = new();
        /// <summary>A seed tied to the method lowering made it for: it is rooted (a type constructed) once that method is reached.</summary>
        public void Defer(MethodDesc[] why, MethodDesc? m, TypeDesc? t, bool direct)
        {
            foreach (var w in why)
            {
                if (!_deferred.TryGetValue(w, out var l)) _deferred[w] = l = [];
                l.Add((m, t, direct));
            }
        }
        static void Why2(TypeDesc t, string why) { if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_INIT") is { Length: > 0 } wi && t.ToString()!.Contains(wi)) Console.Error.WriteLine($"no preinit of {t}: {why}"); }
        readonly HashSet<TypeDesc> _inited = [];
        readonly Dictionary<FieldDesc, MetadataType> _preWatch = new();
        readonly HashSet<TypeDesc> _refused = [];

        /// <summary>A type's static constructor is needed: reached, unless the compiler runs it at compile time (the objects it
        /// leaves are then constructed types, their fields' values facts, as lowering notes them when it makes the type's
        /// static block); it is reached after all when a reference static it sets is written by reached code.</summary>
        void Init(TypeDesc t)
        {
            if (!_inited.Add(t) || t is not MetadataType { HasStaticConstructor: true } mt) return;
            if (!TryPreinit(mt) && mt.GetStaticConstructor() is { } cctor)
            {
                if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_INIT") is { Length: > 0 } wi && t.ToString()!.Contains(wi)) Console.Error.WriteLine($"cctor rooted: {t} (needed by {_cur})");
                Sv.Root(cctor);
            }
        }

        bool TryPreinit(MetadataType mt)
        {
            if (_w.PreinitOff) return false;
            var res = _w.PreMgr.Scan(mt);
            if (!res.Ok || res.Statics == null) { Why2(mt, "scan not ok: " + res.Why); return false; }
            foreach (var (f, v) in res.Statics)
                if (v != null && Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType) && V.Written(f)) { Why2(mt, "written " + f); return false; }
            var found = new List<PObj>();
            var seen = new HashSet<PObj>(ReferenceEqualityComparer.Instance);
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
            if (bad) { Why2(mt, "NaN or type object"); return false; }
            foreach (var (f, v) in res.Statics) if (v != null && Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType)) _preWatch[f] = mt;
            foreach (var o in found)
                switch (o)
                {
                    case PCls c:
                        Sv.SeedConstructed(c.Type);
                        if (Environment.GetEnvironmentVariable("IL2WASM_IL_FIELD_TRACE") is { Length: > 0 } ft && c.F.Keys.Any(k => k.ToString()!.Contains(ft))) Console.Error.WriteLine($"preinit of {mt} makes {c.Type} (needed by {_cur})");
                        foreach (var (f, v) in c.F)
                            if (RoundFacts.FieldTracked(f) && _w.PreMgr.ValOf(v, f.FieldType) is { } fv) P.NotePreinitStore(f, fv);
                        break;
                    case PArr a: Sv.SeedConstructed(a.Type); break;
                }
            return true;
        }

        void Resolved(MethodDesc slot, MethodDesc impl)
        {
            P.MarkIndirect(impl);
            if (!_implSets.TryGetValue(slot, out var set)) { _implSets[slot] = set = []; V.LiveImpls![slot] = []; }
            if (set.Add(impl)) { V.LiveImpls![slot].Add(impl); Signal('i', slot); }
        }

        /// <summary>The import of a method, with what it read of the facts recorded (the readers of each fact).</summary>
        public ImportedMethod ImportRecording(MethodDesc m)
        {
            var log = new List<(char, object, int, string)>();
            V.Log = log;
            ImportedMethod u;
            try { u = _w.ImportMethod(m); }
            finally { V.Log = null; }
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_KEY") is { Length: > 0 } wk && m.ToString()!.Contains(wk))
                Console.Error.WriteLine("reads of " + m + ": " + string.Join(" | ", log.Select(r => r.Item1 + " " + r.Item2 + (r.Item3 != 0 ? "#" + r.Item3 : "") + "=" + r.Item4)));
            if (_readsOf.TryGetValue(m, out var old)) foreach (var k in old) if (_readers.TryGetValue(k, out var rs)) rs.Remove(m);
            var keys = new List<(char, object)>();
            var seen = new HashSet<(char, object)>();
            foreach (var (kind, key, index, _) in log)
            {
                if (!seen.Add((kind, key))) continue;
                keys.Add((kind, key));
                if (!_readers.TryGetValue((kind, key), out var rs)) _readers[(kind, key)] = rs = [];
                rs.Add(m);
                if (kind == 'a' && index == 0 && key is MethodDesc am && !am.Signature.IsStatic) Add(_thisReaders, am.OwningType, m);
                if (kind == 'f' && key is FieldDesc fd) Add(_fieldReaders, fd.OwningType, m);
            }
            _readsOf[m] = keys;
            return u;
        }

        static void Add(Dictionary<TypeDesc, HashSet<MethodDesc>> d, TypeDesc t, MethodDesc m)
        {
            if (!d.TryGetValue(t, out var s)) d[t] = s = [];
            s.Add(m);
        }
    }

    /// <summary>The live facts' compile: the program reached to the facts' fixed point, a whole round from them to see what
    /// lowering adds, and the module from one more whole round.</summary>
    byte[] CompileWorklist(MethodDesc? entry)
    {
        ProgramFacts.ResetRises();
        bool trace = Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1";
        bool gate = Il2Wasm.IL.Memory.Pipeline.Planned;
        List<MethodDesc> seeds = [];
        List<TypeDesc> seedTypes = [];
        List<MethodDesc> jSeeds = [];
        List<TypeDesc> jTypes = [];
        Dictionary<MethodDesc, MethodDesc[]> seedWhy = new();
        Dictionary<TypeDesc, MethodDesc[]> typeWhy = new();
        HashSet<MethodDesc> seedIndirect = [];
        Dictionary<MethodDesc, MethodDesc[]?> seedNeeds = new();
        Il2Wasm.IL.Reach.RoundFacts facts = null!, finalFacts = null!;
        HashSet<MethodDesc>? taken = null, reachedBefore = null;
        int round = 0;
        IlCompiler? last = null;
        WasmFunction? main = null;
        bool accepted = false;
        // (the worklist goes on across the passes: a seed a whole round found is one more root of the same facts, which only
        // descend, so what was reached stays reached and only what the seed adds is imported; IL2WASM_IL_WORKLIST_FRESH=1: a new one each pass)
        Worklist? wl = null;
        IlCompiler? host = null;
        var rootedSeeds = new HashSet<MethodDesc>();
        var rootedTypes = new HashSet<TypeDesc>();
        // (the passes are a local function: the temporaries of the loop stay in its own frame, which is gone when it returns; in this long
        // frame they were stack slots that kept the worklist alive through the encode, found by a gcroot of a dump)
        void Passes()
        {
        for (int iter = 0; ; iter++)
        {
            if (wl == null || s_fresh)
            {
                host = FreshRound(round++, false);
                host.Facts.Cache = null;
                wl = host._wl = new Worklist(host, taken, reachedBefore);
                s_weakWl = new WeakReference(wl); s_weakHost = new WeakReference(host);
                host._solver = wl.Sv;
                rootedSeeds.Clear(); rootedTypes.Clear();
                RootInitial(host, wl, entry);
            }
            foreach (var m in seeds) if (rootedSeeds.Add(m)) { if (s_justified && seedWhy.TryGetValue(m, out var sw)) wl.Defer(sw, m, null, !seedIndirect.Contains(m)); else wl.Sv.Root(m, !seedIndirect.Contains(m)); }
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_SEEDS") == "1") { foreach (var t in seedTypes) Console.Error.WriteLine("seed type " + t + " why " + (typeWhy.TryGetValue(t, out var tyw) ? string.Join(",", tyw.Select(x => x.ToString())) : "-")); foreach (var m in seeds) Console.Error.WriteLine("seed method " + m); }
            foreach (var t in seedTypes) if (rootedTypes.Add(t)) { if (s_justified && typeWhy.TryGetValue(t, out var tw)) wl.Defer(tw, null, t, true); else wl.Sv.SeedConstructed(t); }
            wl.Sv.Reach();
            facts = wl.P.Close(LiveImplementationsOf(wl), wl.Sv.ConstructedList);
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_FIELD") is { Length: > 0 } wf0)
                foreach (var t in wl.Sv.ConstructedList.Where(t => t is MetadataType))
                    foreach (var fd in ((MetadataType)t).GetFields().Where(x => !x.IsStatic && x.ToString()!.Contains(wf0)))
                        Console.Error.WriteLine($"field {fd}: {facts.Field(fd)} (constructed classes {facts.ConstructedClasses.Contains(fd.OwningType)}, aliased {facts.Aliased.Contains(fd.OwningType)}, aliased list {string.Join(";", facts.Aliased.Select(a => a.ToString()))})");
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_SLOT") is { Length: > 0 } wsl)
                foreach (var rm in wl.Sv.ReachedSet())
                    if (wl.Sv.SummaryOf(rm) is { } rs0)
                        foreach (var sl in rs0.Slots) if (sl.ToString()!.Contains(wsl)) Console.Error.WriteLine($"slot {sl} called in {rm}");
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_ARGS") is { Length: > 0 } wa)
                foreach (var m in wl.Sv.ReachedSet().Where(x => x.ToString()!.Contains(wa)).OrderBy(x => x.ToString(), StringComparer.Ordinal))
                    Console.Error.WriteLine("args of " + m + ": " + string.Join(", ", Enumerable.Range(0, m.Signature.Length + (m.Signature.IsStatic ? 0 : 1)).Select(i => facts.Arg(m, i).ToString())) + " (first caller " + (wl.Why.TryGetValue(m, out var wc) ? wc : null) + ")");
            if (trace) Console.Error.WriteLine($"worklist {iter}: {wl.Sv.ReachedSet().Count} methods reached, {wl.Imports} imports, {wl.Requeues} requeued; {facts}; at {PhaseLog.Stamp} s");
            if (!gate) break;
            // (IL2WASM_IL_WORKLIST_DIRECT=1: each whole round is a final one; the one whose seeds are the ones it was given is the module's)
            var w = FreshRound(round++, s_direct);
            // (the seeds that count: those tied to a method the facts' reach does not have are not)
            jSeeds = seeds.Where(m => !s_justified || !seedWhy.TryGetValue(m, out var sw2) || sw2.Any(wl.Sv.IsReached)).ToList();
            jTypes = seedTypes.Where(t => !s_justified || !typeWhy.TryGetValue(t, out var tw2) || tw2.Any(wl.Sv.IsReached)).ToList();
            w.Facts.Previous = facts; w._seedMethods = jSeeds; w._seedTypes = jTypes; w._seedNeeds = seedNeeds;
            // (IL2WASM_IL_WORKLIST_EARLYDROP=1: the worklist's summaries are let go before the whole round, which then has the memory
            // alone; a pass that finds new seeds starts a worklist again, from nothing)
            if (s_earlyDrop && Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_DIFF") != "1")
            {
                wl = null; host = null;
                GC.Collect(2, GCCollectionMode.Forced, true, true);
            }
            var wmain = w.Reach(entry);
            var wf = w.Facts.Close(w.SlotImplementations(), w._constructedOrder);
            var s2 = Capture(w, wf);
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_FINAL_WF") == "1") finalFacts = wf;
            bool newSeeds = s_seedReplace ? !(s2.Seeds.ToHashSet().SetEquals(seeds) && s2.SeedTypes.ToHashSet().SetEquals(seedTypes)) : s2.Seeds.Any(m => !seeds.Contains(m)) || s2.SeedTypes.Any(t => !seedTypes.Contains(t));
            var lowered = w._solver!.LoweredSet();
            lowered.UnionWith(w._functions.Keys);
            foreach (var (vk, _) in w._variantFns) lowered.Add(vk.Item1);
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_DIFF") == "1" && iter == 0)
            {
                var rc = wl.Sv.ReachedSet();
                foreach (var m in rc.Where(x => !lowered.Contains(x)).OrderBy(x => x.ToString(), StringComparer.Ordinal))
                {
                    wl.Why.TryGetValue(m, out var wy);
                    Console.Error.WriteLine("reached, not lowered: " + m + "   <- " + (wy == null ? "root/dispatch" : wy + (lowered.Contains(wy) ? " [LOWERED CALLER]" : "") + (w._solver!.SummaryOf(wy) is { } ws ? (ws.Calls.Contains(m) ? " [whole summary has the call]" : " [whole summary LACKS the call]") : " [not in whole round]")));
                }
            }
            bool sameLowered = taken != null && lowered.SetEquals(taken);
            bool settled = SameFacts(wf, facts);
            if (trace) Console.Error.WriteLine($"worklist {iter}: whole round: {w._functions.Count} methods, {wf}{(settled ? " (same facts)" : "")}{(newSeeds ? " (new seeds)" : "")}{(sameLowered ? " (same lowered set)" : "")} at {PhaseLog.Stamp} s");
            if (s_direct && !newSeeds && w._solver?.NeedsAnotherRound != true) { last = w; main = wmain; accepted = true; break; }
            if (settled && !newSeeds || iter >= ConvergeWholeBound) break;
            if (sameLowered && !newSeeds) { facts = wf; break; }
            seedIndirect.UnionWith(s2.Indirect);
            foreach (var (k, v) in s2.Needs) seedNeeds[k] = v;
            foreach (var (k, v) in s2.SeedWhy) seedWhy[k] = v;
            foreach (var (k, v) in s2.TypeWhy) typeWhy[k] = v;
            if (s_seedReplace) { seeds = s2.Seeds; seedTypes = s2.SeedTypes; }
            else
            {
                foreach (var m in s2.Seeds) if (!seeds.Contains(m)) seeds.Add(m);
                foreach (var t in s2.SeedTypes) if (!seedTypes.Contains(t)) seedTypes.Add(t);
            }
            if (wl != null && Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_MASK") == "1") { taken = lowered; reachedBefore = wl.Sv.ReachedSet(); }
            w = null;
        }
        }
        Passes();
        // (the idioms, applied once from the settled facts, are in the final round's imports: ProgramFacts.NoIdioms is the live one's alone)
        round++;
        if (!accepted) for (int extra = 0; ; extra++)
        {
            last = FreshRound(round, true);
            last.Facts.Previous = finalFacts ?? facts; last._seedMethods = gate ? jSeeds : seeds; last._seedTypes = gate ? jTypes : seedTypes; last._seedNeeds = seedNeeds;
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_FINAL_NOSEEDTYPES") == "1") last._seedTypes = [];
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_FINAL_NOSEEDMETHODS") == "1") last._seedMethods = [];
            if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_SEEDS") == "1") foreach (var m in last._seedMethods) Console.Error.WriteLine("final seed method " + m);
            main = last.Reach(entry);
            if (trace) Console.Error.WriteLine($"worklist: final round {round}: {last._functions.Count} methods{CacheText()} at {PhaseLog.Stamp} s");
            if (last._solver?.NeedsAnotherRound != true || extra >= ExtraRounds) break;
            facts = last.Facts.Close(last.SlotImplementations(), last._constructedOrder);
            round++;
        }
        // (the worklist's state, its summaries, reader sets and requeue lists, and the earlier passes' rounds, are not needed from
        // here: collected before the lowering of what is left and the encode, which is where the peak was; IL2WASM_IL_WORKLIST_NOGC=1: not)
        // (and the frame's own references: the compiler of the worklist and the iterator the roots made were found alive by a gcroot of a dump
        // here: a stack slot of this long method's frame; the roots are made in a method of their own now)
        wl = null; host = null; taken = null; reachedBefore = null;
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_NOGC") != "1")
        {
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            if (trace) Console.Error.WriteLine($"worklist: collected, heap {GC.GetTotalMemory(false) / (1 << 20)} MB at {PhaseLog.Stamp} s");
        }
        Facts.Cache = null;
        if (ProgramFacts.VerifyLog && ProgramFacts.Rises > 0) throw new InvalidOperationException($"worklist: {ProgramFacts.Rises} facts did not descend (IL2WASM_VERIFY_WORKLIST=log lists them)");
        // (what the last round holds that encode does not need: the import cache of the passes and the facts it was given)
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_DROP") is { Length: > 0 } drop)
        {
            if (drop.Contains("cache")) last.Facts.Cache = null;
            if (drop.Contains("prev")) last.Facts.Previous = null;
            if (drop.Contains("seeds")) { last._seedMethods = null; last._seedTypes = null; last._seedNeeds = null; }
        }
        last._solver?.CheckEncodable();
        var bytes = last.Emit(main!);
        Diagnostics.AddRange(last.Diagnostics);
        FinalTypes = last.FinalTypeMap(); FinalEscape = last._escape; SourceMap = last.SourceMap;
        return bytes;
    }

    /// <summary>The roots: what code outside the IR calls (a method of its own, so that its temporaries do not stay in the long
    /// method's frame, where they kept the whole worklist alive through the encode).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void RootInitial(IlCompiler host, Worklist wl, MethodDesc? entry)
    {
        if (entry != null) wl.Sv.Root(entry);
        foreach (var (_, m) in host.AllExports(entry)) wl.Sv.Root(m);
        host.RootPluginExports();
        host.RootStateExports();
    }

    const int ConvergeWholeBound = 6;
    static readonly bool s_earlyDrop = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_EARLYDROP") == "1";
    internal static WeakReference? s_weakWl, s_weakHost;
    static readonly bool s_fresh = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_FRESH") == "1";
    static readonly bool s_direct = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_DIRECT") != "0";

    /// <summary>What a whole round's lowering added that the IR's summaries do not show: the methods it imported late or
    /// kept from the seeds, and the types it constructed.</summary>
    sealed class WholeState { public List<MethodDesc> Seeds = []; public List<TypeDesc> SeedTypes = []; public Dictionary<MethodDesc, MethodDesc[]> SeedWhy = new(); public Dictionary<TypeDesc, MethodDesc[]> TypeWhy = new(); public HashSet<MethodDesc> Indirect = []; public Dictionary<MethodDesc, MethodDesc[]?> Needs = new(); }

    static readonly bool s_seedIndirectAll = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_SEEDINDIRECT") == "1";

    static readonly bool s_justified = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_JUST") == "1";

    static readonly bool s_seedReplace = Environment.GetEnvironmentVariable("IL2WASM_IL_WORKLIST_SEEDREPLACE") == "1";

    static WholeState Capture(IlCompiler c, Il2Wasm.IL.Reach.RoundFacts facts)
    {
        var sv = c._solver!;
        var st = new WholeState
        {
            Seeds = (s_seedReplace ? sv.LateMethods : (c._seedMethods ?? []).Where(sv.WasLowered).Concat(sv.LateMethods)).Distinct().ToList(),
            SeedTypes = c._constructedOrder.Where(t => !sv.IsConstructed(t)).ToList(),
        };
        // (a seed lowering made while it lowered a method of the reach is tied to that method: it counts as long as the method is reached)
        foreach (var m in st.Seeds) if (c.Needs.MethodRequesters(m) is { } wm && wm.All(sv.IsReached)) st.SeedWhy[m] = wm;
        // (a seed its lowering reached from code the IR does not call it from is a root of unknown callers: its arguments are not known)
        foreach (var m in st.Seeds) if (!s_seedIndirectAll && !c.Facts.IsIndirect(m)) { } else st.Indirect.Add(m);
        foreach (var t in st.SeedTypes) if (c.Needs.TypeRequesters(t) is { } wt && wt.All(sv.IsReached)) st.TypeWhy[t] = wt;
        st.Needs = c.NeedsOfSeeds(st.Seeds);
        return st;
    }

    static bool SameFacts(Il2Wasm.IL.Reach.RoundFacts a, Il2Wasm.IL.Reach.RoundFacts b) => a.SameAs(b) && FieldsText(a) == FieldsText(b);

    static Dictionary<MethodDesc, MethodDesc[]> LiveImplementationsOf(Worklist wl) => ProgramFacts.LiveImplementations(wl.V);
}
