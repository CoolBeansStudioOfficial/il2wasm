// The native libraries of the framework directory (docs/PACKAGES.md section 2): C libraries the browser pack's managed
// libraries P/Invoke that il2wasm serves as WebAssembly side modules, built here with Emscripten's clang (EMSDK, default
// C:/tools/emsdk) and il2wasm's small C library (native/libc) by tools/native.mjs:
//   libSystem.IO.Compression.Native.wasm: libbrotli (dotnet/runtime's src/native/external/brotli, MIT), whose entry points
//   System.IO.Compression.Brotli imports (the deflate entry points are C#: Boundary/Natives/CompressionNative.cs).
// Without Emscripten (or the sources, or node) the step is skipped with a warning: the framework keeps the pack's own
// System.IO.Compression.Brotli, whose members throw PlatformNotSupportedException as on the browser.
using System;
using System.Diagnostics;
using System.IO;

static class NativeLibs
{
    const string Wasm = "libSystem.IO.Compression.Native.wasm";

    /// <summary>The libraries built from source (ExtraLibs) that need these native libraries: the pack's own stays when they are not built.</summary>
    public static readonly string[] Dependents = ["System.IO.Compression.Brotli"];

    /// <summary>Builds the native libraries into <paramref name="outDir"/>; false (and no stale library left) when they cannot be built.</summary>
    public static bool Run(string outDir)
    {
        if (Build1(outDir)) return true;
        File.Delete(Path.Combine(outDir, Wasm));
        return false;
    }

    static bool Build1(string outDir)
    {
        var root = Environment.GetEnvironmentVariable("IL2WASM_RUNTIME_SOURCES") is { Length: > 0 } fixedRoot ? fixedRoot : Build.SourcesRoot + "-extra";
        try { Sources.EnsureDir(root, "src/native/external/brotli"); }
        catch (ToolException e) { Console.Error.WriteLine($"warning: libbrotli's sources are not available ({e.Message}): no {Wasm}; Brotli stays PlatformNotSupported"); return false; }
        var psi = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add(Path.Combine(Program.RepoRoot, "tools", "native.mjs"));
        psi.ArgumentList.Add("framework"); psi.ArgumentList.Add(Path.GetFullPath(outDir)); psi.ArgumentList.Add(Path.GetFullPath(root));
        try
        {
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0) { Console.WriteLine(o.Trim()); return true; }
            Console.Error.WriteLine($"warning: the native libraries were not built (tools/native.mjs framework: {(p.ExitCode == 3 ? "no Emscripten clang" : "exit " + p.ExitCode)}): Brotli stays PlatformNotSupported\n{err.Result.Trim()}");
        }
        catch (System.ComponentModel.Win32Exception) { Console.Error.WriteLine("warning: node is not available: the native libraries were not built; Brotli stays PlatformNotSupported"); }
        return false;
    }
}
