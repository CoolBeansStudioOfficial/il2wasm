#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Threads in the IL front end (docs/MEMORY-IR.md 6.1; slice S3), ported from the operation-tree front end
// (RuntimeGen.FinishExports, RuntimeFns2.EmitThreadSupport and EmitCctorSupport, SharedCounts.EmitSharing):
//   - the threaded build: a program whose reach finds Threads.SpawnCore is compiled again with the runtime's thread
//     code in (Ir.Constants.Threads: Rt.ThreadMode 1, Rt.SingleThreaded 0), the restart below. A program that starts no
//     thread is compiled once, as before, byte for byte;
//   - __thread_entry(stack top, thread-local block, id, thread): a worker instance's start (SPEC 6.1, host/worker.mjs);
//   - [ThreadStatic] statics live in a block per thread (the main thread's in the statics, a worker's made by
//     Threads.TakeBlocks), at __tls_base; rt.release_thread_statics lets go of a thread's references when it ends;
//   - the runtime lock (reentrant, by thread id), the places' locks (rt.ref_lock, rt.load_retain, rt.store_ref) and
//     every place's lock at once (rt.bulk_enter);
//   - counts: every rt.retain and rt.release is atomic (a compare-and-swap loop, as the old front end's), every
//     reference loaded from memory with a count is read under its place's lock (rt.load_retain) and every reference
//     stored there exchanged under it (rt.store_ref). Correct first, for any object (S3 step 1); the plain counts for
//     objects proven thread-local come with the escape analysis (6.2-6.5);
//   - Atomic.Wait32 and Notify are the instructions; Interlocked.MemoryBarrier is atomic.fence.
// IL2WASM_NO_THREADS=1: a module for an engine without threads (Thread.Start throws PlatformNotSupportedException,
// Rt.NoThreads), compiled once.
public sealed partial class IlCompiler
{
    public static bool NoThreads = Environment.GetEnvironmentVariable("IL2WASM_NO_THREADS") == "1";
    /// <summary>A module that runs no thread declares unshared memory (IL2WASM_UNSHARED_MEMORY=1; off by default until the hosts read
    /// the module's memory flag, lead DECISION coord/shift-3-counts 21:45).</summary>
    internal static bool UnsharedMemory = Environment.GetEnvironmentVariable("IL2WASM_UNSHARED_MEMORY") == "1";
    static readonly bool s_traceThreads = Environment.GetEnvironmentVariable("IL2WASM_IL_THREADS_TRACE") == "1";
    /// <summary>This compile is the threaded build.</summary>
    internal static bool ThreadBuild => Ir.Constants.Threads;

    /// <summary>Thrown out of a round's solve when the program can start threads and the build is not the threaded one.</summary>
    sealed class ThreadsSeen : Exception { }
    bool _restarted;

    public byte[] Compile(MethodDesc entry)
    {
        // (a program that asks GC.GetGeneration: the allocator records each object's birth, Boundary/GenTable.cs. A program assembly that
        // refers to it starts the build with it on; any other way it comes to be reached (a library, a delegate, reflection) is seen by
        // the solve and the program is compiled again with it on)
        // (the same for AppDomain.FirstChanceException's handlers, Ir.Constants.FirstChance, and the frames' methods,
        // Ir.Constants.Frames: a program that refers to them starts with them on, any other way they are reached compiles it again)
        if (!_keepGenerations)
        {
            Ir.Constants.Generations = AsksGeneration();
            Ir.Constants.FirstChance = RefersTo(("System", "AppDomain", "add_FirstChanceException"));
            Ir.Constants.Frames = RefersTo(FrameAskers);
            if (s_traceThreads) Console.Error.WriteLine($"features: generations {Ir.Constants.Generations}, first-chance {Ir.Constants.FirstChance}, frames {Ir.Constants.Frames} from the program's references");
        }
        if (!_keepGenerations) { s_canonKnown = false; s_fatSigs = null; s_rdOwners = null; s_staticOwners = null; } // (a restart keeps what the compilation found)
        try
        {
            // (a restart can find another feature left out: compiled again with that one on too)
            for (bool restart = false; ; restart = true)
            {
                try
                {
                    if (!restart) return CompileCore(entry);
                    var again = NewRestart(false);
                    var bytes = again.Compile(entry);
                    Diagnostics.AddRange(again.Diagnostics);
                    FinalTypes = again.FinalTypes; FinalEscape = again.FinalEscape; SourceMap = again.SourceMap;
                    return bytes;
                }
                catch (GenerationsSeen seen) when (!_keepGenerations)
                {
                    if (s_traceThreads) Console.Error.WriteLine($"features: {seen.Message} reached, compiled again with it on");
                    switch (seen.Message)
                    {
                        case Seen.Generations: Ir.Constants.Generations = true; break;
                        case Seen.FirstChance: Ir.Constants.FirstChance = true; break;
                        case Seen.Frames: Ir.Constants.Frames = true; break;
                    }
                }
            }
        }
        finally { if (!_keepGenerations) { Ir.Constants.Generations = false; Ir.Constants.FirstChance = false; Ir.Constants.Frames = false; } }
    }

    /// <summary>Thrown out of a round's solve when a feature the build left out is reached (GC.GetGeneration and the births,
    /// AppDomain.FirstChanceException's handlers, the frames' methods); its message names the feature (Seen).</summary>
    sealed class GenerationsSeen(string feature) : Exception(feature) { }
    static class Seen { public const string Generations = "GC.GetGeneration", FirstChance = "AppDomain.FirstChanceException", Frames = "a frame's method"; }
    bool _keepGenerations;

    /// <summary>After a round's solve: a build that does not record the objects' births stops when GC.GetGeneration is reached;
    /// one without first-chance handlers when AppContext.add_FirstChanceException is; one without the frames' methods when
    /// Meta.FrameMethod is. A restart's compiler keeps the flags it is given and a flag only turns on, so the restarts end.</summary>
    void CheckGenerationsSeen()
    {
        if (Solution == null) return;
        if (!Ir.Constants.Generations && Solution.AsksGeneration) throw new GenerationsSeen(Seen.Generations);
        if (!Ir.Constants.FirstChance && Solution.Reaches("System", "AppContext", "add_FirstChanceException")) throw new GenerationsSeen(Seen.FirstChance);
        if (!Ir.Constants.Frames && Solution.Reaches("Il2Wasm.Runtime", "Meta", "FrameMethod")) throw new GenerationsSeen(Seen.Frames);
    }

    /// <summary>The members whose use asks a stack frame for its method (Meta.FrameMethod).</summary>
    static readonly (string Ns, string Type, string Name)[] FrameAskers =
    [
        ("System.Diagnostics", "StackFrame", "GetMethod"), ("System", "Exception", "get_TargetSite"), ("System", "Exception", "get_Source"),
        ("System.Reflection", "MethodBase", "GetCurrentMethod"),
    ];

    /// <summary>Whether a program assembly (not the core library) refers to one of these members.</summary>
    bool RefersTo(params (string Ns, string Type, string Name)[] members)
    {
        foreach (var m in _ctx.Modules)
        {
            if (m is not Internal.TypeSystem.Ecma.EcmaModule em || ReferenceEquals(em, _ctx.SystemModule)) continue;
            var md = em.MetadataReader;
            foreach (var h in md.MemberReferences)
            {
                var mr = md.GetMemberReference(h);
                if (mr.Parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference) continue;
                var tr = md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)mr.Parent);
                foreach (var (ns, type, name) in members)
                    if (md.StringComparer.Equals(mr.Name, name) && md.StringComparer.Equals(tr.Name, type) && md.StringComparer.Equals(tr.Namespace, ns)) return true;
            }
        }
        return false;
    }

    /// <summary>A compiler for the same program, set up as this one is, to compile it again (the flags it keeps are the statics').</summary>
    IlCompiler NewRestart(bool restarted)
    {
        var again = new IlCompiler(_ctx) { StackSize = StackSize, MaxPages = MaxPages, LiveCounter = LiveCounter, CountObjects = CountObjects, Lenient = Lenient, Checked = Checked, KeepEscape = KeepEscape, StateExports = StateExports, _restarted = restarted, _keepGenerations = true };
        // (what the set-up gave this compiler: the exports and the program's module, the kept metadata, the libraries)
        again.ExportModules.AddRange(ExportModules); again.ProgramModule = ProgramModule; again.KeepMetadata.AddRange(KeepMetadata); CarryOverLibraries(again);
        again.Plugins.AddRange(Plugins);
        foreach (var p in _nativePaths) again.LoadNatives(p);
        return again;
    }

    /// <summary>Whether a program assembly (not the core library) refers to System.GC.GetGeneration.</summary>
    bool AsksGeneration()
    {
        foreach (var m in _ctx.Modules)
        {
            if (m is not Internal.TypeSystem.Ecma.EcmaModule em || ReferenceEquals(em, _ctx.SystemModule)) continue;
            var md = em.MetadataReader;
            foreach (var h in md.MemberReferences)
            {
                var mr = md.GetMemberReference(h);
                if (!md.StringComparer.Equals(mr.Name, "GetGeneration")) continue;
                if (mr.Parent.Kind == System.Reflection.Metadata.HandleKind.TypeReference)
                {
                    var tr = md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)mr.Parent);
                    if (md.StringComparer.Equals(tr.Name, "GC") && md.StringComparer.Equals(tr.Namespace, "System")) return true;
                }
            }
        }
        return false;
    }

    byte[] CompileCore(MethodDesc entry)
    {
        // (a measurement: the threaded build's code and runtime for a program that starts no thread, which then shares nothing)
        if (Environment.GetEnvironmentVariable("IL2WASM_EXPERIMENT_FORCE_THREAD_BUILD") == "1" && !_restarted) { Ir.Constants.Threads = true; try { return CompileOnce(entry); } finally { Ir.Constants.Threads = false; } }
        if (_round != 0 || _restarted) return CompileOnce(entry);
        Ir.Constants.Threads = false;
        try { return CompileOnce(entry); }
        catch (ThreadsSeen)
        {
            if (s_traceThreads) Console.Error.WriteLine("threads: Threads.SpawnCore reached, compiled again as the threaded build");
            Ir.Constants.Threads = true;
            try
            {
                var again = NewRestart(true);
                var bytes = again.Compile(entry);
                Diagnostics.AddRange(again.Diagnostics);
                FinalTypes = again.FinalTypes; FinalEscape = again.FinalEscape; SourceMap = again.SourceMap;
                return bytes;
            }
            finally { Ir.Constants.Threads = false; }
        }
    }

    /// <summary>After a round's solve: the single-threaded build stops when the program can start a thread.</summary>
    void CheckThreadsSeen()
    {
        if (Solution != null && Solution.Threaded && !ThreadBuild) throw new ThreadsSeen();
        // (piece counts' fact for IThreadFacts.CountWithoutLoop, read by the solve's other users through Memory/Threads.cs)
        if (ThreadBuild && Solution != null) Il2Wasm.IL.Memory.ThreadEscape.CountWithoutLoopHook = CountWithoutLoopAt;
    }

    /// <summary>A runtime method of Il2Wasm.Runtime by its type and name.</summary>
    internal WasmFunction CoreFn(string type, string name) => FunctionFor(CoreMethod("Il2Wasm.Runtime", type, name));

    // ------------------------------------------------------------------ globals

    WasmGlobal? _threadId, _tlsBase;
    /// <summary>The current thread's managed id (1 for the main thread; a worker's from __thread_entry).</summary>
    internal WasmGlobal ThreadIdGlobal { get { if (_threadId == null) { _threadId = new WasmGlobal("__thread_id", ValType.I32, true, 1); Module.Globals.Add(_threadId); } return _threadId; } }
    /// <summary>The current thread's block of thread statics.</summary>
    internal WasmGlobal TlsBaseGlobal { get { if (_tlsBase == null) { _tlsBase = new WasmGlobal("__tls_base", ValType.I32, true, 0); Module.Globals.Add(_tlsBase); } return _tlsBase; } }

    // ------------------------------------------------------------------ thread statics

    readonly Dictionary<(TypeDesc, int), int> _tlsBlockAt = new();
    readonly List<(TypeDesc t, int size, int align)> _tlsBlocks = [];
    readonly HashSet<FieldDesc> _tlsFieldSet = [];
    readonly List<FieldDesc> _tlsFields = [];
    readonly Dictionary<FieldDesc, int> _tlsIntrinsicAt = new();
    readonly Dictionary<FieldDesc, bool> _intrinsicStatic = new();
    int[]? _tlsOffsets;

    bool IsIntrinsicStatic(FieldDesc f)
    {
        if (_intrinsicStatic.TryGetValue(f, out bool b)) return b;
        b = f.IsStatic && f.GetTypicalFieldDefinition() is Internal.TypeSystem.Ecma.EcmaField ef && ef.HasCustomAttribute("Il2Wasm.Runtime", "IntrinsicAttribute");
        if (b && Kinds.Counted(f.FieldType)) throw new NotSupportedException($"an [Intrinsic] static of a counted type: {f}");
        return _intrinsicStatic[f] = b;
    }
    int _tlsSize;
    IAddress? _tlsMain;

    /// <summary>The address of a static field: in the threaded build a [ThreadStatic] one is the current thread's, at
    /// __tls_base; any other is its place in the statics.</summary>
    internal void EmitStaticAddr(Emitter e, FieldDesc f)
    {
        if (!ThreadBuild || f.HasRva || f.IsLiteral) { e.I32Addr(StaticAddress(f)); return; }
        if (!f.IsThreadStatic)
        {
            // (a runtime static marked [Intrinsic]: the arena machinery's scratch state, each thread's own in a program
            // with threads, Runtime.cs's IntrinsicAttribute; in a block of its own in the thread's block)
            if (!IsIntrinsicStatic(f)) { e.I32Addr(StaticAddress(f)); return; }
            if (!_tlsIntrinsicAt.TryGetValue(f, out int at))
            {
                if (_tlsOffsets != null) throw new InvalidOperationException($"the thread static {f} reached after the thread-local block was laid out");
                at = _tlsBlocks.Count;
                _tlsIntrinsicAt[f] = at;
                _tlsBlocks.Add((f.OwningType, Math.Max(4, Kinds.SizeOf(f.FieldType)), 8));
            }
            int j = at;
            e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[j])); e.Op(WOp.I32Add);
            return;
        }
        int idx = TlsBlockFor(f.OwningType, f.HasGCStaticBase ? 3 : 2);
        if (_tlsFieldSet.Add(f)) _tlsFields.Add(f);
        int off = f.Offset.AsInt, i = idx;
        e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[i] + off)); e.Op(WOp.I32Add);
    }

    /// <summary>The index of a type's block of thread statics among the thread-local blocks (made when first asked, before the layout).</summary>
    internal int TlsBlockFor(TypeDesc owner, int kind)
    {
        NoteStaticOwner(owner);
        if (!_tlsBlockAt.TryGetValue((owner, kind), out int idx))
        {
            if (_tlsOffsets != null) throw new InvalidOperationException($"a thread static of {owner} reached after the thread-local block was laid out");
            var dt = (DefType)owner;
            int size = kind == 2 ? dt.ThreadNonGcStaticFieldSize.AsInt : dt.ThreadGcStaticFieldSize.AsInt;
            int align = kind == 2 ? Math.Max(8, dt.ThreadNonGcStaticFieldAlignment.AsInt) : 8;
            idx = _tlsBlocks.Count;
            _tlsBlockAt[(owner, kind)] = idx;
            _tlsBlocks.Add((owner, size, align));
        }
        return idx;
    }

    /// <summary>The program's instances of a shared template's definition that have thread statics: their blocks are made and their fields noted (threaded build) before the layout,
    /// for shared code that reaches them (rt.program_thread_statics).</summary>
    internal void NoteProgramThreadStatics(TypeDesc t)
    {
        if (!ThreadBuild) return;
        TlsBlockFor(t, 3);
        foreach (var f in ((MetadataType)t).GetFields())
            if (f.IsStatic && f.IsThreadStatic && !f.IsLiteral && _tlsFieldSet.Add(f)) _tlsFields.Add(f);
    }

    /// <summary>Each thread-local block's offset in a thread's block (laid out once, when first asked: after lowering).</summary>
    int[] TlsOffsets()
    {
        if (_tlsOffsets != null) return _tlsOffsets;
        _tlsOffsets = new int[_tlsBlocks.Count];
        int at = 0;
        for (int i = 0; i < _tlsBlocks.Count; i++)
        {
            var (_, size, align) = _tlsBlocks[i];
            at = (at + align - 1) / align * align;
            _tlsOffsets[i] = at;
            at += Math.Max(size, 0);
        }
        at = (at + 15) & ~15;
        if (_anyFilter) { _ehTlsOff = at; at += EhRecordsSize; } // (this thread's exception records stack, Filters.cs)
        _tlsSize = (at + 15) & ~15;
        return _tlsOffsets;
    }

    int _ehTlsOff;
    int TlsSize { get { TlsOffsets(); return _tlsSize; } }

    /// <summary>Layout's start: the main thread's block of thread statics among the statics.</summary>
    void PrepareThreadLayout()
    {
        if (!ThreadBuild) return;
        _tlsMain = NamedStatic("rt.tls.main", Math.Max(16, TlsSize), 16);
    }

    /// <summary>init: the main thread's block.</summary>
    void EmitThreadInit(Emitter e)
    {
        if (!ThreadBuild) return;
        e.I32Addr(_tlsMain!); e.GSet(TlsBaseGlobal);
    }

    WasmFunction? _releaseThreadStatics;
    WasmFunction ReleaseThreadStaticsFn => _releaseThreadStatics ??= Module.AddFunction("rt.release_thread_statics", new FuncType([], []));

    // ------------------------------------------------------------------ intrinsics

    /// <summary>The threaded build's own lowering of the runtime's thread intrinsics (the single-threaded build's are in
    /// IlCompiler.TryIntrinsic).</summary>
    bool TryThreadIntrinsic(Emitter e, string key)
    {
        if (!ThreadBuild) return false;
        switch (key)
        {
            case "Rt.ThreadId": e.GGet(ThreadIdGlobal); return true;
            case "Rt.TlsBase": e.GGet(TlsBaseGlobal); return true;
            case "Rt.TlsSize": e.I32Addr(new LateAddr(() => TlsSize)); return true;
            case "Rt.RuntimeLock": e.Call(LockEnter); return true;
            case "Rt.RuntimeUnlock": e.Call(LockExit); return true;
            case "Rt.RuntimeLockHeld": e.I32Addr(LockOwner); e.Load(WOp.I32AtomicLoad); e.GGet(ThreadIdGlobal); e.Op(WOp.I32Eq); return true;
            case "Rt.RefLock": e.Call(RefLockFn); return true;
            // (GroupLocks' store region takes a place's word itself: the same hash and table as rt.ref_lock's)
            case "Rt.PlaceLockWord": EmitPlaceWord(e); return true;
            case "Rt.RefUnlock": e.Call(RefUnlockFn); return true;
            case "Rt.BulkEnter": e.Call(BulkEnterFn); return true;
            case "Rt.BulkExit": e.Call(BulkExitFn); return true;
            case "Rt.ReleaseThreadStatics": e.Call(ReleaseThreadStaticsFn); return true;
            case "Rt.StateWanted": e.I32(WantsState ? 1 : 0); return true;
            case "Rt.StateSafePoint": if (WantsState) { StateFns(); e.Call(SafePointFn!); } return true;
            case "Rt.StateWorkerEnter": if (WantsState) { StateFns(); e.Call(WorkerEnter!); } return true;
            case "Rt.StateWorkerExit": if (WantsState) { StateFns(); e.Call(WorkerExit!); } return true;
            case "Atomic.Wait32": e.Load(WOp.MemoryAtomicWait32); return true;
            case "Atomic.Notify": e.Load(WOp.MemoryAtomicNotify); return true;
            // (every count is atomic: a hand-off marks nothing)
            case "Rt.Share": e.Op(WOp.Drop); return true;
            // (an object is destroyed when its count reaches zero, on every thread: no epoch to hold)
            case "Rt.HoldEpoch": case "Rt.ReleaseEpoch": return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ the runtime lock and the places' locks

    IAddress LockOwner => NamedStatic("rt.lock.owner", 4, 4);
    IAddress LockDepth => NamedStatic("rt.lock.depth", 4, 4);
    IAddress LockWaiters => NamedStatic("rt.lock.waiters", 4, 4);
    /// <summary>The places' locks (SHIFT-3.md 2.4.4): a table of lines (1024; IL2WASM_PLACE_LOCKS=n, a power of two, for
    /// measurement: 64 is the old table), a lock word on each line of its own, found by a multiplicative hash of the place's
    /// address (the top bits of addr * 0x9E3779B1), so an object's neighbouring fields and addresses 256 bytes apart do not
    /// share one. A word is 0 free, 1 held, 2 held with a thread asleep on it (the holder notifies one at its unlock).</summary>
    static readonly int s_placeLines = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_PLACE_LOCKS"), out int pl) && pl >= 1 && (pl & (pl - 1)) == 0 ? pl : 1024;
    static readonly int s_placeBits = System.Numerics.BitOperations.Log2((uint)s_placeLines);
    static readonly int RefLockBytes = s_placeLines * 64;
    IAddress RefLocks => NamedStatic("rt.ref.locks", RefLockBytes, 64);
    /// <summary>A place lock's spins before it sleeps on the word (SHIFT-3.md 2.4.4: 128).</summary>
    const int PlaceSpins = 128;

    WasmFunction? _lockEnter, _lockExit, _refLock, _refUnlock, _bulkEnter, _bulkExit, _loadRetain, _storeRef;

    /// <summary>The runtime lock (allocator's slow paths, groups, marks): reentrant, owned by a thread id. A short spin,
    /// then a wait for the owner's leaving (the main thread, which may not block, spins on).</summary>
    WasmFunction LockEnter
    {
        get
        {
            if (_lockEnter != null) return _lockEnter;
            _lockEnter = Module.AddFunction("rt.lock_enter", new FuncType([], []));
            var e = new Emitter(_lockEnter);
            int cur = e.AddLocal(ValType.I32), n = e.AddLocal(ValType.I32);
            var tid = ThreadIdGlobal;
            e.I32Addr(LockOwner); e.Load(WOp.I32AtomicLoad); e.GGet(tid); e.Op(WOp.I32Eq);
            e.If(); e.I32Addr(LockDepth); e.I32Addr(LockDepth); e.Load(WOp.I32Load); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store); e.Op(WOp.Return); e.End();
            var brk = e.Block(); var top = e.Loop();
            e.I32Addr(LockOwner); e.I32(0); e.GGet(tid); e.Load(WOp.I32AtomicRmwCmpxchg); e.Op(WOp.I32Eqz); e.BrIf(brk);
            e.I32(0); e.Set(n);
            {
                var spin = e.Loop();
                e.I32Addr(LockOwner); e.Load(WOp.I32AtomicLoad); e.Tee(cur); e.Op(WOp.I32Eqz); e.BrIf(top);
                e.Get(n); e.I32(1); e.Op(WOp.I32Add); e.Tee(n); e.I32(200); e.Op(WOp.I32LtS); e.BrIf(spin);
                e.End();
            }
            e.GGet(tid); e.I32(1); e.Op(WOp.I32Ne);
            e.If();
            e.I32Addr(LockWaiters); e.I32(1); e.Load(WOp.I32AtomicRmwAdd); e.Op(WOp.Drop);
            e.I32Addr(LockOwner); e.Get(cur); e.I64(1000000); e.Load(WOp.MemoryAtomicWait32); e.Op(WOp.Drop);
            e.I32Addr(LockWaiters); e.I32(1); e.Load(WOp.I32AtomicRmwSub); e.Op(WOp.Drop);
            e.End();
            e.Br(top); e.End(); e.End();
            e.I32Addr(LockDepth); e.I32(1); e.Store(WOp.I32Store);
            return _lockEnter;
        }
    }

    WasmFunction LockExit
    {
        get
        {
            if (_lockExit != null) return _lockExit;
            _lockExit = Module.AddFunction("rt.lock_exit", new FuncType([], []));
            var e = new Emitter(_lockExit);
            e.I32Addr(LockDepth); e.I32Addr(LockDepth); e.Load(WOp.I32Load); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
            e.I32Addr(LockDepth); e.Load(WOp.I32Load); e.Op(WOp.I32Eqz);
            e.If();
            e.I32Addr(LockOwner); e.I32(0); e.Store(WOp.I32AtomicStore);
            e.I32Addr(LockWaiters); e.Load(WOp.I32AtomicLoad);
            e.If(); e.I32Addr(LockOwner); e.I32(1); e.Load(WOp.MemoryAtomicNotify); e.Op(WOp.Drop); e.End();
            // (the group destructions this thread left for when it gives the lock back: Rt.RunDeferredDestroys; not
            // before the thread has its block of thread statics, where the list is)
            if (TryCoreMethod("Il2Wasm.Runtime", "Rt", "RunDeferredDestroys") is { } rdd && Groups.Any)
            { e.GGet(TlsBaseGlobal); e.If(); e.Call(FunctionFor(rdd)); e.End(); }
            e.End();
            return _lockExit;
        }
    }

    /// <summary>(address on the stack) -> the address of its place's lock word (the hash of RefLocks).</summary>
    void EmitPlaceWord(Emitter e)
    {
        if (s_placeLines == 1) { e.Op(WOp.Drop); e.I32Addr(RefLocks); return; }
        e.I32(unchecked((int)0x9E3779B1u)); e.Op(WOp.I32Mul); e.I32(32 - s_placeBits); e.Op(WOp.I32ShrU); e.I32(6); e.Op(WOp.I32Shl);
        e.I32Addr(RefLocks); e.Op(WOp.I32Add);
    }

    /// <summary>(place address) -> its lock's word, taken: one compare-and-swap, and on a held word rt.place_lock_wait
    /// (held for a few instructions, never across a call into the program).</summary>
    void EmitRefLock(Emitter e, int addrLocal, int lockLocal)
    {
        e.Get(addrLocal); EmitPlaceWord(e); e.Set(lockLocal);
        e.Get(lockLocal); e.I32(0); e.I32(1); e.Load(WOp.I32AtomicRmwCmpxchg);
        e.If(); e.Get(lockLocal); e.Call(PlaceLockWaitFn); e.End();
    }

    /// <summary>The lock word given back: exchanged for 0, and one sleeper woken when it said 2.</summary>
    void EmitRefUnlock(Emitter e, int lockLocal)
    {
        e.Get(lockLocal); e.I32(0); e.Load(WOp.I32AtomicRmwXchg); e.I32(2); e.Op(WOp.I32Eq);
        e.If(); e.Get(lockLocal); e.I32(1); e.Load(WOp.MemoryAtomicNotify); e.Op(WOp.Drop); e.End();
    }

    WasmFunction? _placeLockWait;
    /// <summary>(lock word) a held place lock taken: PlaceSpins reads for it to be free, then (a worker) the word set to 2 and
    /// a sleep on it until the holder's unlock wakes this thread, as a futex mutex (Drepper's third). The main thread spins
    /// on (it may not block in a browser). The sleep is bounded (a millisecond) because a store's region (GroupLocks'
    /// RegionExit) gives the word back by a plain store of 0, which wakes nobody.</summary>
    WasmFunction PlaceLockWaitFn
    {
        get
        {
            if (_placeLockWait != null) return _placeLockWait;
            _placeLockWait = Module.AddFunction("rt.place_lock_wait", new FuncType([ValType.I32], []));
            var e = new Emitter(_placeLockWait);
            int n = e.AddLocal(ValType.I32);
            var got = e.Block();
            {
                var spin = e.Loop();
                e.Get(0); e.Load(WOp.I32AtomicLoad); e.Op(WOp.I32Eqz);
                e.If(); e.Get(0); e.I32(0); e.I32(1); e.Load(WOp.I32AtomicRmwCmpxchg); e.Op(WOp.I32Eqz); e.BrIf(got); e.End();
                e.Get(n); e.I32(1); e.Op(WOp.I32Add); e.Tee(n); e.I32(PlaceSpins); e.Op(WOp.I32LtS); e.BrIf(spin);
                e.GGet(ThreadIdGlobal); e.I32(1); e.Op(WOp.I32Eq); e.BrIf(spin);
                e.End();
            }
            {
                var sleep = e.Loop();
                e.Get(0); e.I32(2); e.Load(WOp.I32AtomicRmwXchg); e.Op(WOp.I32Eqz); e.BrIf(got);
                e.Get(0); e.I32(2); e.I64(1000000); e.Load(WOp.MemoryAtomicWait32); e.Op(WOp.Drop);
                e.Br(sleep);
                e.End();
            }
            e.End();
            return _placeLockWait;
        }
    }

    WasmFunction RefLockFn
    {
        get
        {
            if (_refLock != null) return _refLock;
            _refLock = Module.AddFunction("rt.ref_lock", new FuncType([ValType.I32], [ValType.I32]));
            var e = new Emitter(_refLock);
            int s = e.AddLocal(ValType.I32);
            EmitRefLock(e, 0, s); e.Get(s);
            return _refLock;
        }
    }

    WasmFunction RefUnlockFn
    {
        get
        {
            if (_refUnlock != null) return _refUnlock;
            _refUnlock = Module.AddFunction("rt.ref_unlock", new FuncType([ValType.I32], []));
            EmitRefUnlock(new Emitter(_refUnlock), 0);
            return _refUnlock;
        }
    }

    /// <summary>Every place's lock, after the runtime lock (taken first, as everywhere): while they are held no
    /// reference anywhere is stored over, so a range of them can be read and counted, or taken out, as it is.</summary>
    WasmFunction BulkEnterFn
    {
        get
        {
            if (_bulkEnter != null) return _bulkEnter;
            _bulkEnter = Module.AddFunction("rt.bulk_enter", new FuncType([], []));
            var e = new Emitter(_bulkEnter);
            int p = e.AddLocal(ValType.I32), end = e.AddLocal(ValType.I32);
            e.Call(LockEnter);
            e.I32Addr(RefLocks); e.Tee(p); e.I32(RefLockBytes); e.Op(WOp.I32Add); e.Set(end);
            var done = e.Block(); var next = e.Loop();
            e.Get(p); e.Get(end); e.Op(WOp.I32GeU); e.BrIf(done);
            e.Get(p); e.I32(0); e.I32(1); e.Load(WOp.I32AtomicRmwCmpxchg);
            e.If(); e.Get(p); e.Call(PlaceLockWaitFn); e.End();
            e.Get(p); e.I32(64); e.Op(WOp.I32Add); e.Set(p);
            e.Br(next); e.End(); e.End();
            return _bulkEnter;
        }
    }

    WasmFunction BulkExitFn
    {
        get
        {
            if (_bulkExit != null) return _bulkExit;
            _bulkExit = Module.AddFunction("rt.bulk_exit", new FuncType([], []));
            var e = new Emitter(_bulkExit);
            int p = e.AddLocal(ValType.I32), end = e.AddLocal(ValType.I32);
            e.I32Addr(RefLocks); e.Tee(p); e.I32(RefLockBytes); e.Op(WOp.I32Add); e.Set(end);
            var done = e.Block(); var next = e.Loop();
            e.Get(p); e.Get(end); e.Op(WOp.I32GeU); e.BrIf(done);
            EmitRefUnlock(e, p);
            e.Get(p); e.I32(64); e.Op(WOp.I32Add); e.Set(p);
            e.Br(next); e.End(); e.End();
            e.Call(LockExit);
            return _bulkExit;
        }
    }

    /// <summary>(address) -> the reference there, counted: read and counted under the place's lock, so that a store
    /// over it (rt.store_ref) leaves it counted until this count is taken (the threaded build).</summary>
    internal WasmFunction LoadRetainFn
    {
        get
        {
            if (_loadRetain != null) return _loadRetain;
            _loadRetain = Module.AddFunction("rt.load_retain", new FuncType([ValType.I32], [ValType.I32]));
            var e = new Emitter(_loadRetain);
            int s = e.AddLocal(ValType.I32), p = e.AddLocal(ValType.I32), r = e.AddLocal(ValType.I32);
            bool groups = Groups.Any && TryCoreMethod("Il2Wasm.Runtime", "Rt", "LoadRetainSlow") != null;
            EmitRefLock(e, 0, s);
            e.Get(0); e.Load(WOp.I32Load); e.Tee(p);
            e.If();
            // (a compare-and-swap: the object may change between a plain one and a group's member meanwhile, see
            // rt.retain; a member with outside references takes one more with no other lock)
            var counted = e.Block(); var again = e.Loop();
            e.Get(p); e.Load(WOp.I32AtomicLoad); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
            e.If();
            e.Get(p); e.Get(r); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Load(WOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(WOp.I32Eq); e.BrIf(counted);
            e.Br(again);
            e.End();
            if (groups)
            {
                e.Get(r); e.I32(-2); e.Op(WOp.I32LtS);
                e.If();
                e.Get(p); e.Get(r); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Load(WOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(WOp.I32Eq); e.BrIf(counted);
                e.Br(again);
                e.End();
                // (a member's first outside reference: under its group's lock, which is taken before a place's lock,
                // never after: let go, Rt.LoadRetainSlow reads again under it)
                e.Get(r); e.I32(-2); e.Op(WOp.I32Eq);
                e.If();
                EmitRefUnlock(e, s);
                e.Get(0); e.Call(CoreFn("Rt", "LoadRetainSlow")); e.Op(WOp.Return);
                e.End();
            }
            e.End(); e.End();
            e.End();
            EmitRefUnlock(e, s);
            e.Get(p);
            return _loadRetain;
        }
    }

    /// <summary>(address, value) -> the old value: the value stored under the place's lock (its count is the caller's:
    /// handed in; the old value's is handed out).</summary>
    internal WasmFunction StoreRefFn
    {
        get
        {
            if (_storeRef != null) return _storeRef;
            _storeRef = Module.AddFunction("rt.store_ref", new FuncType([ValType.I32, ValType.I32], [ValType.I32]));
            var e = new Emitter(_storeRef);
            int s = e.AddLocal(ValType.I32), old = e.AddLocal(ValType.I32);
            EmitRefLock(e, 0, s);
            e.Get(0); e.Load(WOp.I32Load); e.Set(old); e.Get(0); e.Get(1); e.Store(WOp.I32Store);
            EmitRefUnlock(e, s);
            e.Get(old);
            return _storeRef;
        }
    }

    readonly Dictionary<(TypeDesc, int), WasmFunction> _structLocked = new();

    /// <summary>(dst, src): a struct with references stored into memory another thread may read (the threaded build):
    /// each reference exchanged under its place's lock (rt.store_ref: counted first unless the value is moved in, the
    /// old one released), the bytes between them copied. A plain copy of the whole struct raced with another thread's
    /// store into the same place: both released the one old value (FunctionLowering.Threads.cs).</summary>
    internal WasmFunction StructStoreLockedFn(TypeDesc t, bool moved) => StructLockedFn(t, moved ? 1 : 0);
    /// <summary>(dst, src): a struct with references read from memory another thread may store into, into a copy of
    /// its own: the bytes copied, then each reference read again under its place's lock, counted (rt.load_retain).</summary>
    internal WasmFunction StructLoadLockedFn(TypeDesc t) => StructLockedFn(t, 2);

    WasmFunction StructLockedFn(TypeDesc t, int kind)
    {
        if (_structLocked.TryGetValue((t, kind), out var f)) return f;
        f = Module.AddFunction((kind == 2 ? "rt.load_struct_locked " : kind == 1 ? "rt.store_struct_moved " : "rt.store_struct_locked ") + t, new FuncType([ValType.I32, ValType.I32], []));
        _structLocked[(t, kind)] = f;
        var e = new Emitter(f);
        int size = ((DefType)t).InstanceFieldSize.AsInt;
        var leaves = ReferenceLeaves(t).Select(l => l.Off).OrderBy(o => o).ToList();
        if (kind == 2)
        {
            e.Get(0); e.Get(1); e.I32(size); e.Emit(WOp.MemoryCopy);
            foreach (int off in leaves) { e.Get(0); e.Get(1); if (off != 0) { e.I32(off); e.Op(WOp.I32Add); } e.Call(LoadRetainFn); e.Store(WOp.I32Store, off); }
            return f;
        }
        int at = 0;
        void Gap(int to) { if (to > at) { e.Get(0); if (at != 0) { e.I32(at); e.Op(WOp.I32Add); } e.Get(1); if (at != 0) { e.I32(at); e.Op(WOp.I32Add); } e.I32(to - at); e.Emit(WOp.MemoryCopy); } }
        foreach (int off in leaves)
        {
            Gap(off);
            e.Get(0); if (off != 0) { e.I32(off); e.Op(WOp.I32Add); }
            e.Get(1); e.Load(WOp.I32Load, off); if (kind == 0) e.Call(Rt.Retain);
            e.Call(StoreRefFn); e.Call(Rt.Release);
            at = off + 4;
        }
        Gap(size);
        return f;
    }

    /// <summary>Groups.cs's rt.copy_assign_linked and rt.clear_linked in the threaded build: each reference stored as a
    /// store through its address in a store's region (Rt.StoreLockAtIf; the exchange Rt.RegionExchange inside one,
    /// rt.store_ref outside), then only the bytes between the references copied or zeroed (a copy over a reference
    /// would undo another thread's store meanwhile).</summary>
    void EmitLinkedStructThreaded(Emitter e, TypeDesc st, bool copy)
    {
        int v = e.AddLocal(ValType.I32), old = e.AddLocal(ValType.I32), took = e.AddLocal(ValType.I32);
        int size = ((DefType)st).InstanceFieldSize.AsInt;
        var leaves = ReferenceLeaves(st).Select(l => l.Off).OrderBy(o => o).ToList();
        int at = 0;
        void Gap(int to)
        {
            if (to <= at) return;
            e.Get(0); if (at != 0) { e.I32(at); e.Op(WOp.I32Add); }
            if (copy) { e.Get(1); if (at != 0) { e.I32(at); e.Op(WOp.I32Add); } e.I32(to - at); e.Emit(WOp.MemoryCopy); }
            else { e.I32(0); e.I32(to - at); e.Emit(WOp.MemoryFill); }
        }
        foreach (int off in leaves)
        {
            Gap(off);
            void Slot() { e.Get(0); if (off != 0) { e.I32(off); e.Op(WOp.I32Add); } }
            Slot(); e.Call(CoreFn("Rt", "StoreLockAtIf")); e.Set(took);
            if (copy) { e.Get(1); e.Load(WOp.I32Load, off); e.Call(Rt.Retain); } else e.I32(0);
            Slot(); e.Call(LinkAtFn); e.Set(v);
            e.Get(took); e.I32(1); e.Op(WOp.I32Eq);
            e.If(ValType.I32); Slot(); e.Get(v); e.Call(CoreFn("Rt", "RegionExchange"));
            e.Else(); Slot(); e.Get(v); e.Call(StoreRefFn); e.End();
            e.Set(old);
            e.Get(old); Slot(); e.Call(UnlinkAtFn);
            e.Get(took); e.Call(CoreFn("Rt", "StoreUnlockIf"));
            at = off + 4;
        }
        Gap(size);
    }

    // ------------------------------------------------------------------ static constructors (Statics.cs)

    /// <summary>Thread ids rt.cctor_enter notes waits for (beyond them a wait is not followed: a deadlock among
    /// initializers of threads made later than the 4096th is not seen).</summary>
    const int CctorWaitThreads = 4096;
    WasmFunction? _cctorEnter, _cctorExit;

    /// <summary>(state word) -> 1 when this thread is to run the initializer (it claimed the word), 2 when it failed
    /// before, 0 when it is done, or is this thread's own (running further up its stack), or waiting would close a
    /// cycle. A thread that waits for another's initializer notes which (rt.cctor.waits, a word per thread id), and
    /// before it waits follows the owners: the owner of the one it waits for, what that owner waits for, and so on.
    /// Back at itself, waiting would never end: it goes on without waiting, the other type's statics as they are so
    /// far, as .NET does (and as one thread does for its own initializers).</summary>
    WasmFunction CctorEnterFn
    {
        get
        {
            if (_cctorEnter != null) return _cctorEnter;
            _cctorEnter = Module.AddFunction("rt.cctor_enter", new FuncType([ValType.I32], [ValType.I32]));
            var e = new Emitter(_cctorEnter);
            var tid = ThreadIdGlobal;
            int s = e.AddLocal(ValType.I32), o = e.AddLocal(ValType.I32), k = e.AddLocal(ValType.I32), w = e.AddLocal(ValType.I32), noted = e.AddLocal(ValType.I32);
            var waits = NamedStatic("rt.cctor.waits", CctorWaitThreads * 4, 4);
            void Slot(int t) { e.I32Addr(waits); e.Get(t); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); }
            void Me() { e.I32Addr(waits); e.GGet(tid); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); }
            void Unnote() { e.Get(noted); e.If(); Me(); e.I32(0); e.Store(WOp.I32AtomicStore); e.End(); }
            var top = e.Loop();
            e.Get(0); e.Load(WOp.I32AtomicLoad); e.Tee(s); e.I32(-2); e.Op(WOp.I32Eq);
            e.If(); Unnote(); e.I32(2); e.Op(WOp.Return); e.End();
            e.Get(s); e.I32(0); e.Op(WOp.I32LtS);
            e.Get(s); e.GGet(tid); e.Op(WOp.I32Eq); e.Op(WOp.I32Or);
            e.If(); Unnote(); e.I32(0); e.Op(WOp.Return); e.End();
            e.Get(s); e.Op(WOp.I32Eqz);
            e.If();
            e.Get(0); e.I32(0); e.GGet(tid); e.Load(WOp.I32AtomicRmwCmpxchg); e.Op(WOp.I32Eqz);
            e.If(); Unnote(); e.I32(1); e.Op(WOp.Return); e.End();
            e.Else();
            // another thread (s) runs it: note the wait, then follow the owners
            e.GGet(tid); e.I32(CctorWaitThreads); e.Op(WOp.I32LtU);
            e.If(); Me(); e.Get(0); e.Store(WOp.I32AtomicStore); e.I32(1); e.Set(noted); e.End();
            e.Get(s); e.Set(o); e.I32(0); e.Set(k);
            {
                var chainDone = e.Block(); var chain = e.Loop();
                e.Get(o); e.GGet(tid); e.Op(WOp.I32Eq);
                e.If(); Unnote(); e.I32(0); e.Op(WOp.Return); e.End();
                e.Get(o); e.I32(1); e.Op(WOp.I32LtS); e.Get(o); e.I32(CctorWaitThreads); e.Op(WOp.I32GeU); e.Op(WOp.I32Or);
                e.Get(k); e.I32(64); e.Op(WOp.I32GeU); e.Op(WOp.I32Or); e.BrIf(chainDone);
                Slot(o); e.Load(WOp.I32AtomicLoad); e.Tee(w); e.Op(WOp.I32Eqz); e.BrIf(chainDone);
                e.Get(w); e.Load(WOp.I32AtomicLoad); e.Set(o);
                e.Get(k); e.I32(1); e.Op(WOp.I32Add); e.Set(k);
                e.Br(chain); e.End(); e.End();
            }
            // (workers sleep on the word, the main thread spins: it may not block)
            e.GGet(tid); e.I32(1); e.Op(WOp.I32Ne);
            e.If(); e.Get(0); e.Get(s); e.I64(1000000); e.Load(WOp.MemoryAtomicWait32); e.Op(WOp.Drop); e.End();
            e.End();
            e.Br(top);
            e.End();
            e.I32(0);
            return _cctorEnter;
        }
    }

    /// <summary>(state word): the initializer ran: done, and the threads that wait for it woken.</summary>
    WasmFunction CctorExitFn
    {
        get
        {
            if (_cctorExit != null) return _cctorExit;
            _cctorExit = Module.AddFunction("rt.cctor_exit", new FuncType([ValType.I32], []));
            var e = new Emitter(_cctorExit);
            e.Get(0); e.I32(-1); e.Store(WOp.I32AtomicStore);
            e.Get(0); e.I32(-1); e.Load(WOp.MemoryAtomicNotify); e.Op(WOp.Drop);
            return _cctorExit;
        }
    }

    // ------------------------------------------------------------------ the generated parts

    /// <summary>Finish's end, the threaded build: the worker's start and the parking exports (SPEC 7.2).</summary>
    void EmitThreadEntry()
    {
        // (a module that runs no thread, IL2WASM_NO_THREADS or the build without threads: unshared memory, so a host
        // needs no cross-origin isolation and Web APIs take views instead of copies. Its Atomic.Wait32 is lowered to
        // "timed out" (IlCompiler.TryIntrinsic) and EventLoop.Wait32 sleeps through the host, so no memory.atomic.wait,
        // which traps on unshared memory, runs; the other atomic instructions are valid on it. Lead DECISION 21:45: behind
        // IL2WASM_UNSHARED_MEMORY=1 until every host reads the module's memory flag, then on by default)
        if (!ThreadBuild) { if (UnsharedMemory) Module.MemoryShared = false; return; }
        void Export(string name, string method)
        {
            var target = FunctionFor(CoreMethod("Il2Wasm.Runtime", "Threads", method));
            var w = Module.AddFunction("export " + name, target.Type);
            w.Exports.Add(name);
            var we = new Emitter(w);
            for (int i = 0; i < target.Type.Params.Length; i++) we.Get(i);
            we.Call(target);
        }
        Export("il2wasm_park", "ParkAll");
        Export("il2wasm_resume", "ResumeAll");
        Export("il2wasm_parked_count", "ParkedCount");
        Export("il2wasm_live_workers", "LiveCount");
        // (what the counts and the lock call, asked for here, with the program, not when they are written late)
        if (Groups.Any)
            foreach (var name in new[] { "ArenaRetainSlow", "ArenaReleaseSlow", "RunDeferredDestroys" })
                if (TryCoreMethod("Il2Wasm.Runtime", "Rt", name) is { } m) FunctionFor(m);
        _ = LockExit;
        if (Solution != null) _ = Solution.ThreadEscape; // (IL2WASM_IL_THREADS_TRACE=1 reports it)
        var run = FunctionFor(CoreMethod("Il2Wasm.Runtime", "Threads", "Run"));
        var f = Module.AddFunction("__thread_entry", new FuncType([ValType.I32, ValType.I32, ValType.I32, ValType.I32], []));
        f.Exports.Add("__thread_entry");
        var e = new Emitter(f);
        e.Get(0); e.GSet(StackPointer);
        e.Get(1); e.GSet(TlsBaseGlobal);
        e.Get(2); e.GSet(ThreadIdGlobal);
        var caught = e.Block(ValType.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(3); e.Call(run);
        // (the thread's stack and thread-local block are not used any more: Threads can reuse them)
        e.Get(1); e.I32Addr(new LateAddr(() => TlsSize)); e.Op(WOp.I32Add); e.I32(1); e.Store(WOp.I32AtomicStore); if (WantsState) { StateFns(); e.Call(WorkerExit!); }
        e.Op(WOp.Return);
        e.End();
        e.Op(WOp.Unreachable);
        e.End();
        int ex = e.AddLocal(ValType.I32);
        e.Set(ex);
        if (TryCoreMethod("Il2Wasm.Runtime", "Rt", "ReportUnhandled") is { } report) { e.Get(ex); e.Call(FunctionFor(report)); }
        e.Get(1); e.I32Addr(new LateAddr(() => TlsSize)); e.Op(WOp.I32Add); e.I32(1); e.Store(WOp.I32AtomicStore); if (WantsState) { StateFns(); e.Call(WorkerExit!); }
    }

    /// <summary>GenerateLate's end, the threaded build: the counts made atomic (after the groups' rewrite, whose member
    /// counts they keep, with the group's lock: Rt.ArenaRetainSlow, ArenaReleaseSlow), and the release of a thread's
    /// thread statics.</summary>
    void EmitThreadsLate()
    {
        if (!ThreadBuild) { CheckNoWaits(); return; }
        AtomicCounts();
        if (_releaseThreadStatics != null)
        {
            var e = new Emitter(_releaseThreadStatics);
            foreach (var f in _tlsFields)
            {
                var k = Kinds.Of(f.FieldType);
                if (k == VK.Ref)
                {
                    int i = _tlsBlockAt[(f.OwningType, 3)], off = f.Offset.AsInt;
                    var at = new LateAddr(() => TlsOffsets()[i] + off);
                    int old = e.AddLocal(ValType.I32);
                    e.GGet(TlsBaseGlobal); e.I32Addr(at); e.Op(WOp.I32Add); e.Load(WOp.I32Load); e.Set(old);
                    e.GGet(TlsBaseGlobal); e.I32Addr(at); e.Op(WOp.I32Add); e.I32(0); e.Store(WOp.I32Store);
                    e.Get(old); e.Call(Rt.Release);
                }
                else if (k == VK.Struct && Kinds.Counted(f.FieldType))
                {
                    int i = _tlsBlockAt[(f.OwningType, 3)], off = f.Offset.AsInt;
                    e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[i] + off)); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(f.FieldType));
                }
            }
            // (the blocks a thread made for made instances of shared canonical code, DynTypes.ReleaseThreadBlocks)
            if (_releaseDynThread != null) e.Call(_releaseDynThread);
        }
    }

    /// <summary>A module with unshared memory runs no memory.atomic.wait (it traps there): the build without threads lowers
    /// Atomic.Wait32 to "timed out" and its event loop sleeps through the host. Checked here, at the end of generation, so a
    /// later change that brings one in fails the compile instead of a page. (il2wasm.safepoint, made for the state exports,
    /// waits only while a park is requested, which a module with no worker never waits for: host/state.mjs's park.)</summary>
    void CheckNoWaits()
    {
        if (Module.MemoryShared) return;
        foreach (var f in Module.Functions)
        {
            if (f.IsImport || f.Name == "il2wasm.safepoint") continue;
            foreach (var ins in f.Body)
                if (ins.Op is WOp.MemoryAtomicWait32 or WOp.MemoryAtomicWait64)
                    throw new InvalidOperationException($"memory.atomic.wait in {f.Name} of a module with unshared memory (IL2WASM_UNSHARED_MEMORY): it would trap");
        }
    }

    /// <summary>rt.retain and rt.release as compare-and-swap loops (RuntimeFns2.EmitThreadSupport): the count is
    /// exchanged for the new one, so a count that changes its meaning meanwhile (an object joining a group, Rt.ArenaJoin)
    /// is seen; the release that takes the last reference destroys the object, at once. Immortal (-1) and dead (0) stay.
    /// A group's member (below -1) counts in its word with no lock while it keeps outside references; its first and
    /// its last go under its group's lock (Rt.ArenaRetainSlow, ArenaReleaseSlow: 0 when it was no member by then).</summary>
    void AtomicCounts()
    {
        bool groups = Groups.Any && TryCoreMethod("Il2Wasm.Runtime", "Rt", "ArenaRetainSlow") != null;
        var retainSlow = groups ? ArenaRt("ArenaRetainSlow") : null;
        var releaseSlow = groups ? ArenaRt("ArenaReleaseSlow") : null;
        // (the part protocol's count words, -(outside + 2): a part is held by objects no other thread reaches, which is what
        // lets a pair or list be taken in a threaded build (Memory/Groups.cs PartsThreadLocal), so its first and last
        // outside references take no lock: PartRetainSlow and PartReleaseSlow, plainly)
        if (Parts)
        {
            retainSlow = PartSlow("rt.retain_slow_part", PartRetainSlowFn, retainSlow);
            releaseSlow = PartSlow("rt.release_slow_part", PartReleaseSlowFn, releaseSlow);
        }
        // (the shared counts as straight bodies too, without a loop: an immortal or dead object at once, a positive count by one
        // compare-and-swap, anything else, or a lost race, by the loop's function. IL2WASM_STRAIGHT_ATOMIC=1 only: measured no gain on the tree scene)
        if (s_noStraightPlain || s_straightAtomic != "1") { EmitRetain(Rt.Retain, true, retainSlow); EmitRelease(Rt.Release, true, releaseSlow); }
        else
        {
            var rl = Module.AddFunction("rt.retain_loop", new FuncType([ValType.I32], [ValType.I32]));
            EmitRetain(rl, true, retainSlow);
            EmitRetainAtomic(Rt.Retain, rl);
            var ll = Module.AddFunction("rt.release_loop", new FuncType([ValType.I32], []));
            EmitRelease(ll, true, releaseSlow);
            EmitReleaseAtomic(Rt.Release, ll);
        }
        // (the same for objects no other thread can reach, Memory/Threads.cs: the word read and written plainly; a group's
        // member's first and last outside references still under its group's lock, which other members' threads share)
        // (a body with no loop, as the unthreaded build's rt.retain and rt.release are, so that V8 inlines it into the caller;
        // what is not a plain count goes to the loops, as before. IL2WASM_NO_STRAIGHT_PLAIN=1: the loop bodies)
        if (_retainAdd != null) EmitRetainAdd(_retainAdd);
        if (_releaseSub != null) EmitReleaseSub(_releaseSub);
        if (_retainPlain != null)
        {
            if (s_noStraightPlain) EmitRetain(_retainPlain, false, retainSlow);
            else
            {
                var slow = Module.AddFunction("rt.retain_plain_slow", new FuncType([ValType.I32], [ValType.I32]));
                EmitRetain(slow, false, retainSlow);
                EmitRetainPlain(_retainPlain, slow);
            }
        }
        if (_releasePlain != null)
        {
            if (s_noStraightPlain) EmitRelease(_releasePlain, false, releaseSlow);
            else
            {
                var slow = Module.AddFunction("rt.release_plain_slow", new FuncType([ValType.I32], []));
                EmitRelease(slow, false, releaseSlow);
                EmitReleasePlain(_releasePlain, slow);
            }
        }
    }

    /// <summary>A slow path of the threaded counts that tells a part from a group's member (Rt.PartUOff of its type): the
    /// part's own, else `other` (a group's, whose answer 0 means no member by then), else 1 (nothing more to do).</summary>
    WasmFunction PartSlow(string name, WasmFunction part, WasmFunction? other)
    {
        var f = Module.AddFunction(name, new FuncType([ValType.I32], [ValType.I32]));
        var e = new Emitter(f);
        e.Get(0); e.Load(WOp.I32Load, 4); e.Call(PartUOffFn);
        e.If(ValType.I32);
        e.Get(0); e.Call(part); e.I32(1);
        e.Else();
        if (other != null) { e.Get(0); e.Call(other); } else e.I32(1);
        e.End();
        return f;
    }

    /// <summary>The count word exchanged for value (on the stack after the word's address and the old value r): a
    /// compare-and-swap that branches to done when it took, or (plain) a store that always takes.</summary>
    static void Exchange(Emitter e, bool atomic, int r, Action value, Label done)
    {
        if (atomic) { e.Get(0); e.Get(r); value(); e.Load(WOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(WOp.I32Eq); e.BrIf(done); }
        else { e.Get(0); value(); e.Store(WOp.I32Store); e.Br(done); }
    }

    static readonly string? s_straightAtomic = System.Environment.GetEnvironmentVariable("IL2WASM_STRAIGHT_ATOMIC");
    static readonly bool s_noStraightPlain = System.Environment.GetEnvironmentVariable("IL2WASM_NO_STRAIGHT_PLAIN") == "1";

    /// <summary>The part-or-member branch of the plain counts' slow case as a function of its own: the plain bodies stay as small as the
    /// unthreaded rt.retain and rt.release, which the engine puts into its callers (a program with a part pair somewhere paid the
    /// dispatch's code in every count: churn 0.131 against 0.118 ms with no parts).</summary>
    WasmFunction PartDispatch(string name, WasmFunction part, WasmFunction slow, bool retain)
    {
        if (_partDispatch.TryGetValue(name, out var f)) return f;
        f = Module.AddFunction(name, new FuncType([ValType.I32], []));
        var e = new Emitter(f);
        IfPart(e, 0, () => { e.Get(0); e.Call(part); }, () => { e.Get(0); e.Call(slow); if (retain) e.Op(WOp.Drop); });
        return _partDispatch[name] = f;
    }
    readonly Dictionary<string, WasmFunction> _partDispatch = new();

    /// <summary>rt.retain_plain without a loop: a plain object's count plus one, a member's outside count one more, anything
    /// else (a member with no outside reference: the group's lock) by the loop's function.</summary>
    void EmitRetainPlain(WasmFunction f, WasmFunction slow)
    {
        f.Body.Clear(); f.Locals.Clear();
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        e.Get(0); e.Load(WOp.I32Load); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
        e.Else();
        e.Get(r); e.I32(-2); e.Op(WOp.I32LtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
        e.Else();
        e.Get(r); e.I32(-2); e.Op(WOp.I32Eq);
        e.If();
        if (Parts) { e.Get(0); e.Call(PartDispatch("rt.retain_dispatch", PartRetainSlowFn, slow, true)); }
        else { e.Get(0); e.Call(slow); e.Op(WOp.Drop); }
        e.End();
        e.End();
        e.End();
        e.End();
        e.Get(0);
    }

    /// <summary>rt.release_plain without a loop (see EmitRetainPlain).</summary>
    void EmitReleasePlain(WasmFunction f, WasmFunction slow)
    {
        f.Body.Clear(); f.Locals.Clear();
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        e.Get(0); e.Load(WOp.I32Load); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
        e.Get(r); e.I32(1); e.Op(WOp.I32Eq);
        e.If(); e.Get(0); e.Call(Rt.Destroy); e.End();
        e.Else();
        e.Get(r); e.I32(-3); e.Op(WOp.I32LtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
        e.Else();
        e.Get(r); e.I32(-1); e.Op(WOp.I32LtS);
        e.If();
        if (Parts) { e.Get(0); e.Call(PartDispatch("rt.release_dispatch", PartReleaseSlowFn, slow, false)); }
        else { e.Get(0); e.Call(slow); }
        e.End();
        e.End();
        e.End();
        e.End();
    }

    /// <summary>rt.retain without a loop: immortal (-1) and dead (0) objects are left at once, a positive count goes up by one
    /// compare-and-swap that took, and anything else (a group's member, a lost race) goes to the loop's function.</summary>
    void EmitRetainAtomic(WasmFunction f, WasmFunction loop)
    {
        f.Body.Clear(); f.Locals.Clear();
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        e.Get(0); e.Load(WOp.I32AtomicLoad); e.Tee(r); e.I32(-1); e.Op(WOp.I32LtS);
        e.If(); e.Get(0); e.Call(loop); e.Op(WOp.Drop);
        e.Else();
        e.Get(r); e.I32(0); e.Op(WOp.I32GtS);
        e.If();
        e.Get(0); e.Get(r); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Load(WOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(WOp.I32Ne);
        e.If(); e.Get(0); e.Call(loop); e.Op(WOp.Drop); e.End();
        e.End();
        e.End();
        e.End();
        e.Get(0);
    }

    /// <summary>rt.release without a loop (see EmitRetainAtomic): the last reference, a group's member and a lost race go to the loop.</summary>
    void EmitReleaseAtomic(WasmFunction f, WasmFunction loop)
    {
        f.Body.Clear(); f.Locals.Clear();
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        e.Get(0); e.Load(WOp.I32AtomicLoad); e.Tee(r); e.I32(-1); e.Op(WOp.I32LtS);
        e.If(); e.Get(0); e.Call(loop);
        e.Else();
        e.Get(r); e.I32(1); e.Op(WOp.I32GtS);
        e.If();
        e.Get(0); e.Get(r); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Load(WOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(WOp.I32Ne);
        e.If(); e.Get(0); e.Call(loop); e.End();
        e.Else();
        e.Get(r); e.I32(1); e.Op(WOp.I32Eq);
        e.If(); e.Get(0); e.Call(loop); e.End();
        e.End();
        e.End();
        e.End();
    }

    void EmitRetain(WasmFunction f, bool atomic, WasmFunction? slow)
    {
        f.Body.Clear(); f.Locals.Clear();
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        var done = e.Block(); var top = e.Loop();
        e.Get(0); e.Load(atomic ? WOp.I32AtomicLoad : WOp.I32Load); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
        e.If();
        Exchange(e, atomic, r, () => { e.Get(r); e.I32(1); e.Op(WOp.I32Add); }, done);
        e.Br(top);
        e.End();
        if (slow != null)
        {
            e.Get(r); e.I32(-1); e.Op(WOp.I32GeS); e.BrIf(done);
            e.Get(r); e.I32(-2); e.Op(WOp.I32LtS);
            e.If();
            Exchange(e, atomic, r, () => { e.Get(r); e.I32(1); e.Op(WOp.I32Sub); }, done);
            e.Br(top);
            e.End();
            e.Get(0); e.Call(slow); e.BrIf(done);
            e.Br(top);
        }
        e.End(); e.End();
        e.End();
        e.Get(0);
    }

    void EmitRelease(WasmFunction f, bool atomic, WasmFunction? slow)
    {
        f.Body.Clear(); f.Locals.Clear();
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        var done = e.Block(); var top = e.Loop();
        e.Get(0); e.Load(atomic ? WOp.I32AtomicLoad : WOp.I32Load); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
        e.If();
        if (atomic) { e.Get(0); e.Get(r); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Load(WOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(WOp.I32Ne); e.BrIf(top); }
        else { e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store); }
        e.Get(r); e.I32(1); e.Op(WOp.I32Eq);
        e.If(); e.Get(0); e.Call(Rt.Destroy); e.End();
        e.Br(done);
        e.End();
        if (slow != null)
        {
            e.Get(r); e.I32(-1); e.Op(WOp.I32GeS); e.BrIf(done);
            e.Get(r); e.I32(-3); e.Op(WOp.I32LtS);
            e.If();
            Exchange(e, atomic, r, () => { e.Get(r); e.I32(1); e.Op(WOp.I32Add); }, done);
            e.Br(top);
            e.End();
            e.Get(0); e.Call(slow); e.BrIf(done);
            e.Br(top);
        }
        e.End(); e.End();
        e.End();
    }

    WasmFunction? _retainAdd, _releaseSub;
    /// <summary>The loop-free atomic counts (SHIFT-3.md 2.4.2) of objects that are never a group's member or a part
    /// (FunctionLowering.CountWithoutLoop): named as counts (Rc.IsRetain/IsRelease read "count Retain "/"count Release ") so
    /// the module's count passes treat them as rt.retain and rt.release.</summary>
    internal WasmFunction RetainAdd => _retainAdd ??= Module.AddFunction("count Retain loop-free", new FuncType([ValType.I32], [ValType.I32]));
    internal WasmFunction ReleaseSub => _releaseSub ??= Module.AddFunction("count Release loop-free", new FuncType([ValType.I32], []));

    /// <summary>IThreadFacts.CountWithoutLoop (SHIFT-3.md 2.4.2; Memory/Threads.cs asks through ThreadEscape.CountWithoutLoopHook,
    /// set after each round's solve): the value's exact types when the type sets know them, else its static type's cone,
    /// hold no cycle-capable, part or part-list type.</summary>
    internal bool CountWithoutLoopAt(MethodDesc m, Il2Wasm.IL.Ir.Node v)
    {
        // (an empty set is no evidence, t649's lesson: a shared canonical method's values have none; then the static type's cone)
        if (Solution?.ExactTypes(m, v) is { } exact && exact.Any())
        {
            foreach (var t in exact) if (!CountsWithoutLoop(t)) return false;
            return true;
        }
        return v.Type is { } st && ConeCountsWithoutLoop(st);
    }

    /// <summary>An object of this exact type is never a cycle group's member, a part or a part list: its count word is a
    /// positive count, 0 or -1 only.</summary>
    internal bool CountsWithoutLoop(TypeDesc t)
    {
        if (_loopFree.TryGetValue(t, out bool r)) return r;
        r = !SharedForm(t) && Groups.SccOf(t) == 0 && !Groups.CycleTypes.Contains(t) && !Groups.PartTypes.Any(p => p.Type == t) && !Groups.PartListTypes.Any(p => p.ListType == t);
        return _loopFree[t] = r;
    }
    readonly Dictionary<TypeDesc, bool> _loopFree = new();

    /// <summary>No cycle-capable or part type is a value of this static type (unknown exact types: the cone).</summary>
    internal bool ConeCountsWithoutLoop(TypeDesc st)
    {
        if (_coneLoopFree.TryGetValue(st, out bool r)) return r;
        r = !SharedForm(st) && !Groups.CycleTypes.Any(c => c.CanCastTo(st)) && !Groups.PartTypes.Any(p => p.Type.CanCastTo(st)) && !Groups.PartListTypes.Any(p => p.ListType.CanCastTo(st));
        return _coneLoopFree[st] = r;
    }
    readonly Dictionary<TypeDesc, bool> _coneLoopFree = new();

    /// <summary>A type of shared generic code (a canonical form, __Canon or the universal canon in it): the objects a value of it
    /// holds at run time are of the instances made for it (by the program, reflection or MakeGenericType), whose counts the
    /// group sets name by their own types, not by the shared form; so it is never taken for one that counts without a loop.</summary>
    static bool SharedForm(TypeDesc t) => t.IsCanonicalSubtype(CanonicalFormKind.Any);

    /// <summary>rt.retain_add: a positive count plus one by one atomic add; null, 0 (dead) and -1 (immortal) left. A positive
    /// count cannot fall to 0 between the read and the add: the caller holds one of its references.</summary>
    void EmitRetainAdd(WasmFunction f)
    {
        var e = new Emitter(f);
        int r = e.AddLocal(ValType.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        e.Get(0); e.Load(WOp.I32AtomicLoad); e.Tee(r); e.I32(0); e.Op(WOp.I32GtS);
        e.If(); e.Get(0); e.I32(1); e.Load(WOp.I32AtomicRmwAdd); e.Op(WOp.Drop); e.End();
        e.End();
        e.Get(0);
    }

    /// <summary>rt.release_sub: a positive count less one by one atomic sub, the object destroyed by the release that took
    /// it from 1; null, 0 and -1 left.</summary>
    void EmitReleaseSub(WasmFunction f)
    {
        var e = new Emitter(f);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        e.Get(0); e.Load(WOp.I32AtomicLoad); e.I32(0); e.Op(WOp.I32GtS);
        e.If();
        e.Get(0); e.I32(1); e.Load(WOp.I32AtomicRmwSub); e.I32(1); e.Op(WOp.I32Eq);
        e.If(); e.Get(0); e.Call(Rt.Destroy); e.End();
        e.End();
        e.End();
    }

    WasmFunction? _retainPlain, _releasePlain;
    /// <summary>rt.retain_plain and rt.release_plain: the counts of objects no other thread can reach (the threaded
    /// build; Memory/Threads.cs); bodies written with rt.retain's (AtomicCounts).</summary>
    internal WasmFunction RetainPlain => _retainPlain ??= Module.AddFunction("rt.retain_plain", new FuncType([ValType.I32], [ValType.I32]));
    internal WasmFunction ReleasePlain => _releasePlain ??= Module.AddFunction("rt.release_plain", new FuncType([ValType.I32], []));

    /// <summary>The release of what a slot holds (its type set, or its declared type's cone): rt.release_plain where no
    /// object of those types can be reached by another thread, else rt.release (always rt.release without threads).</summary>
    internal WasmFunction ReleaseOfHeldField(FieldDesc f) =>
        ThreadBuild && Solution is { } sol && !sol.ThreadEscape.MayShareField(f, f.FieldType, counts: true) ? ReleasePlain : Rt.Release;

    internal WasmFunction ReleaseOfHeldElements(TypeDesc elementType) =>
        ThreadBuild && Solution is { } sol && !sol.ThreadEscape.MayShareElements(elementType, false, elementType, counts: true) ? ReleasePlain : Rt.Release;

    /// <summary>Objects of this declared type may be reached by another thread.</summary>
    internal bool SharesType(TypeDesc? t) => ThreadBuild && (Solution is not { } sol || sol.ThreadEscape.MayShare(null, t));

    /// <summary>What the slot a store at this site replaces may be reached by another thread (by the slot's type set).</summary>
    internal bool SharesSlot(Il2Wasm.IL.Ir.Node site, TypeDesc t)
    {
        if (!ThreadBuild) return false;
        if (Solution is not { } sol) return true;
        return site.Op switch
        {
            Il2Wasm.IL.Ir.Opc.StFld or Il2Wasm.IL.Ir.Opc.StSFld when site.X is FieldDesc f => sol.ThreadEscape.MayShareField(f, t, counts: true),
            Il2Wasm.IL.Ir.Opc.StElem when site.A[0].Type is ArrayType at => sol.ThreadEscape.MayShareElements(at.ElementType, true, t, counts: true),
            _ => sol.ThreadEscape.MayShare(null, t),
        };
    }
}
