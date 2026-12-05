#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Ir;

/// <summary>The IR inliner (docs/MEMORY-IR.md 3.7), after the solve, on planned bodies. S1 agent d's file (with
/// Memory/Canon.cs).
///
/// How a step works:
///   - the caller's plan is taken out of its body (Strip: the Retain and Release nodes go, Node.Moves is cleared);
///   - the callee's body (imported afresh through the frozen callback, its plan stripped the same way) is spliced in
///     at every chosen site of one level: the call's block is split, the callee's arguments become the caller's
///     values, its returns branch to the rest of the block (a phi joins several);
///   - Canon.Run plans the caller again. So the result is OSSA by construction, and the counts the callee spent on
///     its own arguments (the entry retain and the release at its last use) are gone: the planner sees the caller's
///     value, which the caller keeps across the inlined code.
/// A callee's prototype is closed under inlining: its own small callees are spliced into it once, by the same rules
/// and within its own budget. So one Step does the whole caller, and the caller is planned again once. The InlineSite
/// returned is the first site. A recursive callee gets no prototype while its own is being made, so a cycle is never
/// inlined into itself.
///
/// What keeps behaviour identical:
///   - Stack traces (SPEC 6.3). They are frames from the PDB (Lower/DebugInfo.cs), and lowering has no per-node
///     inline scope yet. So a callee is inlined only when a trace can never show its frame, or when no exception can
///     leave it and nothing in it can take a trace. The first case is a hidden frame: [StackTraceHidden] on it or a
///     type around it, or a type of Il2Wasm.Runtime. The second case means it makes no call that may throw, and has
///     no throwing operation (a dereference of anything but this, an index, a cast, a division, an overflow check, a
///     throw, a static of a type with a .cctor). Every inlined node takes the call's IL offset, so its line is the
///     call's line.
///   - callvirt's null check: .NET throws at the call, before the callee runs. The site is inlined only when the
///     receiver is known not null (made right there), or when the callee's first effect is a dereference of this.
///     That dereference throws the same NullReferenceException at the same position.
///   - Static constructors: a callee whose call would trigger one (ECMA-335 II.10.5.3.1, Statics.CctorCheckForCall)
///     is not inlined. Static field accesses keep their own checks in lowering.
///   - Exception regions, filters, struct arguments, byrefs and pinned locals:
///     - a callee with regions of its own, variables (pinned locals and locals in the frame are variables) or localloc
///       is not inlined;
///     - struct arguments and results (IL2WASM_NO_INLINE_STRUCTS=1: none): a struct with no references in it, which
///       holds no counts. A struct argument is the address of the caller's copy, the callee's own: a callee that
///       only reads it (its variable read whole, or its address read by ldfld; StructReads.cs) reads the caller's
///       value instead, which nothing writes while the inlined body runs (a struct value's copy is written only where
///       it is made). A callee that writes its parameter, or lets its address go anywhere else, is not inlined. A
///       struct result is the returned value, a struct value of the caller's;
///     - a call site inside a filter is not inlined;
///     - an inlined body inside a try, a catch or a finally becomes part of that region, so its exceptions go to the
///       caller's handlers as the callee's frame would have passed them on;
///     - byref values are ordinary SSA values: the re-plan finds their bases (Ownership.FindBases).
///   - [MethodImpl(NoInlining)], synchronized methods, methods that observe lifetimes, intrinsics lowering expands,
///     and recursion are never inlined.
///
/// Devirtualization: a virtual or interface call whose receiver is an object made in the same body has exactly one
/// target (ProgramSolution.CallTargets). Wider target sets are not used: the solution's constructed types come from
/// the IR only, and lowering's late imports can construct more.
///
/// Size (deterministic): a callee of at most Budget nodes after its plan is stripped (arguments and branches not
/// counted, its nested callees included); twice that for [AggressiveInlining]. Per caller: at most
/// max(MinGrowth, the caller's own size) nodes added in all.
///
/// Switches:
///   - IL2WASM_NO_IR_INLINE=1: none (Pipeline.Inline);
///   - IL2WASM_NO_INLINE_HIDDEN=1: no hidden-frame callees that may throw;
///   - IL2WASM_NO_INLINE_DEVIRT=1: no devirtualized sites;
///   - IL2WASM_INLINE_BUDGET=n: the size budget;
///   - IL2WASM_INLINE_TRACE=1: each inlined site on stderr ("inline: caller <- callee").
/// Break twins, for the tests:
///   - IL2WASM_INLINE_TRACE_BREAK=1: inlines visible callees that may throw (a trace loses their frame);
///   - IL2WASM_INLINE_NULL_BREAK=1: ignores callvirt's null rule (a call on null runs the callee's first effects).</summary>
public static class Inline
{
    /// <summary>The size budget in IR nodes (the old front end's figure: FINISH.md stream K); a target.</summary>
    public const int Budget = 24;

    const int MinGrowth = 64;
    /// <summary>IL bytes per budgeted node above which a callee is not imported to be measured.</summary>
    const int ILBytesPerNode = 6;

    static readonly int s_budget = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_INLINE_BUDGET"), out var b) ? b : Budget;
    static readonly bool s_noHidden = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_HIDDEN") == "1";
    static readonly bool s_noDevirt = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_DEVIRT") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_INLINE_TRACE") == "1";
    static readonly bool s_traceBreak = Environment.GetEnvironmentVariable("IL2WASM_INLINE_TRACE_BREAK") == "1";
    /// <summary>IL2WASM_NO_INLINE_SCOPES=1: inlined nodes take the call's IL offset and no frame of their own (Node.Inl),
    /// so a callee a trace could show (one that may throw) is not inlined. A callee that cannot throw by itself gets no frame either way.</summary>
    internal static readonly bool NoScopes = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_SCOPES") == "1";
    static readonly bool s_valRootTrace = Environment.GetEnvironmentVariable("IL2WASM_INLINE_VALROOT_TRACE") == "1";
    static readonly int s_limit = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_INLINE_LIMIT"), out var lim) ? lim : int.MaxValue;
    /// <summary>IL2WASM_INLINE_SKIP=a;b: a call site whose "caller <- callee" text (as IL2WASM_INLINE_TRACE shows it) contains one of the parts is not inlined (a bisection aid).</summary>
    static readonly string[]? s_skip = Environment.GetEnvironmentVariable("IL2WASM_INLINE_SKIP") is { Length: > 0 } sk ? sk.Split(';') : null;
    static readonly bool s_nullBreak = Environment.GetEnvironmentVariable("IL2WASM_INLINE_NULL_BREAK") == "1";
    static readonly bool s_inCctor = Environment.GetEnvironmentVariable("IL2WASM_INLINE_CCTOR") == "1";
    static readonly bool s_noStructs = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_STRUCTS") == "1";
    /// <summary>Break twin (tests): a callee that writes its struct parameter through its address (stfld) is inlined
    /// too, writing the caller's value.</summary>
    static readonly bool s_structsBreak = Environment.GetEnvironmentVariable("IL2WASM_INLINE_STRUCTS_BREAK") == "1";

    /// <summary>Sites inlined since the process started (all compilations).</summary>
    public static int SitesInlined;

    /// <summary>IL2WASM_INLINE_TIMES=1: the time in Step, in making prototypes (the callee callback's import and plan
    /// included) and in Canon's re-plan, printed at exit.</summary>
    internal static readonly System.Diagnostics.Stopwatch StepClock = new(), ProtoClock = new(), CanonClock = new();
    static readonly bool s_times = Environment.GetEnvironmentVariable("IL2WASM_INLINE_TIMES") == "1";
    static int s_imported, s_kept, s_asked;
    static Inline()
    {
        if (s_times)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(
                $"inline times: step {StepClock.ElapsedMilliseconds} ms (prototypes {ProtoClock.ElapsedMilliseconds} ms), canon {CanonClock.ElapsedMilliseconds} ms, {SitesInlined} sites; prototypes asked {s_asked}, imported {s_imported}, kept {s_kept}");
    }

    /// <summary>The facts the callee's own plan had for a node, carried to its copy in the caller (null: a node the
    /// splice made, or one of the caller's own). Plan.Build can start from them: they hold inside the callee
    /// whatever the caller is.</summary>
    public sealed record SourceFact(OwnFact Own, AllocKind Alloc, LoadKind Load, StoreKind Store, Memory.AccessKind Access, ArgConv[]? Args, Variant Callee);

    static readonly ConditionalWeakTable<Body, Dictionary<Node, SourceFact>> s_sourceFacts = new();

    /// <summary>The callee plan's facts for an inlined node of this body (null when none).</summary>
    public static SourceFact? SourceFactOf(Body body, Node n) =>
        s_sourceFacts.TryGetValue(body, out var d) && d.TryGetValue(n, out var f) ? f : null;

    /// <summary>Per caller plan: whether its step ran, and the methods inlined into it.</summary>
    sealed class State
    {
        public bool Done;
        /// <summary>Every method inlined into the caller (nested ones too), in first-inlined order.</summary>
        public readonly List<MethodDesc> Inlined = [];
        public readonly HashSet<MethodDesc> InlinedSet = [];
        public void Add(MethodDesc m) { if (InlinedSet.Add(m)) Inlined.Add(m); }
    }

    /// <summary>The methods inlined into this plan's body (each once, in the order first inlined). Their facts are
    /// the caller's now: lowering records each one's summary (ProgramFacts.Merge) as its own lowering would have, so
    /// the next round's facts still see their stores, calls and constants.</summary>
    public static IReadOnlyList<MethodDesc> InlinedInto(MethodPlan plan) => s_state.TryGetValue(plan, out var st) ? st.Inlined : [];

    static readonly ConditionalWeakTable<MethodPlan, State> s_state = new();

    /// <summary>A callee as it is spliced: its body with the plan stripped (copied per site), and what decides a site.</summary>
    sealed class Proto
    {
        public required Body Body;
        public required MethodPlan Plan;
        public int Size;
        /// <summary>A trace never shows its frame.</summary>
        public bool Hidden;
        /// <summary>Its first effect on every path is a dereference of this (a reference): it raises callvirt's
        /// NullReferenceException where the call would.</summary>
        public bool FirstEffectDerefsThis;
        /// <summary>It dereferences this (a reference) somewhere: only safe when this is known not null.</summary>
        public bool DerefsThis;
        /// <summary>It may throw or take a trace other than by dereferencing this.</summary>
        public bool MayThrow;
        /// <summary>The source facts of the nodes its own nested inlining brought (the others: its plan's).</summary>
        public readonly Dictionary<Node, SourceFact> Facts = new();
        /// <summary>The methods inlined into it, nested ones too.</summary>
        public readonly List<MethodDesc> Inlined = [];
    }

    static readonly ConditionalWeakTable<ProgramSolution, Dictionary<MethodDesc, Proto?>> s_protos = new();

    /// <summary>One inlining step on the caller's planned body: its call sites (in block and node order) are replaced
    /// by the callees' bodies, which <paramref name="callee"/> gives for the entry each site uses (null: not inlined).
    /// A callee's body is already closed under inlining (its own small callees are in it), so one step does the
    /// whole method: the next call returns null. Returns the first site, or null when nothing is inlined (the body is
    /// then unchanged). After a non-null result the body holds no plan: Canon.Run plans it again.</summary>
    public static InlineSite? Step(PlanContext ctx, MethodPlan plan, Func<MethodDesc, Variant, (Body Body, MethodPlan Plan)?> callee)
    {
        // (a late import is outside the solution: nothing is known of its calls)
        if (ctx.Summary is not { } own) return null;
        StepClock.Start();
        try { return StepCore(ctx, plan, callee, own); }
        finally { StepClock.Stop(); }
    }

    static InlineSite? StepCore(PlanContext ctx, MethodPlan plan, Func<MethodDesc, Variant, (Body Body, MethodPlan Plan)?> callee, MethodSummary own)
    {
        // (a type initializer runs once: nothing to gain, and TimerQueue..cctor with CreateTimerQueues inlined leaves the timer
        // queues' objects live at the end of c127_everything_is_freed (a group-runtime path the call does not take): IL2WASM_INLINE_CCTOR=1 inlines in them)
        if (!s_inCctor && ctx.Method.Name.ToString() == ".cctor") return null;
        // (shared canonical code: a body whose lookups name `this` and the instance it runs for is not spliced into another; nor is another into it, where the lookups would read the wrong context)
        if (Il2Wasm.IL.Types.IlContext.CanonEnabled && (ctx.Method.OwningType.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any) || ctx.Method.IsCanonicalMethod(Internal.TypeSystem.CanonicalFormKind.Any) || ctx.Method is Il2Wasm.IL.Lower.ReflectionThunk { Ctor: { } rtm } && rtm.IsCanonicalMethod(Internal.TypeSystem.CanonicalFormKind.Any))) return null;
        var body = ctx.Body;
        var st = s_state.GetValue(plan, _ => new State());
        if (st.Done) return null;
        st.Done = true;
        var sites = new List<(Node Call, MethodDesc Target, Proto P)>();
        int growth = 0, cap = Math.Max(MinGrowth, Size(body));
        foreach (var blk in body.Blocks)
        {
            if (InFilter(blk.Region)) continue;
            foreach (var n in blk.Code)
            {
                if (Candidate(ctx.Solution, own, ctx.Method, n, callee) is not { } c) continue;
                if (growth + c.P.Size > cap) continue;
                if (SitesInlined + sites.Count >= s_limit) continue;
                if (s_skip != null && s_skip.Any(k => $"{ctx.Method} <- {c.Target}".Contains(k))) continue;
                growth += c.P.Size;
                sites.Add((n, c.Target, c.P));
            }
        }
        if (sites.Count == 0) return null;
        if (s_trace) Console.Error.WriteLine($"strip: {ctx.Method} counts {body.Blocks.Sum(x => x.Code.Count(n => n.Op is Opc.Retain or Opc.Release))}");
        Strip(body);
        var facts = s_sourceFacts.GetValue(body, _ => new());
        var touched = new List<Block>();
        var replaced = new Dictionary<Node, Node>();
        (Block Head, Node TailTerm)? first = null;
        foreach (var (call, target, p) in sites)
        {
            var site = Splice(body, call, p, facts, touched, replaced);
            first ??= site;
            st.Add(target);
            foreach (var m in p.Inlined) st.Add(m);
            System.Threading.Interlocked.Increment(ref SitesInlined);
            if (s_trace) Console.Error.WriteLine($"inline: {ctx.Method} <- {target}");
        }
        Finish(body, touched, replaced);
        var f = first!.Value;
        return new InlineSite(sites[0].Call, sites[0].Target, f.Head, f.TailTerm.Block);
    }

    /// <summary>A call node that may be inlined, with its target and the target's prototype (the site's own checks
    /// included; the size caps are the caller's).</summary>
    static (MethodDesc Target, Proto P)? Candidate(ProgramSolution sol, MethodSummary origin, MethodDesc caller, Node n, Func<MethodDesc, Variant, (Body Body, MethodPlan Plan)?> callee)
    {
        if (n.Op != Opc.Call || n.X is not MethodDesc m) return null;
        bool knownNonNull = n.A.Length > 0 && (IsKnownNonNull(n.A[0]) || n.NonNullThis);
        if ((CallKind)n.Sub != CallKind.Direct)
        {
            // (devirtualized: the receiver is made right here, its type exact)
            if (s_noDevirt || n.A.Length == 0 || n.A[0].Op != Opc.NewObj) return null;
            var targets = sol.CallTargets(n);
            if (targets.Count != 1) return null;
            m = targets[0];
        }
        if (m == caller || origin.Intrinsics.Contains(m)) return null;
        // (an Interlocked or Volatile operation on a location: the call site checks the location for null, FunctionLowering.Call; a body inlined there would not)
        if (m.OwningType is MetadataType lot && lot.GetNamespace() == "System.Threading" && lot.GetName() is "Interlocked" or "Volatile" && m.Signature.Length > 0 && m.Signature[0].IsByRef) return null;
        if (ProtoOf(sol, m, callee) is not { } p) return null;
        if (!SiteFits(n, p, knownNonNull)) return null;
        return (m, p);
    }

    /// <summary>After the splices: the straight chains they made joined, the replaced calls' uses given their results,
    /// the blocks numbered again.</summary>
    static void Finish(Body body, List<Block> touched, Dictionary<Node, Node> replaced)
    {
        // (a call's block with the callee's entry, a lone return's block with the rest of the call's block)
        var gone = new HashSet<Block>();
        foreach (var x in touched) if (!gone.Contains(x)) MergeChain(body, x, gone);
        if (gone.Count > 0) body.Blocks.RemoveAll(gone.Contains);
        if (replaced.Count > 0)
            foreach (var x in body.Blocks)
            {
                foreach (var n in x.Phis) Resolve(n, replaced);
                foreach (var n in x.Code) Resolve(n, replaced);
            }
        for (int i = 0; i < body.Blocks.Count; i++) body.Blocks[i].Id = i;
    }

    static void Resolve(Node n, Dictionary<Node, Node> replaced)
    {
        for (int k = 0; k < n.A.Length; k++)
            while (replaced.TryGetValue(n.A[k], out var r)) n.A[k] = r;
    }

    /// <summary>Takes a plan out of a body: its Retain and Release nodes, the keepers it inserted, and the Moves bits.</summary>
    internal static void Strip(Body body)
    {
        foreach (var blk in body.Blocks)
        {
            // (the keepers the plan inserted go too: its Takes after calls, its Hold or HoldFrom before a return. A callee's Hold copied into its caller
            // was never taken: nothing there takes it, the holds went round the ring and pushed older ones out, whose arrays were freed early)
            blk.Code.RemoveAll(n => n.Op is Opc.Retain or Opc.Release || Il2Wasm.IL.Memory.Plan.IsInserted(n));
            foreach (var n in blk.Phis) n.Moves = 0;
            foreach (var n in blk.Code) n.Moves = 0;
        }
    }

    static int Size(Body body)
    {
        int s = 0;
        foreach (var blk in body.Blocks)
        {
            s += blk.Phis.Count;
            foreach (var n in blk.Code) if (n.Op is not (Opc.Arg or Opc.Br or Opc.Retain or Opc.Release)) s++;
        }
        return s;
    }

    static bool InFilter(Region? r)
    {
        for (; r != null; r = r.Parent) if (r.Kind == RegionKind.Filter) return true;
        return false;
    }

    /// <summary>A reference that cannot be null: an object made here (newobj, a box, a string literal).</summary>
    static bool IsKnownNonNull(Node v) => v.Kind == VK.Ref && v.Op is Opc.NewObj or Opc.LdStr or Opc.Box
        && !(v.Op == Opc.Box && v.X is TypeDesc { IsNullable: true });

    static bool SiteFits(Node call, Proto p, bool knownNonNull)
    {
        // (struct values: only those with no references, whose arguments the callee only reads: Shaped)
        if (call.Kind == VK.Struct && (s_noStructs || Kinds.Counted(call.Type!))) return false;
        // (a call's address result keeps the objects of its arguments to the result's last use, by Ownership's
        // rules for calls: a returned byref or pointer, and the runtime's integer addresses Rt.AddressOf, ArrayData and
        // StringData. Inlined, only the derivations the body shows would keep them: an object could be freed under
        // its address)
        if (call.Kind == VK.Ptr || IsAddressOf(p.Body.Method)) return false;
        var args = p.Body.Args;
        if (args.Length != call.A.Length) return false;
        for (int i = 0; i < args.Length; i++)
        {
            // (a struct argument is the address of a copy in the callee: its variable, which it only reads)
            if (call.A[i].Kind == VK.Struct) { if (s_noStructs || args[i].Kind != VK.Ptr || Kinds.Counted(call.A[i].Type!) || !p.Body.Vars.Any(v => v.ArgIndex == i)) return false; }
            else if (call.A[i].Kind != args[i].Kind) return false;
        }
        bool refThis = args.Length > 0 && !p.Body.Method.Signature.IsStatic && args[0].Kind == VK.Ref;
        if (refThis && call.Ovf && !knownNonNull && !p.FirstEffectDerefsThis && !s_nullBreak && (s_noNullSplit || NullThrower(p.Body.Method) == null)) return false;
        if (p.Hidden && !s_noHidden) return true;
        // (with inline frames (Node.Inl) a trace taken inside the inlined body shows the callee's frame where the call
        // was, as a call would; without them, a callee that may throw is not inlined)
        if (p.MayThrow && !s_traceBreak && NoScopes) return false;
        // (a `call` of an instance method can pass null: the callee's dereference throws in its own frame, which the
        // inline frame shows)
        if (p.DerefsThis && !(knownNonNull || call.Ovf) && !s_traceBreak) return false;
        return true;
    }

    /// <summary>IL2WASM_NO_NULL_SPLIT=1: a callvirt whose receiver may be null and whose callee does not first read `this` is not inlined, as
    /// before.</summary>
    static readonly bool s_noNullSplit = Environment.GetEnvironmentVariable("IL2WASM_NO_NULL_SPLIT") == "1";

    /// <summary>The runtime's throw of a NullReferenceException (Il2Wasm.Runtime.ThrowHelpers.NullReference, what lowering's own null
    /// checks call), or null.</summary>
    static MethodDesc? NullThrower(MethodDesc any)
    {
        if (s_nullThrower is { } known && known.Context == any.Context) return known;
        MethodDesc? m = null;
        try { m = (any.Context.SystemModule.GetType("Il2Wasm.Runtime"u8, "ThrowHelpers"u8, throwIfNotFound: false) as MetadataType)?.GetMethod("NullReference"u8, null); }
        catch (TypeSystemException) { }
        if (m == null || !m.Signature.IsStatic || m.Signature.Length != 0 || !m.Signature.ReturnType.IsVoid) return null;
        return s_nullThrower = m;
    }
    static MethodDesc? s_nullThrower;

    /// <summary>Sites inlined behind an explicit null test of the receiver.</summary>
    public static int NullSplits;

    /// <summary>A callvirt inlined where its receiver may be null and the callee's first effect is not a read of `this`: .NET throws at the
    /// call, before the callee runs, so the call's block tests the receiver and throws there (a direct call of the runtime's throw, then
    /// unreachable: no return into the caller's loop), as NativeAOT's inliner leaves an explicit null check.</summary>
    static bool NeedsNullSplit(Node call, Proto p) =>
        !s_nullBreak && call.Ovf && call.A.Length > 0 && call.A[0].Kind == VK.Ref && !p.Body.Method.Signature.IsStatic && p.Body.Args.Length > 0 && p.Body.Args[0].Kind == VK.Ref
        && !IsKnownNonNull(call.A[0]) && !call.NonNullThis && !p.FirstEffectDerefsThis;

    /// <summary>Ownership.IsAddressOf's methods: an int result that keeps its object as an address does.</summary>
    static bool IsAddressOf(MethodDesc m) => m.OwningType is MetadataType t && t.GetName() == "Rt" && t.GetNamespace() == "Il2Wasm.Runtime"
        && m.GetName() is "AddressOf" or "ArrayData" or "StringData";

    // ------------------------------------------------------------------ the callee

    static Proto? ProtoOf(ProgramSolution sol, MethodDesc m, Func<MethodDesc, Variant, (Body Body, MethodPlan Plan)?> callee)
    {
        var cache = s_protos.GetValue(sol, _ => new());
        if (cache.TryGetValue(m, out var p)) return p;
        s_asked++;
        // (while it is made, a recursive request gets none: recursion is never inlined)
        cache[m] = null;
        bool outer = !ProtoClock.IsRunning;
        if (outer) ProtoClock.Start();
        try { p = MakeProto(sol, m, callee); }
        finally { if (outer) ProtoClock.Stop(); }
        cache[m] = p;
        return p;
    }

    static Proto? MakeProto(ProgramSolution sol, MethodDesc m, Func<MethodDesc, Variant, (Body Body, MethodPlan Plan)?> callee)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return null;
        if (em.IsNoInlining || em.IsSynchronized || em.IsPInvoke || em.IsInternalCall || em.IsRuntimeImplemented || em.IsAbstract) return null;
        if (TriggersCctor(m)) return null;
        if (sol.Summary(m) is not { } sum || sum.ObservesLifetime) return null;
        // (a part list's methods that add or remove an element: their calls are wrapped, where the owner is known)
        if (sol.GroupFacts is { } gfacts && gfacts.PartListTypes.Contains(m.OwningType) && PartListNames.Wrapped.Contains(m.GetName())) return null;
        int limit = em.IsAggressiveInlining ? 2 * s_budget : s_budget;
        // (a body whose IL is far longer than the budget is not imported to be measured: compile time. An IL
        // instruction makes at most one node, and the shortest take one byte, but most take more; ILBytesPerNode
        // bytes a node leaves room for what the import's decided branches remove)
        if (Internal.IL.EcmaMethodIL.Create(em) is { } il && il.GetILBytes().Length > ILBytesPerNode * limit) return null;
        // (the body the reach phase imported, while lowering has not taken it: copied and planned here; else imported
        // again through the callback. Both are the import lowering would lower)
        Body body;
        MethodPlan plan;
        if (sol.HeldBody(m) is { } held)
        {
            if (!Shaped(held) || Size(held) > limit) return null;
            body = Clone(held).Item1;
            plan = Memory.Plan.Build(new PlanContext(m, body, sol, Variant.Entry));
        }
        else
        {
            s_imported++;
            if (callee(m, Variant.Entry) is not { } c) return null;
            body = c.Body; plan = c.Plan;
        }
        if (!Shaped(body)) return null;
        Strip(body);
        var entry = body.Blocks[0];
        if (entry.Preds.Count > 0 || entry.Phis.Count > 0) return null;
        if (!body.Blocks.Any(x => x.Term?.Op == Opc.Ret)) return null;
        var p = new Proto { Body = body, Plan = plan, Size = Size(body), Hidden = IsHiddenFrame(m) };
        if (p.Size > limit) return null;
        // its own callees, by the same rules, as long as it stays within its budget
        var touched = new List<Block>();
        var replaced = new Dictionary<Node, Node>();
        foreach (var blk in body.Blocks.ToList())
            foreach (var n in blk.Code.ToList())
            {
                if (Candidate(sol, sum, m, n, callee) is not { } nc) continue;
                if (p.Size - 1 + nc.P.Size > limit) continue;
                p.Size += nc.P.Size - 1;
                Splice(body, n, nc.P, p.Facts, touched, replaced);
                if (!p.Inlined.Contains(nc.Target)) p.Inlined.Add(nc.Target);
                foreach (var x in nc.P.Inlined) if (!p.Inlined.Contains(x)) p.Inlined.Add(x);
            }
        Finish(body, touched, replaced);
        p.Size = Size(body);
        var thisArg = !m.Signature.IsStatic && body.Args.Length > 0 && body.Args[0].Kind == VK.Ref ? body.Args[0] : null;
        foreach (var blk in body.Blocks)
            foreach (var n in blk.Phis.Concat(blk.Code))
            {
                if (n.Op is Opc.CatchVal or Opc.Leave or Opc.EndFinally or Opc.EndFilter or Opc.LocAlloc or Opc.Rethrow) return null;
                // (the returned value is the call's: of the return type's kind)
                if (n.Op == Opc.Ret && (n.A.Length > 0 ? n.A[0].Kind != Kinds.Of(m.Signature.ReturnType) : !m.Signature.ReturnType.IsVoid)) return null;
                switch (Throws(sol, n, thisArg))
                {
                    case Effect.DerefThis: p.DerefsThis = true; break;
                    case Effect.MayThrow: p.MayThrow = true; break;
                }
            }
        // (a body that works on the int address of an object (Rt.AddressOf: Il2WasmArrays.GetLength): its arithmetic is not followed, so the object it reads would be released before the read once the body is part of its caller: a callee that may throw is inlined only with its own call keeping the object)
        if (p.MayThrow && body.Blocks.Any(bb => bb.Code.Any(Ownership.IsAddressOf))) return null;
        // (the runtime's own code and Array's, written for the old front end's lifetimes (raw addresses of objects, borrowed and
        // taken values): a callee of those that may throw is not inlined, as before inline frames: Array.GetValue of a reflected
        // array, r52_reflected_arrays checked)
        if (p.MayThrow && m.OwningType is MetadataType rto && (rto.GetNamespace().StartsWith("Il2Wasm.Runtime") || rto.GetNamespace() == "System" && rto.GetName() == "Array")) return null;
        if (thisArg != null) p.FirstEffectDerefsThis = FirstEffectDerefsThis(body, thisArg, sol);
        s_kept++;
        return p;
    }

    /// <summary>A body the splice can copy: no regions but its root, no localloc, and no variables but struct
    /// arguments it only reads.</summary>
    static bool Shaped(Body b)
    {
        if (b.Regions.Count > 1 || b.UsesLocAlloc || b.FiltersOnePass) return false;
        if (b.Vars.Count == 0) return true;
        bool anyStruct = false;
        for (int i = 0; i < b.Vars.Count; i++)
        {
            var v = b.Vars[i];
            if (ScalarArgCopy(b, i)) continue;
            if (s_noStructs || v.ArgIndex < 0 || v.Kind != VK.Struct || Kinds.Counted(v.Type)) return false;
            anyStruct = true;
        }
        if (!anyStruct) return true;
        // (each use of a struct argument's variable: read whole, or its address the base of an ldfld and nothing else)
        foreach (var x in b.Blocks)
            foreach (var n in x.Phis.Concat(x.Code))
            {
                if (n.Op == Opc.VarSt && b.Vars[(int)n.I].ArgIndex >= 0) return false;
                for (int k = 0; k < n.A.Length; k++)
                    if (n.A[k].Op == Opc.LocA && b.Vars[(int)n.A[k].I].ArgIndex >= 0 && !(n.Op == Opc.LdFld && k == 0) && !(s_structsBreak && n.Op is Opc.StFld or Opc.LdFldA && k == 0)) return false;
            }
        return true;
    }

    /// <summary>IL2WASM_NO_INLINE_ARG_COPIES=1: a callee with a number argument whose address it takes is not inlined, as before.</summary>
    static readonly bool s_noArgCopies = Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_ARG_COPIES") == "1";

    /// <summary>A number argument whose address the callee takes (`x.Equals(y)` on an int parameter of GenericEqualityComparer&lt;int&gt;.Equals,
    /// `obj.GetHashCode()`): the importer copies it into a variable at the entry, and the entry's store is the first thing that names
    /// the variable. Spliced, the variable becomes one of the caller's own (Splice), set at each inlined entry as the call set it, so
    /// the callee's zero-initialized locals are not needed.</summary>
    static bool ScalarArgCopy(Body b, int slot)
    {
        if (s_noArgCopies) return false;
        var v = b.Vars[slot];
        if (v.ArgIndex >= 0 || v.Kind is not (VK.I32 or VK.I64 or VK.F32 or VK.F64) || Kinds.Counted(v.Type)) return false;
        foreach (var n in b.Blocks[0].Code)
        {
            if (n.Op == Opc.VarSt && (int)n.I == slot) return n.A.Length == 1 && n.A[0].Op == Opc.Arg;
            if (n.Op is Opc.VarLd or Opc.LocA && (int)n.I == slot) return false;
            foreach (var a in n.A) if (a.Op is Opc.VarLd or Opc.LocA && (int)a.I == slot) return false;
        }
        return false;
    }

    /// <summary>The struct arguments' variables read in the callee's copy: the caller's values (VarLd and LocA of
    /// argument i, the copy at an address, become the struct value the call passes).</summary>
    static void StructArgs(Body cb, Node call, Dictionary<Node, Node> subst, HashSet<Node> gone)
    {
        if (cb.Vars.Count == 0) return;
        foreach (var x in cb.Blocks)
            foreach (var n in x.Code)
                if (n.Op is Opc.VarLd or Opc.LocA && cb.Vars[(int)n.I].ArgIndex is int ai and >= 0)
                {
                    subst[n] = call.A[ai];
                    gone.Add(n);
                }
    }

    /// <summary>A call of it runs a .cctor check (Statics.CctorCheckForCall).</summary>
    static bool TriggersCctor(MethodDesc m) =>
        !m.IsStaticConstructor && (m.Signature.IsStatic || m.IsConstructor || m.OwningType.IsValueType)
        && m.OwningType is MetadataType { IsBeforeFieldInit: false } t && t.GetStaticConstructor() != null && !Preinited(t)
        || m.IsStaticConstructor;

    /// <summary>The type's static constructor ran at compile time (Lower/Preinit): no check at its accesses, nothing to throw.
    /// Set by the compiler around the inliner (IL2WASM_NO_PREINIT_INLINE=1: not).</summary>
    [ThreadStatic] public static Func<TypeDesc, bool>? PreinitedType;
    static bool Preinited(TypeDesc t) => PreinitedType?.Invoke(t) ?? false;

    /// <summary>A frame no trace shows (DebugInfo.IsHiddenFrame).</summary>
    static bool IsHiddenFrame(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return true;
        if (m.OwningType.IsDelegate && m.GetName() == "Invoke") return true;
        if (em.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute")) return true;
        for (var t = (MetadataType?)em.OwningType; t != null; t = t.ContainingType)
        {
            if (t is EcmaType et && et.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute")) return true;
            if (t.ContainingType == null && t.GetNamespace().StartsWith("Il2Wasm.Runtime", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    enum Effect { None, DerefThis, MayThrow }

    /// <summary>Whether an operation can raise an exception or take a trace (lowering's checks: a reference's
    /// dereference checks null, an address's does not).</summary>
    static Effect Throws(ProgramSolution sol, Node n, Node? thisArg)
    {
        switch (n.Op)
        {
            case Opc.Const: case Opc.Arg: case Opc.LdNull: case Opc.LdStr: case Opc.Phi: case Opc.Cmp: case Opc.Un:
            case Opc.Br: case Opc.BrIf: case Opc.Switch: case Opc.Ret: case Opc.Retain: case Opc.Release:
            case Opc.IsInst: case Opc.Box: case Opc.SizeOf: case Opc.LdFtn: case Opc.LdInd: case Opc.StInd:
            case Opc.LdObj: case Opc.InitObj: case Opc.CpBlk: case Opc.InitBlk:
            case Opc.VarLd: case Opc.LocA: // (a struct argument's variable, read: Shaped)
                return n.Op is Opc.LdObj or Opc.InitObj or Opc.LdInd or Opc.StInd && n.A.Length > 0 && n.A[0].Kind == VK.Ref ? Effect.MayThrow : Effect.None;
            case Opc.Bin:
                if (n.Ovf) return Effect.MayThrow;
                return (BinOp)n.Sub is BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn && n.Kind is VK.I32 or VK.I64 or VK.Ptr ? Effect.MayThrow : Effect.None;
            case Opc.Conv:
                return n.Ovf ? Effect.MayThrow : Effect.None;
            case Opc.LdFld: case Opc.StFld: case Opc.LdFldA:
                if (n.A[0].Kind != VK.Ref) return Effect.None;
                return n.A[0] == thisArg ? Effect.DerefThis : Effect.MayThrow;
            case Opc.LdSFld: case Opc.StSFld: case Opc.LdSFldA:
                return n.X is FieldDesc f && (f.OwningType.GetStaticConstructor() == null || Preinited(f.OwningType)) ? Effect.None : Effect.MayThrow;
            case Opc.NewObj when n.Kind == VK.Struct && n.X is MethodDesc ctor && !s_noStructs:
                // (a struct made by its constructor: a direct call on the new value's address)
                return TriggersCctor(ctor) || sol.Summary(ctor) is not { MayThrow: false, ObservesLifetime: false } ? Effect.MayThrow : Effect.None;
            case Opc.Call when n.X is MethodDesc t && (CallKind)n.Sub == CallKind.Direct:
                // (the local summary is enough: any call makes a summary MayThrow, so one that is not makes no calls, and its
                // solved facts are its own; reading them here does not start the whole-program solve)
                if (TriggersCctor(t) || sol.Summary(t) is not { MayThrow: false, ObservesLifetime: false }) return Effect.MayThrow;
                if (n.Ovf && n.A.Length > 0 && n.A[0].Kind == VK.Ref) return n.A[0] == thisArg ? Effect.DerefThis : Effect.MayThrow;
                return Effect.None;
            default:
                return Effect.MayThrow;
        }
    }

    /// <summary>The first operation with an effect, on the straight path from the entry, is a dereference of this.</summary>
    static bool FirstEffectDerefsThis(Body body, Node thisArg, ProgramSolution sol)
    {
        var blk = body.Blocks[0];
        var seen = new HashSet<Block>();
        while (seen.Add(blk))
        {
            foreach (var n in blk.Code)
            {
                if (n.Op is Opc.LdFld or Opc.StFld or Opc.LdFldA && n.A[0] == thisArg) return true;
                if (n.Op == Opc.Call && (CallKind)n.Sub == CallKind.Direct && n.Ovf && n.A.Length > 0 && n.A[0] == thisArg) return true;
                if (n.Op == Opc.Br) break;
                if (n.Op is Opc.Const or Opc.Arg or Opc.LdNull or Opc.LdStr or Opc.Cmp or Opc.Un) continue;
                if (n.Op == Opc.Bin && Throws(sol, n, null) == Effect.None) continue;
                if (n.Op == Opc.Conv && !n.Ovf) continue;
                return false;
            }
            if (blk.Term?.Op != Opc.Br || blk.Succs.Count != 1) return false;
            blk = blk.Succs[0];
        }
        return false;
    }

    // ------------------------------------------------------------------ the splice

    /// <summary>Puts a copy of the prototype's body in place of the call (the call's uses are recorded in
    /// <paramref name="replaced"/>, and Finish gives them the result). Returns the call's block and the terminator of
    /// the rest of it.</summary>
    static (Block, Node) Splice(Body body, Node call, Proto p, Dictionary<Node, SourceFact> facts, List<Block> touched, Dictionary<Node, Node> replaced)
    {
        var (cb, map) = Clone(p.Body);
        foreach (var (src, copy) in map)
            facts[copy] = p.Facts.TryGetValue(src, out var sf) ? sf
                : new SourceFact(p.Plan.Own[src], p.Plan.Allocs[src], p.Plan.Loads[src], p.Plan.Stores[src], p.Plan.Accesses[src], p.Plan.Args[src], p.Plan.Callees[src]);
        var blk = call.Block;
        int at = blk.Code.IndexOf(call);
        var region = blk.Region;
        // the rest of the call's block
        var tail = NewBlock(body, region);
        for (int i = at + 1; i < blk.Code.Count; i++) { blk.Code[i].Block = tail; tail.Code.Add(blk.Code[i]); }
        blk.Code.RemoveRange(at, blk.Code.Count - at);
        tail.Succs.AddRange(blk.Succs);
        foreach (var s in blk.Succs.Distinct()) for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == blk) s.Preds[i] = tail;
        blk.Succs.Clear();
        // the callee's blocks, in the call's region; its arguments are the call's operands
        var subst = new Dictionary<Node, Node>();
        for (int i = 0; i < cb.Args.Length; i++) subst[cb.Args[i]] = call.A[i];
        var gone = new HashSet<Node>();
        StructArgs(cb, call, subst, gone);
        // (a number argument's copy, Shaped's ScalarArgCopy: a variable of the caller's own, one per site)
        Dictionary<int, int>? slots = null;
        for (int i = 0; i < cb.Vars.Count; i++)
            if (cb.Vars[i].ArgIndex < 0)
            {
                (slots ??= [])[i] = body.Vars.Count;
                body.Vars.Add(new Var { Kind = cb.Vars[i].Kind, Type = cb.Vars[i].Type, InFrame = cb.Vars[i].InFrame });
            }
        var rets = new List<(Block, Node?)>();
        // (the callee's frame, inside the call's own; the callee's nodes keep their IL offsets, in the callee)
        // (a callee that cannot throw by itself, whose only fault is a null this of a callvirt: .NET's JIT has inlined it, so a trace names the caller; it gets no frame)
        var frame = NoScopes || !p.MayThrow ? null : new InlineFrame(p.Body.Method, call.ILOffset, call.Inl);
        foreach (var x in cb.Blocks)
        {
            x.Id = body.Blocks.Count; x.ILStart = -1; x.Region = region;
            region.Blocks.Add(x); body.Blocks.Add(x);
            x.Code.RemoveAll(n => n.Op == Opc.Arg || gone.Contains(n));
            foreach (var n in x.Phis.Concat(x.Code))
            {
                n.Id = body.NextId();
                if (slots != null && n.Op is Opc.VarLd or Opc.VarSt or Opc.LocA && slots.TryGetValue((int)n.I, out int ns)) n.I = ns;
                if (frame == null) { n.ILOffset = call.ILOffset; n.Inl = call.Inl; }
                else if (n.ILOffset >= 0) n.Inl = InlineFrame.Rebase(n.Inl, frame);
                for (int k = 0; k < n.A.Length; k++) if (subst.TryGetValue(n.A[k], out var r)) n.A[k] = r;
            }
            if (x.Term is { Op: Opc.Ret } ret)
            {
                rets.Add((x, ret.A.Length > 0 ? ret.A[0] : null));
                x.Code[^1] = new Node { Op = Opc.Br, Kind = VK.Void, Block = x, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
                x.Succs.Clear(); x.Succs.Add(tail); tail.Preds.Add(x);
            }
        }
        // (a callee fact whose borrow is rooted in a value (BorrowPath Val: a node's Id) names the callee's own node: its copy now has
        // another Id, and the old number would name some node of the caller's body, whose root the plan would then keep alive
        // and release as the borrow's: c082_parent_links with inline frames. The root's copy, or no borrow from the callee)
        var copyOfId = new Dictionary<int, Node>();
        foreach (var (src, copy) in map) copyOfId[src.Id] = copy;
        foreach (var (src, copy) in map)
            if (facts.TryGetValue(copy, out var sf0) && sf0.Own.Path is { Root: RootKind.Val } vp)
            {
                if (s_valRootTrace) Console.Error.WriteLine($"inline: val-rooted fact of {p.Body.Method} node {src.Op} (root id {vp.Index} -> {(copyOfId.TryGetValue(vp.Index, out var rr) ? rr.Id.ToString() : "none")}, frames {(NoScopes ? "off" : "on")}, may throw {p.MayThrow})");
                facts[copy] = sf0 with { Own = copyOfId.TryGetValue(vp.Index, out var rc) ? new OwnFact(sf0.Own.Kind, new BorrowPath(RootKind.Val, rc.Id, vp.Steps)) : new OwnFact(OwnKind.Owned, null) };
            }
        // the call's block branches into the callee's entry
        var entry = cb.Blocks[0];
        if (NeedsNullSplit(call, p) && NullThrower(p.Body.Method) is { } thrower)
        {
            // (a receiver that may be null: tested here, the throw in a block of its own, as the call itself would have thrown)
            Node New(Opc op, VK k, StackType stk, Block at, params Node[] a) => new Node { Op = op, Kind = k, SType = stk, A = a, Block = at, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
            var lnull = New(Opc.LdNull, VK.Ref, StackType.ObjRef, blk);
            var ne = New(Opc.Cmp, VK.I32, StackType.Int32, blk, call.A[0], lnull); ne.Sub = (byte)CmpOp.Ne;
            blk.Code.AddRange([lnull, ne, New(Opc.BrIf, VK.Void, StackType.None, blk, ne)]);
            var nb = NewBlock(body, region);
            var th = New(Opc.Call, VK.Void, StackType.None, nb); th.X = thrower; th.Sub = (byte)CallKind.Direct;
            nb.Code.AddRange([th, New(Opc.Unreachable, VK.Void, StackType.None, nb)]);
            blk.Succs.Add(entry); entry.Preds.Add(blk);
            blk.Succs.Add(nb); nb.Preds.Add(blk);
            System.Threading.Interlocked.Increment(ref NullSplits);
        }
        else
        {
            blk.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = blk, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
            blk.Succs.Add(entry); entry.Preds.Add(blk);
        }
        touched.Add(blk);
        foreach (var (rb, _) in rets) touched.Add(rb);
        // the result: the one returned value, or a phi of them
        if (call.HasValue)
        {
            Node result;
            if (rets.Count == 1) result = rets[0].Item2!;
            else
            {
                result = new Node { Op = Opc.Phi, Kind = call.Kind, SType = call.SType, Type = call.Type, Block = tail, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl, A = rets.Select(r => r.Item2!).ToArray() };
                tail.Phis.Add(result);
            }
            replaced[call] = result;
        }
        return (blk, tail.Code[^1]);
    }

    /// <summary>Joins a block and its successor while the block ends in a branch to a block that only it reaches, in
    /// the same region, with no phis and not a region's entry.</summary>
    static void MergeChain(Body body, Block a, HashSet<Block> gone)
    {
        while (a.Term is { Op: Opc.Br } && a.Succs.Count == 1)
        {
            var b = a.Succs[0];
            if (b == a || b.Preds.Count != 1 || b.Phis.Count > 0 || b.Region != a.Region || b == body.Blocks[0]) return;
            foreach (var r in body.Regions) if (r.Entry == b) return;
            a.Code.RemoveAt(a.Code.Count - 1);
            foreach (var n in b.Code) { n.Block = a; a.Code.Add(n); }
            a.Succs.Clear(); a.Succs.AddRange(b.Succs);
            foreach (var s in b.Succs.Distinct()) for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == b) s.Preds[i] = a;
            gone.Add(b); b.Region.Blocks.Remove(b);
        }
    }

    static Block NewBlock(Body body, Region region)
    {
        var x = new Block { Id = body.Blocks.Count, ILStart = -1, Region = region };
        region.Blocks.Add(x);
        body.Blocks.Add(x);
        return x;
    }

    /// <summary>A copy of a body with no regions or variables (blocks, nodes and arguments; the region is set by the
    /// splice), and the map from each node to its copy.</summary>
    static (Body, Dictionary<Node, Node>) Clone(Body src)
    {
        // (a root region of its own: planning the copy adds blocks to its region)
        var root = new Region { Kind = RegionKind.Root, Start = src.Root.Start, End = src.Root.End };
        var dst = new Body { Method = src.Method, Root = root };
        dst.Regions.Add(root);
        foreach (var v in src.Vars) dst.Vars.Add(new Var { Kind = v.Kind, Type = v.Type, InFrame = v.InFrame, ArgIndex = v.ArgIndex });
        var bmap = new Dictionary<Block, Block>();
        foreach (var x in src.Blocks) { var y = new Block { Id = x.Id, ILStart = x.ILStart, Region = root }; bmap[x] = y; root.Blocks.Add(y); }
        root.Entry = bmap[src.Blocks[0]];
        var nmap = new Dictionary<Node, Node>();
        foreach (var x in src.Blocks)
            foreach (var n in x.Phis.Concat(x.Code))
                nmap[n] = new Node
                {
                    Op = n.Op, Kind = n.Kind, SType = n.SType, Type = n.Type, X = n.X, I = n.I, D = n.D, Sub = n.Sub, Ovf = n.Ovf,
                    Unsigned = n.Unsigned, Small = n.Small, Volatile = n.Volatile, Block = bmap[x], Id = dst.NextId(), ILOffset = n.ILOffset, Inl = n.Inl,
                };
        foreach (var x in src.Blocks)
        {
            var y = bmap[x];
            foreach (var n in x.Phis) y.Phis.Add(nmap[n]);
            foreach (var n in x.Code) y.Code.Add(nmap[n]);
            foreach (var s in x.Succs) y.Succs.Add(bmap[s]);
            foreach (var s in x.Preds) y.Preds.Add(bmap[s]);
            dst.Blocks.Add(y);
        }
        foreach (var (o, c) in nmap) c.A = o.A.Select(a => nmap.TryGetValue(a, out var m) ? m : a).ToArray();
        dst.Args = src.Args.Select(a => nmap.TryGetValue(a, out var m) ? m : a).ToArray();
        return (dst, nmap);
    }
}
