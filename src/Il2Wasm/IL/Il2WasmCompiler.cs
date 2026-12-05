#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using Il2Wasm.IL.Lower;
using Il2Wasm.IL.Types;

namespace Il2Wasm.IL;

/// <summary>What to compile (SPEC 2: the in-process API): a program's assemblies, as `dotnet build` wrote them, and the
/// framework they run on.</summary>
public sealed class CompileOptions
{
    /// <summary>The main assembly: Main is the root when it has one, else the exports of the program's assemblies.</summary>
    public required string MainAssembly { get; init; }
    /// <summary>The framework directory: il2wasm's CoreLib, the stock libraries above it and il2wasm.natives.txt
    /// (tools/build-corelib.mjs).</summary>
    public required string Framework { get; init; }
    /// <summary>The program's other assemblies (project and package references). Default: the managed assemblies next
    /// to the main one that are not the framework's.</summary>
    public IReadOnlyList<string>? Assemblies { get; init; }
    /// <summary>More assemblies, which win over a copy next to the main one; their exports are roots too.</summary>
    public IReadOnlyList<string> ExtraAssemblies { get; init; } = [];
    /// <summary>The checked build: freed memory poisoned and never reused, counts verified.</summary>
    public bool Checked { get; init; }
    /// <summary>The module's largest memory in 64 KiB pages (0: the default, 1 GiB).</summary>
    public int MaxPages { get; init; }
    /// <summary>Export what a host needs to save and restore an instance (docs/SNAPSHOT.md).</summary>
    public bool StateExports { get; init; }
    /// <summary>Assemblies (simple names) or types (full names) whose metadata is kept whole (SPEC 6.6).</summary>
    public IReadOnlyList<string> KeepMetadata { get; init; } = [];
    /// <summary>Plugin libraries (docs/PLUGINS.md), loaded in-process.</summary>
    public IReadOnlyList<string> Plugins { get; init; } = [];
    /// <summary>When set, the module's sourceMappingURL section names the source map there (SPEC 6.3).</summary>
    public string? SourceMapUrl { get; init; }
    /// <summary>The Web API binding backend (docs/WEB-BINDINGS.md): "js" (the default).</summary>
    public string WebBinding { get; init; } = "js";
}

/// <summary>What a compile gives: the module, its diagnostics, its source map, and the files a host needs beside it.</summary>
public sealed class CompileResult
{
    /// <summary>The module's bytes; empty when an error stopped the compile.</summary>
    public byte[] Module { get; init; } = [];
    public IReadOnlyList<Diagnostic> Diagnostics { get; init; } = [];
    /// <summary>Source Map v3 of the module (byte offsets to source lines).</summary>
    public string? SourceMap { get; init; }
    /// <summary>Files to place in the module's directory: native libraries' WASM, host-import modules' JavaScript.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
    /// <summary>Files the compiler wrote, to place in the module's directory: (name, content), e.g. the Web API bindings'
    /// web.glue.mjs.</summary>
    public IReadOnlyList<(string Name, byte[] Content)> GeneratedFiles { get; init; } = [];
    public bool Success => Module.Length > 0 && !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>The compiler as a library (SPEC 2). The command line (src/Il2Wasm.Cli) builds a project and calls this.</summary>
public static class Il2WasmCompiler
{
    public static CompileResult Compile(CompileOptions o)
    {
        var mainPath = Path.GetFullPath(o.MainAssembly);
        if (!File.Exists(Path.Combine(o.Framework, "System.Private.CoreLib.dll")))
            return Failed("IL2W0003", $"no framework directory with System.Private.CoreLib.dll: {o.Framework}");
        var ctx = new IlContext();
        var appDir = Path.GetDirectoryName(mainPath)!;
        var frameworkFiles = Directory.GetFiles(o.Framework, "*.dll").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        var names = frameworkFiles.Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // (the framework's assemblies win over a copy next to the program; an extra assembly wins over one next to it)
        var extra = o.ExtraAssemblies.Select(Path.GetFullPath).ToList();
        var extraNames = extra.Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = o.Assemblies?.Select(Path.GetFullPath) ?? Directory.GetFiles(appDir, "*.dll").OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        var appFiles = candidates.Where(f => !names.Contains(Path.GetFileNameWithoutExtension(f)) && !extraNames.Contains(Path.GetFileNameWithoutExtension(f))
            && !string.Equals(Path.GetFullPath(f), mainPath, StringComparison.OrdinalIgnoreCase) && IsManaged(f)).Concat(extra).ToList();
        ctx.AddAssemblies(appFiles.Concat(frameworkFiles).Append(mainPath));
        ctx.SetCoreLib();
        var main = ctx.Load(Path.GetFileNameWithoutExtension(mainPath));
        var entry = main.EntryPoint;
        // (the project's feature switches: its runtimeconfig.json's configProperties)
        Reach.Features.LoadRuntimeConfig(Path.ChangeExtension(mainPath, ".runtimeconfig.json"));
        if (Lower.WebBindingBackends.Make(o.WebBinding) is not { } webBackend)
            return Failed("IL2W0005", $"no web binding backend '{o.WebBinding}' (there is: {string.Join(", ", Lower.WebBindingBackends.Names)})");
        var c = new IlCompiler(ctx) { Checked = o.Checked, MaxPages = o.MaxPages, WebBackend = webBackend };
        c.KeepMetadata.AddRange(o.KeepMetadata.Distinct());
        c.ProgramModule = main;
        foreach (var f in appFiles) c.ExportModules.Add(ctx.Load(Path.GetFileNameWithoutExtension(f)));
        if (o.StateExports) c.StateExports = true;
        foreach (var p in o.Plugins) c.Plugins.AddRange(Plugins.PluginLoader.Load(p));
        var natives = Path.Combine(o.Framework, "il2wasm.natives.txt");
        if (File.Exists(natives)) c.LoadNatives(natives);
        c.FindNativeLibraries(appFiles.Append(mainPath).Select(Path.GetDirectoryName).Distinct()!);
        if (entry == null && !c.HasExports(null))
            return Failed("IL2W0004", $"{mainPath} has no Main and no assembly of the program has an export ([UnmanagedCallersOnly(EntryPoint = ...)])");
        var bytes = c.Compile(entry);
        // (the payload is a string as the tool conventions write one: its UTF-8 length, then the bytes; without the length
        // Chromium ignores the section and DevTools never finds the map: docs/design/SHIFT-7.md 1.2)
        if (o.SourceMapUrl != null) bytes = WithCustomSection(bytes, "sourceMappingURL", WasmString(o.SourceMapUrl));
        return new CompileResult { Module = bytes, Diagnostics = c.Diagnostics.Distinct().ToList(), SourceMap = c.SourceMap, Files = c.FilesBesideModule().ToList(), GeneratedFiles = c.GeneratedFilesBesideModule().ToList() };
    }

    static CompileResult Failed(string id, string message) => new() { Diagnostics = [new Diagnostic(DiagnosticSeverity.Error, id, message)] };

    static bool IsManaged(string file)
    {
        try
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(file));
            return pe.HasMetadata && pe.GetMetadataReader().IsAssembly;
        }
        catch (BadImageFormatException) { return false; }
    }

    /// <summary>A module with one more custom section at its end.</summary>
    static byte[] WasmString(string s)
    {
        var b = new List<byte>();
        uint v = (uint)Encoding.UTF8.GetByteCount(s);
        do { byte x = (byte)(v & 0x7f); v >>= 7; if (v != 0) x |= 0x80; b.Add(x); } while (v != 0);
        b.AddRange(Encoding.UTF8.GetBytes(s));
        return [.. b];
    }

    static byte[] WithCustomSection(byte[] module, string name, byte[] data)
    {
        var body = new List<byte>();
        Leb(body, (uint)Encoding.UTF8.GetByteCount(name)); body.AddRange(Encoding.UTF8.GetBytes(name)); body.AddRange(data);
        var all = new List<byte>(module) { 0 };
        Leb(all, (uint)body.Count); all.AddRange(body);
        return [.. all];
        static void Leb(List<byte> b, uint v) { do { byte x = (byte)(v & 0x7f); v >>= 7; if (v != 0) x |= 0x80; b.Add(x); } while (v != 0); }
    }
}
