#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL
{
    public enum DiagnosticSeverity { Info, Warning, Error }

    /// <summary>A compiler diagnostic (SPEC 6.4), reported as MSBuild and Roslyn report theirs: severity, a stable id, the
    /// message, and the source position (from the PDB) or the assembly and member.</summary>
    public sealed record Diagnostic(DiagnosticSeverity Severity, string Id, string Message)
    {
        public string? File { get; init; }
        public int Line { get; init; }
        public int Column { get; init; }
        public string? Assembly { get; init; }
        public string? Member { get; init; }

        /// <summary>MSBuild's canonical form: "origin: severity id: message".</summary>
        public override string ToString()
        {
            var origin = File != null ? $"{File}({Line},{Math.Max(Column, 1)})" : Assembly ?? "il2wasm";
            var sev = Severity switch { DiagnosticSeverity.Error => "error", DiagnosticSeverity.Warning => "warning", _ => "info" };
            return $"{origin}: {sev} {Id}: {Message}" + (Member != null && File == null ? $" [{Member}]" : "");
        }
    }

    /// <summary>The ids il2wasm reports (stable: a project may suppress one by id).</summary>
    public static class DiagnosticIds
    {
        // build set-up
        public const string KeepMetadataUnknown = "IL2W0001";
        public const string ReservedSection = "IL2W0002";
        // native libraries and P/Invoke (SPEC 8)
        public const string LibraryWithoutWasm = "IL2W1001";
        public const string LibraryUnresolvedImports = "IL2W1002";
        public const string EntryPointMissing = "IL2W1003";
        public const string EntryPointSignature = "IL2W1004";
        public const string MarshallingUnsupported = "IL2W1005";
        public const string WebBindingUnsupported = "IL2W1006";
        // reflection and metadata (SPEC 6.6)
        public const string ReflectionUnfollowed = "IL2W2001";
        public const string AttributeNotKept = "IL2W2002";
        // code the module cannot run (SPEC 9)
        public const string NeedsCapability = "IL2W3001";
        public const string NoBody = "IL2W3002";
        public const string NotCompiled = "IL2W3003";
        public const string MissingIntrinsic = "IL2W3004";
        public const string RoundsBound = "IL2W3005";
        // threads (SPEC 4.5)
        public const string MainThreadBlockingWait = "IL2W4001";
        // plugins (SPEC 11.1): a plugin's own ids are kept as it gives them
    }
}

namespace Il2Wasm.IL.Lower
{
    public sealed partial class IlCompiler
    {
        /// <summary>Everything the compile reports, in the order found (rounds may repeat one: Distinct).</summary>
        public readonly List<Diagnostic> Diagnostics = [];

        /// <summary>The warnings in their text form.</summary>
        public IEnumerable<string> Warnings => Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning).Select(d => d.ToString());

        /// <summary>The source position of the operation being lowered (FunctionLowering), or -1.</summary>
        internal int LoweringPos = -1;

        internal void Report(DiagnosticSeverity severity, string id, string message, MethodDesc? at = null, int ilOffset = 0)
            => Diagnostics.Add(Locate(new Diagnostic(severity, id, message), at, ilOffset));

        internal void Warn(string id, string message, MethodDesc? at = null, int ilOffset = 0) => Report(DiagnosticSeverity.Warning, id, message, at, ilOffset);

        /// <summary>A diagnostic placed at a method's source line (an IL offset of it, from the PDB) when the method is
        /// the program's own, else at its assembly and member.</summary>
        Diagnostic Locate(Diagnostic d, MethodDesc? at, int ilOffset)
        {
            if (at == null) return d;
            d = d with { Member = at.ToString() };
            if (at.GetTypicalMethodDefinition() is EcmaMethod em)
            {
                d = d with { Assembly = em.Module.Assembly.GetName().Name };
                int pos = PositionOf(at.GetTypicalMethodDefinition(), ilOffset);
                // (a method with no lines of its own, a P/Invoke: the program's line being lowered, the call that asked for it)
                if (pos < 0) pos = LoweringPos;
                if (pos >= 0 && pos < _positions.Count) d = d with { File = _files[_positions[pos].File], Line = _positions[pos].Line };
            }
            return d;
        }

        /// <summary>The NuGet package an assembly came from, by its path (…/packages/&lt;id&gt;/&lt;version&gt;/…), or
        /// null for the project's own and the framework's.</summary>
        internal string? PackageOf(EcmaModule m)
        {
            if (_ctx is not Types.IlContext ic || ic.PathOf(m.Assembly.GetName().Name!) is not { } path) return null;
            // (NuGet's global packages folder: $NUGET_PACKAGES, else ~/.nuget/packages; a package's files are under
            // <id>/<version>/)
            var full = Path.GetFullPath(path).Replace('\\', '/');
            var roots = new List<string>();
            if (Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } np) roots.Add(Path.GetFullPath(np).Replace('\\', '/').TrimEnd('/') + "/");
            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages").Replace('\\', '/') + "/");
            foreach (var root in roots)
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full[root.Length..].Split('/') is { Length: >= 3 } rest) return $"{rest[0]} {rest[1]}";
            int at = full.IndexOf("/.nuget/packages/", StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && full[(at + 17)..].Split('/') is { Length: >= 3 } r2) return $"{r2[0]} {r2[1]}";
            return null;
        }
    }
}

namespace Il2Wasm.IL.Lower
{
    public sealed partial class IlCompiler
    {
        static readonly HashSet<string> s_blockingWaits = new(StringComparer.Ordinal)
        {
            "System.Threading.Tasks.Task.Wait", "System.Threading.Tasks.Task.WaitAll", "System.Threading.Tasks.Task.WaitAny",
            "System.Threading.Tasks.Task`1.get_Result", "System.Runtime.CompilerServices.TaskAwaiter.GetResult",
            "System.Runtime.CompilerServices.TaskAwaiter`1.GetResult", "System.Runtime.CompilerServices.ValueTaskAwaiter`1.GetResult",
            "System.Threading.Thread.Join", "System.Threading.Thread.Sleep", "System.Threading.Monitor.Wait",
            "System.Threading.WaitHandle.WaitOne", "System.Threading.WaitHandle.WaitAll", "System.Threading.WaitHandle.WaitAny",
            "System.Threading.SemaphoreSlim.Wait", "System.Threading.ManualResetEventSlim.Wait", "System.Threading.CountdownEvent.Wait",
            "System.Threading.Barrier.SignalAndWait",
        };

        /// <summary>SPEC 4.5: a blocking wait the compiler can see on the main thread is allowed and reported as a notice
        /// (the browser's main thread never blocks: Boundary/EventLoop.cs). Seen: a call to one of .NET's blocking waits
        /// from the program's own code outside compiler-made methods (lambdas, async and iterator bodies, which run where
        /// they are scheduled).</summary>
        internal void NoteBlockingWait(MethodDesc caller, MethodDesc callee, int ilOffset)
        {
            if (callee.OwningType is not MetadataType t || !s_blockingWaits.Contains($"{t.GetNamespace()}.{t.GetName()}.{callee.GetName()}")) return;
            if (!IsProgramMethod(caller) || caller.GetName().Contains('<') && caller.GetName() != "<Main>$") return; // (top-level statements' Main is <Main>$)
            for (var o = caller.OwningType as MetadataType; o != null; o = o.ContainingType)
                if (o.GetName().Contains('<')) return;
            Report(DiagnosticSeverity.Info, DiagnosticIds.MainThreadBlockingWait,
                $"{t.GetName()}.{callee.GetName()} blocks; a browser page's main thread may not block: there a module with one thread throws PlatformNotSupportedException for it or holds the page for its time, as .NET's single-threaded browser build (host/README.md), and one with threads spins until the wait ends", caller, ilOffset);
        }
    }
}
