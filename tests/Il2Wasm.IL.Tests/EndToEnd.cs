using System.Diagnostics;
using Il2Wasm.IL.Lower;
using Il2Wasm.IL.Types;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Tests;

/// <summary>Small programs (Programs/*.cs) compiled from IL through the existing back end and run under host/run.mjs;
/// their output must equal the same program's under .NET.</summary>
static class EndToEnd
{
    public static string RepoRoot
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "host", "run.mjs"))) return d.FullName;
            throw new Exception("the repository's host/run.mjs is not found above " + AppContext.BaseDirectory);
        }
    }

    /// <summary>Compiles a program (against the stub CoreLib) to a module; its bytes.</summary>
    public static byte[] Compile(string name, string source, List<string>? warnings = null)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program(name, source);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var m = ctx.Load(name);
        var entry = m.EntryPoint ?? throw new Exception(name + " has no entry point");
        var c = new IlCompiler(ctx) { Checked = s_checked };
        c.LiveCounter = ctx.SystemModule.GetType("Il2Wasm.Runtime"u8, "Rt"u8).GetMethods().First(x => x.GetName() == "get_LiveBlocks");
        var bytes = c.Compile(entry);
        warnings?.AddRange(c.Warnings);
        return Dump(name, bytes);
    }

    /// <summary>IL2WASM_IL_CHECKED=1: every program compiled as the checked build (Lower/Checks.cs), as framework mode does.</summary>
    internal static readonly bool s_checked = Environment.GetEnvironmentVariable("IL2WASM_IL_CHECKED") == "1";

    /// <summary>noBlock: the host of a browser page's main thread (host/run.mjs --no-block: the host's event loop drives the
    /// module, Boundary/EventLoop.cs).</summary>
    public static string Run(byte[] wasm, string name, bool live = true, bool noBlock = false)
    {
        var file = Path.Combine(Build.Dir, name + ".wasm");
        File.WriteAllBytes(file, wasm);
        // (UTF-8 both ways: the host writes UTF-8, and a program's text beyond ASCII is compared as the oracle has it)
        var psi = new ProcessStartInfo("node", noBlock ? [Path.Combine(RepoRoot, "host", "run.mjs"), file, "--no-block"] : [Path.Combine(RepoRoot, "host", "run.mjs"), file]) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        if (live) { psi.Environment["IL2WASM_PRINT_LIVE"] = "1"; psi.Environment["IL2WASM_PRINT_LIVE_TYPES"] = "1"; }
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        LastExitCode = null;
        if (!p.WaitForExit(60_000)) { p.Kill(); return "(timed out)"; }
        LastExitCode = p.ExitCode;
        // (an unhandled exception: the host's report, as .NET prints its first line: the oracle's has no stack, Build.Oracle)
        var err = WithoutStack(stderr.Result.Replace("\r\n", "\n"));
        return TakeHeapReport(stdout.Result.Replace("\r\n", "\n") + err);
    }

    /// <summary>The exit code of the last module run (null: it did not end in time).</summary>
    public static int? LastExitCode;

    /// <summary>A process's stderr without the stack of an unhandled exception's report (the lines that start "   at " after the
    /// report's first line): the module's and .NET's frames are not compared.</summary>
    internal static string WithoutStack(string err)
    {
        if (!err.Contains("Unhandled exception. ", StringComparison.Ordinal)) return err;
        var kept = new List<string>();
        bool inReport = false;
        foreach (var line in err.Split('\n'))
        {
            if (line.StartsWith("Unhandled exception. ", StringComparison.Ordinal)) inReport = true;
            else if (inReport && line.StartsWith("   at ", StringComparison.Ordinal)) continue;
            else inReport = false;
            kept.Add(line);
        }
        return string.Join("\n", kept);
    }

    /// <summary>What the heap report's mark pass said of the last module run: the live objects the statics reach and those they do
    /// not (by type), and the threads still running (their stacks and thread statics are no root of the pass).</summary>
    public sealed record ReachReport(int Reachable, int Unreachable, int Threads, List<string> Types);
    public static ReachReport? LastReach;

    /// <summary>IL2WASM_LEAK_CHECK=0: the programs are not compiled with the heap report, and not checked for live objects the statics
    /// do not reach. On otherwise: a program that ends with a live object nothing reaches (and no thread running that could hold
    /// it) has leaked it, whatever its "// live: n" says of the objects it counts.</summary>
    public static readonly bool LeakCheckOn = Environment.GetEnvironmentVariable("IL2WASM_LEAK_CHECK") != "0";

    /// <summary>The "memstats " lines out of a run's output (a module built with the heap report prints them at exit), the mark pass's
    /// result kept in LastReach.</summary>
    static string TakeHeapReport(string output)
    {
        LastReach = null;
        if (!output.Contains("memstats ", StringComparison.Ordinal)) return output;
        var keep = new System.Text.StringBuilder();
        var types = new List<string>();
        ReachReport? r = null;
        foreach (var line in output.Split('\n'))
        {
            if (!line.StartsWith("memstats ", StringComparison.Ordinal)) { keep.Append(line).Append('\n'); continue; }
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^memstats reach: objects reachable from the statics (\d+), not reachable (\d+).*threads still running (\d+)");
            if (m.Success) r = new ReachReport(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), types);
            else if (line.StartsWith("memstats unreachable type ", StringComparison.Ordinal)) types.Add(line["memstats unreachable type ".Length..]);
        }
        LastReach = r;
        return keep.Length > 0 ? keep.ToString(0, keep.Length - 1) : "";
    }

    /// <summary>A program's heap at exit: every live object is reachable from the statics, unless a thread still runs (a thread pool's idle
    /// workers hold objects on their stacks and in their thread statics, which the pass does not follow).</summary>
    public static void LeakCheck(Checks c, string name)
    {
        if (!LeakCheckOn || LastReach is not { } r) return;
        var detail = r.Unreachable == 0 ? "" : $" ({r.Unreachable} are not, with {r.Threads} threads still running: {string.Join(", ", r.Types.GroupBy(t => t).Select(g => g.Key + (g.Count() > 1 ? " x" + g.Count() : "")).Take(6))})";
        c.True($"{name}: every live object is reachable from the statics at exit{detail}", r.Unreachable == 0);
    }

    public static void Run(Checks c)
    {
        c.Section("end to end: programs from IL under host/run.mjs, against .NET");
        var dir = Build.Here("Programs");
        foreach (var file in Directory.GetFiles(dir, "*.cs").OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!c.WantsProgram(name)) continue;
            var src = File.ReadAllText(file);
            string expected, actual;
            try { expected = Build.Oracle(name, src); }
            catch (Exception e) { c.True($"{name}: the oracle ran ({e.Message})", false); continue; }
            // the leak check: what the program's statics (or an exception that escaped) keep, as its "// live: n" says
            int expectLive = src.Split('\n').FirstOrDefault(l => l.StartsWith("// live: ")) is { } ll ? int.Parse(ll[9..].Trim()) : 0;
            int live = -1;
            try
            {
                var wasm = Compile(name, src);
                actual = Run(wasm, name);
                int at = actual.LastIndexOf("live: ", StringComparison.Ordinal);
                if (at >= 0) { live = int.Parse(actual[(at + 6)..].Trim()); actual = actual[..at]; }
                c.Info($"{name}: {wasm.Length} bytes, {live} blocks live at the end");
            }
            catch (Exception e) { actual = "(compile failed) " + e.Message; }
            if (live >= 0) c.Eq($"{name}: blocks live at the end (no leak, nothing freed twice)", live, expectLive);
            if (actual != expected)
            {
                c.True(name, false);
                Console.WriteLine("     expected:\n" + Indent(expected) + "     actual:\n" + Indent(actual));
            }
            else c.True(name, true);
        }
    }

    /// <summary>The framework directory (the IL CoreLib and the stock libraries): IL2WASM_FRAMEWORK, else the repository's
    /// artifacts/framework (node tools/build-corelib.mjs); null when there is none.</summary>
    public static string? FrameworkDir()
    {
        var d = Environment.GetEnvironmentVariable("IL2WASM_FRAMEWORK") ?? Path.Combine(RepoRoot, "artifacts", "framework");
        return File.Exists(Path.Combine(d, "System.Private.CoreLib.dll")) ? d : null;
    }

    /// <summary>A program against the framework (the real CoreLib): its module's bytes.</summary>
    public static byte[] CompileOnFramework(string dir, string name, string source, bool countObjects = false) => CompileOnFramework(dir, name, source, countObjects, out _);

    /// <summary>The same, with the module's types by header id and the program's own module (for the leak check).</summary>
    public static byte[] CompileOnFramework(string dir, string name, string source, bool countObjects, out (IReadOnlyDictionary<int, Internal.TypeSystem.TypeDesc> Types, object? Program, Il2Wasm.IL.Memory.ThreadEscape? Escape) info)
    {
        var refs = Directory.GetFiles(dir, "*.dll");
        var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(dir, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new IlContext();
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var module = ctx.Load(name);
        var entry = module.EntryPoint!;
        var comp = new IlCompiler(ctx) { Checked = s_checked, KeepEscape = true };
        if (countObjects) comp.CountObjects = true;
        // ("// keep-metadata: Name": the project setting that keeps an assembly's or a type's metadata whole)
        foreach (var l in source.Split('\n')) if (l.TrimEnd().StartsWith("// keep-metadata: ", StringComparison.Ordinal)) comp.KeepMetadata.Add(l.TrimEnd()["// keep-metadata: ".Length..]);
        if (File.Exists(Path.Combine(dir, "il2wasm.natives.txt"))) comp.LoadNatives(Path.Combine(dir, "il2wasm.natives.txt"));
        // ("// gc-stress": the build counts each allocation as a collection, as --gc-stress does)
        bool stress = source.Contains("// gc-stress", StringComparison.Ordinal);
        var oldStress = Environment.GetEnvironmentVariable("IL2WASM_GC_STRESS");
        if (stress) Environment.SetEnvironmentVariable("IL2WASM_GC_STRESS", "1");
        byte[] bytes;
        // ("// no-threads": the build has one thread, as IL2WASM_NO_THREADS=1: timers and the pool's work run when it waits)
        // ("// no-block": the same build, run on the host of a page's main thread, whose event loop drives it: RunPrograms)
        bool noThreads = source.Contains("// no-threads", StringComparison.Ordinal) || source.Contains("// no-block", StringComparison.Ordinal);
        bool oldNoThreads = IlCompiler.NoThreads;
        if (noThreads) IlCompiler.NoThreads = true;
        // (the leak check: the module prints the heap report at exit, whose mark pass says which live objects the statics reach)
        bool oldMemStats = Il2Wasm.IL.Ir.Constants.MemStats;
        if (LeakCheckOn) Il2Wasm.IL.Ir.Constants.MemStats = true;
        try { bytes = Dump("fw." + name, comp.Compile(entry)); }
        finally { if (stress) Environment.SetEnvironmentVariable("IL2WASM_GC_STRESS", oldStress); IlCompiler.NoThreads = oldNoThreads; Il2Wasm.IL.Ir.Constants.MemStats = oldMemStats; }
        if (Environment.GetEnvironmentVariable("IL2WASM_TEST_WARNINGS") == "1") foreach (var w in comp.Warnings.Distinct()) Console.WriteLine("   W: " + w);
        info = (comp.FinalTypes, module, comp.FinalEscape);
        comp.CopyNativeLibraries(Build.Dir); // (a framework library's native side module, beside the module the host runs: libSystem.IO.Compression.Native's Brotli)
        return bytes;
    }

    /// <summary>IL2WASM_IL_TESTS_DUMP=dir: every module the tests compile is also written there by name (to compare two
    /// compilers' output byte for byte).</summary>
    public static byte[] Dump(string name, byte[] wasm)
    {
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_TESTS_DUMP") is { Length: > 0 } d) { Directory.CreateDirectory(d); File.WriteAllBytes(Path.Combine(d, name + ".wasm"), wasm); }
        return wasm;
    }

    /// <summary>The programs of FrameworkPrograms/*.cs (the IL features the NetWasm suite's failures came down to, each
    /// its smallest repro), compiled against the real CoreLib and run under host/run.mjs; .NET is the oracle.</summary>
    public static void RunFramework(Checks c) =>
        RunPrograms(c, "FrameworkPrograms", "end to end on the IL CoreLib: FrameworkPrograms against .NET", all: false);

    /// <summary>The old suite's cycle tests (CyclePrograms/*.cs, docs/MEMORY-IR.md section 5), run like FrameworkPrograms. Only
    /// with the filter "cycles", so the default run is unchanged. "// live: n" counts the objects of the program's own
    /// types left at exit (the owner's ruling of 2026-11-28, MEMORY-IR's S1 bar: types defined in the test program, not
    /// the library's, whose statics differ from .NET's by design): 0, but for what the program's statics hold; and the
    /// output must equal .NET's.</summary>
    public static void RunCycles(Checks c) =>
        RunPrograms(c, "CyclePrograms", "cycle groups: CyclePrograms (the old suite's cycle tests) against .NET", all: true, programTypes: true);

    /// <summary>The old suite's thread tests (ThreadPrograms/*.cs, docs/MEMORY-IR.md section 6), run like FrameworkPrograms, by
    /// the filter "threads" (all) or a program's name.</summary>
    public static void RunThreads(Checks c, string only) =>
        RunPrograms(c, "ThreadPrograms", "threads: ThreadPrograms (the old suite's thread tests) against .NET", all: only.Length == 0, only, programTypes: true);

    static void RunPrograms(Checks c, string dirName, string section, bool all, string only = "", bool programTypes = false)
    {
        c.Section(section);
        var fw = FrameworkDir();
        if (fw == null) { c.Info("no framework (node tools/build-corelib.mjs, or IL2WASM_FRAMEWORK): skipped"); return; }
        foreach (var file in Directory.GetFiles(Build.Here(dirName), "*.cs").OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!all && !c.WantsProgram(name)) continue;
            if (only.Length > 0 && !name.StartsWith(only)) continue;
            if (all && !Checks.InShard(name)) continue;
            if (all && Environment.GetEnvironmentVariable("IL2WASM_ONLY") is { Length: > 0 } onlyEnv && !onlyEnv.Split(',').Any(o => name.StartsWith(o))) continue;
            var src = File.ReadAllText(file);
            // (a program that reads IL2WASM_TEST_SERVER talks to tools/net-test-server.mjs: started for it, once)
            if (src.Contains("IL2WASM_TEST_SERVER", StringComparison.Ordinal)) NetTestServer.Ensure();
            // ("// plan: only": a program whose output depends on the memory model's plan; the naive plan
            // (IL2WASM_MEM_NAIVE=1) is the baseline that leaks there. "// live: n": with the plan, the objects live at exit, counted)
            var lines = src.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (lines.Contains("// plan: only") && !Il2Wasm.IL.Memory.Pipeline.Planned) { c.Info($"{name}: naive mode (IL2WASM_MEM_NAIVE=1): skipped"); continue; }
            int expectLive = lines.FirstOrDefault(l => l.StartsWith("// live: ")) is { } ll ? int.Parse(ll[9..].Trim()) : -1;
            string expected, actual;
            // ("// expect: text": the output is this (\n and \uXXXX as a regular expression has them), where .NET's own is not
            // the oracle's to give: Console.Error as a stream of its own, Console.OutputEncoding)
            // ("// oracle: process": .NET runs the program as a process of its own, Build.OracleProcess, and the module's exit
            // code must be .NET's as well)
            bool byProcess = lines.Contains("// oracle: process");
            int expectedExit = 0;
            try
            {
                if (lines.Where(l => l.StartsWith("// expect: ")).ToList() is { Count: > 0 } ex) expected = string.Concat(ex.Select(l => System.Text.RegularExpressions.Regex.Unescape(l[11..])));
                else if (byProcess) (expected, expectedExit) = Build.OracleProcess(name, src);
                else expected = Build.Oracle(name, src);
            }
            catch (Exception e) { c.True($"{name}: the oracle ran ({e.Message})", false); continue; }
            int live = -1;
            try
            {
                Il2Wasm.IL.Lower.ConsoleIdiom.Reset();
                var wasm = CompileOnFramework(fw, name, src, expectLive >= 0, out var info);
                // ("// idiom: on|off": the console idiom (Lower/ConsoleIdiom.cs) is applied, or not, to this program)
                if (!Il2Wasm.IL.Lower.ConsoleIdiom.Off && lines.FirstOrDefault(l => l.StartsWith("// idiom: ")) is { } il && il[10..].Trim().Split(' ')[0] is var want and ("on" or "off"))
                    c.Eq($"{name}: the console idiom is {want}", Il2Wasm.IL.Lower.ConsoleIdiom.Applied ? "on" : "off", want);
                actual = Run(wasm, name, noBlock: lines.Contains("// no-block"));
                if (byProcess) c.Eq($"{name}: the exit code is .NET's", LastExitCode, expectedExit);
                LeakCheck(c, name);
                // ("// escape: shared A, B" and "// escape: local C, D": the thread escape analysis's answer for the program's own
                // classes, by name: shared types may be reached by two threads, local ones by no more than one)
                foreach (var el in lines.Where(l => l.StartsWith("// escape: ")))
                {
                    var words = el[11..].Split(' ', 2);
                    foreach (var tn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == tn && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                        bool may = t != null && info.Escape != null && info.Escape.MayShare(null, t);
                        c.True($"{name}: {tn} is {words[0]} to threads (the analysis says {(may ? "shared" : "local")})", t != null && info.Escape != null && may == (words[0] == "shared"));
                    }
                }
                // ("// thread-class: sendable Job, Result" (or local, shared): the class of the program's class by its allocation sites, the
                // join over them (docs/design/SHIFT-3.md 2.1: Sendable objects move between threads only through a proven handoff slot);
                // IL2WASM_NO_HANDOFF=1 or IL2WASM_NO_SITE_TOKENS=1: sendable reads as shared)
                foreach (var cl in lines.Where(l => l.StartsWith("// thread-class: ")))
                {
                    var words = cl[17..].Split(' ', 2);
                    // (and while the escape is built after lowering took bodies, HandoffBlind: until shift 2's ProgramSolution.Freeze builds it first)
                    bool noHandoff = Environment.GetEnvironmentVariable("IL2WASM_NO_HANDOFF") == "1" || Environment.GetEnvironmentVariable("IL2WASM_NO_SITE_TOKENS") == "1"
                        || info.Escape is { HandoffBlind: true };
                    if (info.Escape is { HandoffBlind: true } && words[0] == "sendable") c.Info($"{name}: the handoff proof is blind (the escape was built after lowering took bodies): sendable reads as shared");
                    var wantClass = words[0] == "sendable" && noHandoff ? "shared" : words[0];
                    foreach (var tn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == tn && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                        var said = t != null && info.Escape != null ? info.Escape.ClassReport(t).ToString().ToLowerInvariant() : "?";
                        c.True($"{name}: {tn} is {wantClass} (the analysis says {said})", said == wantClass);
                    }
                }
                // ("// monitor-local: no Box, Gate" (or yes): whether a lock on an object of the class may take the thread's own table
                // (IThreadFacts.MonitorLocal's whole-program condition, Lower/MonitorElision.cs); "no" pins the soundness side)
                foreach (var ml in lines.Where(l => l.StartsWith("// monitor-local: ")))
                {
                    var words = ml[18..].Split(' ', 2);
                    foreach (var tn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == tn && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                        bool said = t != null && info.Escape != null && info.Escape.MonitorLocalReport(t);
                        c.True($"{name}: a lock on {tn} is {(words[0] == "yes" ? "" : "not ")}elided (the analysis says {(said ? "yes" : "no")})", t != null && info.Escape != null && said == (words[0] == "yes"));
                    }
                }
                // ("// groups: local Node" / "// groups: shared Node": the arenas of the class's cycle component are made of objects no two
                // threads reach (Rt.GroupLocalType, no group lock for them), or not; IL2WASM_NO_LOCAL_GROUPS=1: shared)
                foreach (var gl in lines.Where(l => l.StartsWith("// groups: ")))
                {
                    var words = gl[11..].Split(' ', 2);
                    var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == words[1].Trim() && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                    bool wantLocal = words[0] == "local" && Environment.GetEnvironmentVariable("IL2WASM_NO_LOCAL_GROUPS") != "1";
                    bool? said = t != null && info.Escape != null ? info.Escape.GroupLocal(t) : null;
                    c.True($"{name}: the group of {words[1].Trim()} is {(wantLocal ? "local" : "shared")} to threads (lowering says {(said == true ? "local" : "shared")})", t != null && (said == true) == wantLocal);
                }
                // ("// tokens: Counter 1/3": the allocation-site tokens of the program's class that may be shared, and how many it has,
                // by the site-token solve: the sites of a type are told apart, MEMORY-IR.md 6.3; IL2WASM_NO_SITE_TOKENS=1: all of them)
                foreach (var tl in lines.Where(l => l.StartsWith("// tokens: ")))
                {
                    var words = tl[11..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == words[0] && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                    var (sh, tot) = t != null && info.Escape != null ? info.Escape.TokenReport(t) : (-1, -1);
                    bool off = Environment.GetEnvironmentVariable("IL2WASM_NO_SITE_TOKENS") == "1";
                    c.True($"{name}: {words[0]} has {(off ? "all" : words[1])} of its allocation sites shared (the analysis says {sh}/{tot})", t != null && (off ? sh == tot : $"{sh}/{tot}" == words[1]));
                }
                int lt = actual.LastIndexOf("live-types: ", StringComparison.Ordinal);
                int at = actual.LastIndexOf("live: ", StringComparison.Ordinal);
                if (lt >= 0 && programTypes)
                {
                    // (the objects of the program's own types: a type whose definition is in the program's module)
                    int end = actual.IndexOf('\n', lt);
                    var list = actual[(lt + 12)..(end < 0 ? actual.Length : end)].Trim();
                    live = 0;
                    var left = new List<string>();
                    foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = part.Split(':');
                        if (!info.Types.TryGetValue(int.Parse(kv[0]), out var t)) continue;
                        if (t.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program))
                        { live += int.Parse(kv[1]); left.Add(t + " " + kv[1]); }
                    }
                    if (left.Count > 0) c.Info($"{name}: left at the end: {string.Join(", ", left)}");
                    actual = actual[..lt];
                }
                else if (at >= 0) { if (expectLive >= 0) live = int.Parse(actual[(at + 6)..].Trim()); actual = actual[..(lt >= 0 ? lt : at)]; }
                c.Info($"{name}: {wasm.Length} bytes" + (live >= 0 ? $", {live} objects live at the end" : ""));
            }
            catch (Exception e) { actual = "(compile failed) " + e.Message + (Environment.GetEnvironmentVariable("IL2WASM_TRACE") != null ? e.StackTrace : ""); }
            if (expectLive >= 0) c.Eq(programTypes ? $"{name}: objects of the program's types live at the end (no leak)" : $"{name}: objects live at the end (no leak)", live, expectLive);
            if (actual != expected)
            {
                c.True(name, false);
                Console.WriteLine("     expected:\n" + Indent(expected) + "     actual:\n" + Indent(actual));
            }
            else c.True(name, true);
        }
    }

    internal static string Indent(string s) => string.Join("", s.Split('\n').Take(int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_TEST_LINES"), out int tl) ? tl : 40).Select(l => "       | " + l + "\n"));
}

/// <summary>tools/net-test-server.mjs, the local HTTP and WebSocket server of the network programs (f240...): started once, on the
/// first program that names IL2WASM_TEST_SERVER, its address put in this process's environment (the oracle runs here, and the
/// module's host inherits it); it ends with this process (its stdin closes).</summary>
static class NetTestServer
{
    static Process? s_server;

    public static void Ensure()
    {
        if (s_server != null) return;
        var psi = new ProcessStartInfo("node", [Path.Combine(EndToEnd.RepoRoot, "tools", "net-test-server.mjs")]) { RedirectStandardOutput = true, RedirectStandardInput = true };
        s_server = Process.Start(psi)!;
        var line = s_server.StandardOutput.ReadLine() ?? throw new Exception("tools/net-test-server.mjs did not start");
        Environment.SetEnvironmentVariable("IL2WASM_TEST_SERVER", "http://127.0.0.1:" + line["listening ".Length..].Trim());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { s_server.Kill(); } catch { } };
    }
}
