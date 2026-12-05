#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Finalizers and weak references (SPEC 4.4), through the runtime the operation-tree front end drove
// (Boundary/ObjectMarks.cs, GC.Mono.cs, GCHandle.Mono.cs, DependentHandle.cs): the compiler's part is the destroy
// path. An object of a class with a finalizer, at its last release:
//   - ObjectMarks.OnFinalize clears the short weak handles to it (before the finalizer, as .NET clears them);
//   - unless it was finalized before or GC.SuppressFinalize skipped it (Rt.FinalizedBit, the header bit CoreCLR's
//     BIT_SBLK_FINALIZER_RUN is: an object its finalizer brought back is not finalized again unless
//     GC.ReRegisterForFinalize asks), the finalizer runs with a temporary count of 1; if the count is more
//     afterwards, the finalizer stored the object somewhere and it lives on (the temporary count goes like any);
//   - ObjectMarks.OnDestroy clears what is left (handles that track resurrection, a ConditionalWeakTable's entries);
//   - then its references are released and its memory freed.
// The marks are compiled in only when the program sets one (ObjectMarks.SetAt is reached); without them only the
// finalizer's part is there. In IL a C# destructor already calls its base class's (try { body } finally
// { base.Finalize(); }), so the most derived override is the one call (the operation-tree front end called the chain
// itself: Roslyn's operations leave the base call out).
// A finalizer runs as .NET's finalizer thread (SPEC 4.4, docs/MEMORY-IR.md 6.9): FinalizerThread.Enter before it and
// Leave after it (Boundary/FinalizerThread.cs) switch the thread statics, and so the current thread, its execution
// context and the owner Monitor records, to the finalizer thread's; an exception that escapes it is reported to the
// host and ends the instance (FinalizerThread.Escaped), as it ends the process under .NET. Only a destroy that runs a
// finalizer pays for it.
public sealed partial class IlCompiler
{
    readonly HashSet<TypeDesc> _finRequested = [];
    bool _marks;
    MethodDesc? _onDestroy, _onFinalize;
    WasmFunction? _finEnter, _finLeave, _finEscaped;

    /// <summary>The finalizer an object of the type runs (the most derived override of Object.Finalize), or null.</summary>
    internal static MethodDesc? FinalizerOf(TypeDesc x) =>
        x is DefType { IsValueType: false, IsInterface: false } && !x.IsArray && !x.IsString && !x.IsObject ? x.GetFinalizer() : null;

    /// <summary>Each constructed type's finalizer is compiled; the marks' destroy hooks once a mark can be set. True
    /// when anything new was queued (ResolveDispatch's fixed point).</summary>
    bool RequestFinalizers()
    {
        bool any = false;
        foreach (var x in _constructedOrder.ToList())
        {
            if (!_finRequested.Add(x)) continue;
            if (FinalizerOf(x) is { } fin && !_functions.ContainsKey(fin)) { FunctionFor(fin); any = true; }
            if (_finEnter == null && FinalizerOf(x) != null && TryCoreMethod("Il2Wasm.Runtime", "FinalizerThread", "Enter") is { } enter)
            {
                _finEnter = FunctionFor(enter);
                _finLeave = FunctionFor(CoreMethod("Il2Wasm.Runtime", "FinalizerThread", "Leave"));
                _finEscaped = FunctionFor(CoreMethod("Il2Wasm.Runtime", "FinalizerThread", "Escaped"));
                any = true;
            }
        }
        if (!_marks && TryCoreMethod("Il2Wasm.Runtime", "ObjectMarks", "SetAt") is { } set && _functions.ContainsKey(set))
        {
            _marks = true;
            _onDestroy = CoreMethod("Il2Wasm.Runtime", "ObjectMarks", "OnDestroy");
            _onFinalize = CoreMethod("Il2Wasm.Runtime", "ObjectMarks", "OnFinalize");
            FunctionFor(_onDestroy); FunctionFor(_onFinalize);
            // (a group that goes clears the weak handles to all its members first: Rt.WeakDyingAll, Lower/Groups.cs)
            if (Groups.Any) { FunctionFor(CoreMethod("Il2Wasm.Runtime", "ObjectMarks", "Any")); FunctionFor(CoreMethod("Il2Wasm.Runtime", "ObjectMarks", "WeakDying")); }
            any = true;
        }
        return any;
    }

    FieldDesc? _marksCount;
    /// <summary>ObjectMarks.OnDestroy(local 0), its result dropped, called only when some object has a mark (its own first test, ObjectMarks.s_count == 0,
    /// returns at once: a call for every object that dies, in a program that never marks one). IL2WASM_NO_INLINE_MARKS_CHECK=1: the call always.</summary>
    void EmitOnDestroy(Emitter e)
    {
        if (!s_noInlineMarksCheck)
        {
            var t = _ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes("Il2Wasm.Runtime"), System.Text.Encoding.UTF8.GetBytes("ObjectMarks"), throwIfNotFound: true);
            _marksCount ??= t.GetFields().FirstOrDefault(f => f.IsStatic && f.GetName() == "s_count");
        }
        if (_marksCount != null && !s_noInlineMarksCheck) { EmitStaticAddr(e, _marksCount); e.Load(WOp.I32Load); e.If(); }
        e.Get(0); e.Call(FunctionFor(_onDestroy!)); e.Op(WOp.Drop);
        if (_marksCount != null && !s_noInlineMarksCheck) e.End();
    }
    /// <summary>The finalizer of the object in local 0, run as the finalizer thread: FinalizerThread.Enter, the call in a
    /// try_table whose catch reports the exception and ends the instance (FinalizerThread.Escaped), FinalizerThread.Leave.</summary>
    void EmitFinalizerCall(Emitter e, MethodDesc fin)
    {
        if (_finEnter == null) { e.Get(0); e.Call(FunctionFor(fin)); return; }
        e.Call(_finEnter);
        var done = e.Block();
        var caught = e.Block(ValType.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(0); e.Call(FunctionFor(fin));
        e.End();
        e.Br(done);
        e.End();
        e.Call(_finEscaped!); e.Op(WOp.Unreachable);
        e.End();
        e.Call(_finLeave!);
    }

    WasmFunction? _finSwap;
    /// <summary>Rt.FinSwap (FinalizerThread.Enter and Leave): its body is written once every block of thread statics is known (EmitFinSwapLate).</summary>
    internal WasmFunction FinSwapFn => _finSwap ??= Module.AddFunction("rt.fin_swap", new FuncType([], []));

    /// <summary>GenerateLate's end: rt.fin_swap exchanges each block of thread statics of a type outside Il2Wasm.Runtime (the
    /// runtime's own stay the real thread's: the code the finalizer interrupted is still under way there) with its place
    /// in the finalizer thread's block, a static of its own (so what the finalizer thread's statics hold is reachable
    /// from the statics, as a thread's are). In the threaded build the blocks are the current thread's (at __tls_base);
    /// without threads a thread static is a static of its own block. A thread static of shared canonical code
    /// (DynTypes' thread blocks) is not exchanged.</summary>
    void EmitFinSwapLate()
    {
        if (_finSwap == null) return;
        static bool RuntimeOwned(TypeDesc t)
        {
            for (var x = t as MetadataType; x != null; x = x.ContainingType)
                if (x.ContainingType == null) return x.GetNamespace() == "Il2Wasm.Runtime";
            return false;
        }
        var blocks = new List<(Func<Emitter, int> cur, int size)>();
        if (ThreadBuild)
        {
            foreach (var ((owner, kind), i) in _tlsBlockAt.OrderBy(kv => kv.Value))
            {
                if (kind is not (2 or 3) || RuntimeOwned(owner) || _tlsBlocks[i].size <= 0) continue;
                int j = i;
                blocks.Add((em => { em.GGet(TlsBaseGlobal); em.I32Addr(new LateAddr(() => TlsOffsets()[j])); em.Op(WOp.I32Add); return 0; }, _tlsBlocks[i].size));
            }
        }
        else
        {
            foreach (var ((owner, kind), i) in _staticBlockAt.OrderBy(kv => kv.Value))
            {
                if (kind is not (2 or 3) || RuntimeOwned(owner) || _staticBlocks[i].size <= 0) continue;
                int j = i;
                blocks.Add((em => { em.I32Addr(new LateAddr(() => _blockOffsets[j])); return 0; }, _staticBlocks[i].size));
            }
        }
        int total = 0;
        var at = new int[blocks.Count];
        for (int k = 0; k < blocks.Count; k++) { at[k] = total; total += (blocks[k].size + 7) & ~7; }
        var save = NamedStatic("rt.fin.statics", Math.Max(8, total), 8);
        // (a block of up to SwapUnroll bytes is exchanged by loads and stores written out here, eight bytes at a time:
        // a finalizer's swap is a few nanoseconds; a larger block by rt.swap_bytes, a loop)
        WasmFunction? swap = blocks.Any(b => b.size > SwapUnroll) ? SwapBytesFn() : null;
        var e = new Emitter(_finSwap);
        int a = e.AddLocal(ValType.I32), t64 = e.AddLocal(ValType.I64), t32 = e.AddLocal(ValType.I32);
        for (int k = 0; k < blocks.Count; k++)
        {
            int size = blocks[k].size;
            if (size > SwapUnroll)
            {
                blocks[k].cur(e);
                e.I32Addr(save, at[k]);
                e.I32(size);
                e.Call(swap!);
                continue;
            }
            blocks[k].cur(e);
            e.Set(a);
            for (int o = 0; o < size;)
            {
                var (load, store, n, tmp) = (size - o) switch
                {
                    >= 8 => (WOp.I64Load, WOp.I64Store, 8, t64),
                    >= 4 => (WOp.I32Load, WOp.I32Store, 4, t32),
                    >= 2 => (WOp.I32Load16U, WOp.I32Store16, 2, t32),
                    _ => (WOp.I32Load8U, WOp.I32Store8, 1, t32),
                };
                // (t = cur[o]; cur[o] = save[o]; save[o] = t)
                e.Get(a); e.Load(load, o); e.Set(tmp);
                e.Get(a); e.I32Addr(save, at[k] + o); e.Load(load); e.Store(store, o);
                e.I32Addr(save, at[k] + o); e.Get(tmp); e.Store(store);
                o += n;
            }
        }
    }

    /// <summary>The largest block of thread statics rt.fin_swap exchanges without a loop.</summary>
    const int SwapUnroll = 128;

    /// <summary>rt.swap_bytes(a, b, n): n bytes at a and at b exchanged (words, then the bytes left).</summary>
    WasmFunction SwapBytesFn()
    {
        var swap = Module.AddFunction("rt.swap_bytes", new FuncType([ValType.I32, ValType.I32, ValType.I32], []));
        {
            var w = new Emitter(swap);
            int t = w.AddLocal(ValType.I32);
            var exit = w.Block(); var top = w.Loop();
            w.Get(2); w.I32(4); w.Op(WOp.I32LtU); w.BrIf(exit);
            w.Get(0); w.Load(WOp.I32Load); w.Set(t);
            w.Get(0); w.Get(1); w.Load(WOp.I32Load); w.Store(WOp.I32Store);
            w.Get(1); w.Get(t); w.Store(WOp.I32Store);
            w.Get(0); w.I32(4); w.Op(WOp.I32Add); w.Set(0);
            w.Get(1); w.I32(4); w.Op(WOp.I32Add); w.Set(1);
            w.Get(2); w.I32(4); w.Op(WOp.I32Sub); w.Set(2);
            w.Br(top); w.End(); w.End();
            var exit2 = w.Block(); var top2 = w.Loop();
            w.Get(2); w.Op(WOp.I32Eqz); w.BrIf(exit2);
            w.Get(0); w.Load(WOp.I32Load8U); w.Set(t);
            w.Get(0); w.Get(1); w.Load(WOp.I32Load8U); w.Store(WOp.I32Store8);
            w.Get(1); w.Get(t); w.Store(WOp.I32Store8);
            w.Get(0); w.I32(1); w.Op(WOp.I32Add); w.Set(0);
            w.Get(1); w.I32(1); w.Op(WOp.I32Add); w.Set(1);
            w.Get(2); w.I32(1); w.Op(WOp.I32Sub); w.Set(2);
            w.Br(top2); w.End(); w.End();
        }
        return swap;
    }

    static readonly bool s_noInlineMarksCheck = System.Environment.GetEnvironmentVariable("IL2WASM_NO_INLINE_MARKS_CHECK") == "1";

    /// <summary>In a destroy function (the object in local 0): the finalizer and the weak handles, before the object's
    /// references are released. Leaves the destruction (EmitDestroyLeave) when the finalizer brought the object back.</summary>
    void EmitFinalizeStep(Emitter e, TypeDesc x)
    {
        var fin = FinalizerOf(x);
        if (fin == null)
        {
            if (_marks) EmitOnDestroy(e);
            return;
        }
        const int finalizedBit = 0x20000000;
        if (_marks) { e.Get(0); e.Call(FunctionFor(_onFinalize!)); } else e.I32(1);
        e.If();
        e.Get(0); e.Load(WOp.I32Load, 8); e.I32(finalizedBit); e.Op(WOp.I32And); e.Op(WOp.I32Eqz);
        e.If();
        e.Get(0); e.Get(0); e.Load(WOp.I32Load, 8); e.I32(finalizedBit); e.Op(WOp.I32Or); e.Store(WOp.I32Store, 8);
        // (the finalizer runs with a temporary count: its own uses of the object count on it as on any)
        e.Get(0); e.I32(1); e.Store(WOp.I32Store);
        EmitFinalizerCall(e, fin);
        // (brought back: it lives on, and the temporary count goes like any other)
        // (threads: the temporary count taken back in one step, as another thread the finalizer handed the object to
        // may count it meanwhile: Threads.cs)
        if (ThreadBuild) { e.Get(0); e.I32(1); e.I32(0); e.Load(WOp.I32AtomicRmwCmpxchg); e.I32(1); e.Op(WOp.I32Ne); }
        else { e.Get(0); e.Load(WOp.I32Load); e.I32(1); e.Op(WOp.I32Ne); }
        e.If(); e.Get(0); e.Call(Rt.Release); EmitDestroyLeave(e); e.End();
        if (!ThreadBuild) { e.Get(0); e.I32(0); e.Store(WOp.I32Store); }
        e.End();
        e.End();
        if (_marks) EmitOnDestroy(e);
    }
}
