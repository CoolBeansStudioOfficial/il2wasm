#nullable enable
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Lower;

// The program's roots beyond Main (SPEC 6.1, 8): a project's assemblies and its packages' carry exports
// ([UnmanagedCallersOnly(EntryPoint = ...)]), and a project with no Main (a library: an engine's scripts, a page's
// code) is compiled from its exports alone. Each round of the whole-program loop gets the same roots (CarryOver).
public sealed partial class IlCompiler
{
    /// <summary>Assemblies whose exports are roots besides the entry's own (the project's assemblies and its
    /// packages': not the framework's).</summary>
    public List<EcmaModule> ExportModules { get; } = [];

    /// <summary>The program's own assembly when there is no entry (a library compiled from its exports): the
    /// assembly the reflection records start from (Assemblies.cs).</summary>
    public EcmaModule? ProgramModule { get; set; }

    /// <summary>The modules whose exports are roots: the entry's, then ExportModules, each once.</summary>
    IEnumerable<EcmaModule> ExportModulesOf(MethodDesc? entry)
    {
        var seen = new HashSet<EcmaModule>();
        if (entry?.OwningType is MetadataType { Module: EcmaModule em } && seen.Add(em)) yield return em;
        if (ProgramModule != null && seen.Add(ProgramModule)) yield return ProgramModule;
        foreach (var m in ExportModules) if (seen.Add(m)) yield return m;
    }

    /// <summary>What a later round of the whole-program loop takes over from this one's set-up: the native
    /// libraries' tables and the roots.</summary>
    void CarryOver(IlCompiler next)
    {
        // (what is a function of the types alone: dispatch's owner definitions and the implementations found)
        next._dispatchDefs = _dispatchDefs;
        if (System.Environment.GetEnvironmentVariable("IL2WASM_NO_SHARED_IMPL") != "1") next._impl = _impl;
        foreach (var p in _nativePaths) next.LoadNatives(p);
        next.ExportModules.AddRange(ExportModules);
        next.ProgramModule = ProgramModule;
        next.KeepMetadata.AddRange(KeepMetadata);
        CarryOverLibraries(next);
        // (the plugins: what they registered, the state exports, Facts.Rewrite: PluginHooks.cs)
        next.StateExports = StateExports;
        next.Plugins.AddRange(Plugins);
        next.PluginResult = PluginResult;
    }

    /// <summary>Whether the program has any export (a library with none has no roots).</summary>
    public bool HasExports(MethodDesc? entry) => ExportModulesOf(entry).Any(m => ExportMethods(m).Any());

    /// <summary>Every export of the module: the program's and its packages' (ExportModulesOf), then the core library's own in a
    /// build with one thread: Il2Wasm.Runtime.EventLoop's, which the host's event loop calls on a page (il2wasm_timers,
    /// il2wasm_work, il2wasm_host_complete: Boundary/EventLoop.cs). Not in a build with threads, whose timer thread, workers
    /// and pump do that work.</summary>
    internal IEnumerable<(string Name, MethodDesc Method)> AllExports(MethodDesc? entry)
    {
        foreach (var em in ExportModulesOf(entry)) foreach (var x in ExportMethods(em)) yield return x;
        if (NoThreads && _ctx.SystemModule.GetType("Il2Wasm.Runtime"u8, "EventLoop"u8, throwIfNotFound: false) is MetadataType loop)
            foreach (var x in ExportMethodsOf(loop)) yield return x;
    }
}
