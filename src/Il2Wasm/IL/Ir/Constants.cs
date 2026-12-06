#nullable enable
using System;
using System.Linq;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Ir;

/// <summary>The runtime intrinsics whose value is fixed when the program is compiled (the program as compiled here:
/// one thread, no groups yet; the runtime's IL2WASM_* switches as the operation-tree compiler bakes them). The importer
/// folds them, so the code behind a switch that is off is never reached, as Folding.cs did.</summary>
public static class Constants
{
    /// <summary>il-runtime: the module is the checked build (Rt.Checked is 1: Lower/Checks.cs).</summary>
    public static bool CheckedBuild;
    /// <summary>The module counts its objects (IlCompiler.CountObjects, the tests' leak check).</summary>
    public static bool ObjectsCounted;
    /// <summary>The threaded build (Lower/Threads.cs): the program can start a thread, so the runtime's thread code is
    /// compiled in (Rt.ThreadMode 1, Rt.SingleThreaded 0) and whether the runtime lock is held is asked at run time.
    /// Set by IlCompiler.Compile's restart once a round's reach finds Threads.SpawnCore.</summary>
    public static bool Threads;
    /// <summary>The program asks GC.GetGeneration (a program assembly refers to it): the allocator records each object's birth (Rt.GenTrack,
    /// Boundary/GenTable.cs). Set by IlCompiler.Compile.</summary>
    public static bool Generations;
    /// <summary>The program can add a handler to AppDomain.FirstChanceException (AppContext.add_FirstChanceException is reached):
    /// every throw and rethrow raises it (Rt.FirstChanceWanted 1, Boundary/Runtime.cs OnThrow; a rethrow's hook, FunctionLowering).
    /// Set by IlCompiler.Compile, as Generations is.</summary>
    public static bool FirstChance;
    /// <summary>The program asks a stack frame for its method (Meta.FrameMethod is reached: StackFrame.GetMethod,
    /// Exception.TargetSite and Source, MethodBase.GetCurrentMethod): the frames' methods table and the hidden throwers' notes are
    /// built (Rt.FramesWanted 1, Lower/FrameMethods.cs). Set by IlCompiler.Compile, as Generations is.</summary>
    public static bool Frames;
    /// <summary>IL2WASM_MEMSTATS=1 (a diagnosis): the runtime reports where its heap's memory is at each growth and at the end.</summary>
    public static bool MemStats = Environment.GetEnvironmentVariable("IL2WASM_MEMSTATS") == "1"; // (the tests leak check turns it on for the programs it compiles)

    public static long? OfIntrinsic(MethodDesc m)
    {
        if (m.Signature.Length != 0 || m.OwningType is not MetadataType ot || ot.GetName() != "Rt" || ot.GetNamespace() != "Il2Wasm.Runtime") return null;
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em || !em.HasCustomAttribute("Il2Wasm.Runtime", "IntrinsicAttribute")) return null;
        var name = m.GetName();
        if (Threads)
            switch (name)
            {
                case "ThreadMode": return 1;
                case "SingleThreaded": return 0;
                // (asked of the lock at run time: Lower/Threads.cs)
                case "RuntimeLockHeld": return null;
            }
        switch (name)
        {
            case "GenTrack": return Generations ? 1 : 0; // GC.GetGeneration is asked (Boundary/GenTable.cs)
            case "FirstChanceWanted": return FirstChance ? 1 : 0; // AppDomain.FirstChanceException can have a handler
            case "FramesWanted": return Frames ? 1 : 0; // a frame's method is asked (Lower/FrameMethods.cs)
            case "Checked": return CheckedBuild ? 1 : 0; // il-runtime: the checked build (Lower/Checks.cs)
            case "CanonOn": return Il2Wasm.IL.Types.IlContext.CanonEnabled ? 1 : 0; // (shared canonical code: Boundary/DynTypes.cs)
            case "MemStatsOn": return MemStats ? 1 : 0; // (IL2WASM_MEMSTATS=1: the heap report, Runtime.cs MemStatsReport)
            case "ThreadMode": case "ShareCheck": case "WideSizes": case "RuntimeLockHeld":
            case "DeadlockDump": case "ArrayMoveMode":
            // (S2, Lower/Groups.cs: a group's members are let go in the three passes; whether any object is a weak
            // handle's target is the marks' answer, Rt.WeakAny, lowered)
            case "FusedDrop":
                return 0;
            case "SingleThreaded": case "RipePages": case "HoldPages":
                return 1;
        }
        return Switch(name);
    }

    /// <summary>The members the target fixes (as Folding.cs's KnownBool): no SIMD instructions are emitted yet, so the
    /// scalar paths are taken; no event tracing, no code generation at run time, no debugger, no startup hooks;
    /// invariant globalization (SPEC 9).</summary>
    public static long? Known(MethodDesc m)
    {
        if (m.OwningType is not MetadataType t) return null;
        var outer = t;
        while (outer.ContainingType is MetadataType c) outer = c;
        var ns = outer.GetNamespace();
        var owner = (t.ContainingType is MetadataType ct ? (ct.GetNamespace() + "." + ct.GetName() + ".") : (t.GetNamespace().Length > 0 ? t.GetNamespace() + "." : "")) + t.GetName();
        switch (m.GetName())
        {
            case "get_IsHardwareAccelerated" when ns is "System.Runtime.Intrinsics" or "System.Numerics": return 0;
            case "get_IsSupported" when ns.StartsWith("System.Runtime.Intrinsics."): return 0;
            case "get_IsSupported" when owner is "System.Diagnostics.Tracing.EventSource" or "System.StartupHookProvider": return 0;
            case "get_IsDynamicCodeSupported" or "get_IsDynamicCodeCompiled" when owner == "System.Runtime.CompilerServices.RuntimeFeature": return 0;
            case "get_IsAttached" when owner == "System.Diagnostics.Debugger": return 0;
            case "get_Invariant" when owner is "System.Globalization.GlobalizationMode" or "System.Globalization.GlobalizationMode.Settings": return 1;
            case "get_UseNls" when owner == "System.Globalization.GlobalizationMode": return 0;
        }
        return null;
    }

    /// <summary>Rt.No*, the *Break test hooks and the reports: IL2WASM_* at compile time (0 when unset).</summary>
    public static long? Switch(string name)
    {
        static string Snake(string s) => string.Concat(s.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + c : char.ToUpperInvariant(c).ToString()));
        static string? Env(string s) => Environment.GetEnvironmentVariable("IL2WASM_" + s);
        // (the same answer as the solver's: IL2WASM_NO_THREADS=1, or what a test set before the compile)
        if (name == "NoThreads") return Il2Wasm.IL.Lower.IlCompiler.NoThreads ? 1 : 0;
        if (name == "NoPlainParts")
            return Env("NO_PLAIN_PARTS") == "1" || Env("PLAIN_PARTS") != "1" && string.IsNullOrEmpty(Env("PLAIN_PARTS_BREAK")) ? 1 : 0;
        // (the owner's rulings on the group fallback, docs/MEMORY-IR.md section 11, Q1-Q3: the drop check stays, the run-time
        // owner-chain search (at most 8 steps) stays, and a subtree cut from a living structure is destroyed at the store that
        // cuts it. All on; IL2WASM_NO_DROP_CHECK=1, IL2WASM_NO_OWNED_CHAIN=1, IL2WASM_NO_CHAIN_WALK=1 and IL2WASM_NO_NODE_PATH=1
        // turn each off, to measure)
        if (name == "NoOwnedChain") return Env("NO_OWNED_CHAIN") == "1" ? 1 : 0;
        // (the walk up the owner chain for up-references, Rt.OnChain)
        if (name == "ChainWalk") return Env("NO_CHAIN_WALK") == "1" ? 0 : 1;
        if (name == "NoNodePath") return Env("NO_NODE_PATH") == "1" ? 1 : 0;
        // (a list's larger array over its array in one step, Rt.ReplaceArray: off, correct before clever; with no
        // up-references it left an arena an outside count it never gave back, c017; IL2WASM_ARRAY_REPLACE=1 turns it on)
        if (name == "NoArrayReplace") return Env("ARRAY_REPLACE") == "1" ? 0 : 1;
        // (a build that counts its objects frees a group's members through Rt.FreeObjectArena, which counts)
        if (name == "NoFreeList" && ObjectsCounted) return 1;
        if (name == "NoDropCheck") return Env("NO_DROP_CHECK") == "1" ? 1 : 0;
        // (the threaded build's Monitor as before shift 3: Monitor.Mono.cs)
        if (name == "OldMonitor") return Env("OLD_MONITOR") == "1" ? 1 : 0;
        if (name is "NodePathBreak" or "PlainPartsBreak") return int.TryParse(Env(Snake(name)), out var v) ? v : 0;
        if (name.StartsWith("No") && name.Length > 2 && char.IsUpper(name[2]) || name is "SlotWalkBreak" or "DropStats" or "StaleHolds" or "ArenaReport" or "GcStress")
            return Env(Snake(name)) == "1" ? 1 : 0;
        return null;
    }
}
