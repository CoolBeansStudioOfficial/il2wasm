using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

/// <summary>The libraries above CoreLib that il2wasm builds from dotnet/runtime's sources instead of taking the browser pack's: the pack's
/// are PlatformNotSupported builds (a project with no platform identifier), and these have a managed implementation (the Unix build) that runs on
/// il2wasm's file system, host and sandbox. Each is evaluated by tools/CoreLibManifest (Upstream/&lt;Library&gt;/manifest.txt, Generated/, and
/// il2wasm's own files beside them), compiled here against the framework directory (the pack's IL and our CoreLib) with the pack's assembly
/// identity (version and public key), and written over the pack's file.</summary>
static class ExtraLibs
{
    /// <summary>Libraries built from source. Each needs Upstream/&lt;Library&gt;/manifest.txt (CoreLibManifest lists them in Libraries.All).</summary>
    public static readonly string[] Libraries = ["System.IO.IsolatedStorage", "System.Net.Requests", "System.Net.WebClient", "System.Net.NetworkInformation", "System.Net.Mail", "System.IO.Compression.Brotli", "System.Net.Http", "System.Net.WebSockets.Client"];

    /// <summary>Builds every library but those in <paramref name="skip"/>, which keep the pack's own assembly (Layout copied it) and lose a pdb an
    /// earlier build left.</summary>
    public static void Run(string outDir, string[] skip)
    {
        foreach (var lib in Libraries)
            if (skip.Contains(lib)) File.Delete(Path.Combine(outDir, lib + ".pdb"));
            else Build1(outDir, lib);
    }

    /// <summary>The library's upstream files, read in one pass after they are fetched into the cache. The cache is shared with other builds, which change its sparse
    /// list (a library's directory can vanish between the fetch and a read), so a read that finds a file missing fetches again and reads again.</summary>
    static Dictionary<string, string> ReadSources(string root, List<string> files)
    {
        for (int attempt = 0; ; attempt++)
        {
            Sources.Ensure(root, files);
            try
            {
                var all = new Dictionary<string, string>(files.Count);
                foreach (var f in files) all[f] = File.ReadAllText(Path.Combine(root, f));
                return all;
            }
            catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException && attempt < 20)
            {
                Console.Error.WriteLine($"corelib: a source file went missing from the shared cache ({e.Message}); fetching again");
                Thread.Sleep(2000);
            }
        }
    }

    static void Build1(string outDir, string lib)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var dir = Path.Combine(Build.UpstreamDir, lib);
        var manifest = File.ReadAllText(Path.Combine(dir, "manifest.txt"));
        var lines = manifest.Split('\n').Select(l => l.Trim(' ', '\r')).ToList();
        var defines = lines.Where(l => l.StartsWith("define ")).Select(l => l[7..]).ToArray();
        var files = lines.Where(l => l.StartsWith("file ")).Select(l => l[5..]).ToList();
        var edits = lines.Where(l => l.StartsWith("edit\t")).Select(l => l.Split('\t')).Where(p => p.Length >= 4)
            .GroupBy(p => p[1]).ToDictionary(g => g.Key, g => g.Select(p => (From: p[2], To: p[3])).ToList());
        // (a clone of its own: the shared one's sparse list is rewritten by other builds, which took these libraries' files out of its working tree between
        // the fetch and the read; IL2WASM_RUNTIME_SOURCES, when set, is the tree to read as it is)
        var root = Environment.GetEnvironmentVariable("IL2WASM_RUNTIME_SOURCES") is { Length: > 0 } fixedRoot ? fixedRoot : Build.SourcesRoot + "-extra";
        var sources = ReadSources(root, files);

        var po = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, preprocessorSymbols: defines);
        var trees = files.AsParallel().AsOrdered().Select(f =>
        {
            var text = sources[f];
            if (edits.TryGetValue(f, out var es))
                foreach (var (from, to) in es)
                {
                    if (!text.Contains(from)) throw new ToolException($"library edit no longer applies: {f}: '{from}'");
                    text = text.Replace(from, to);
                }
            return CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8, SourceHashAlgorithm.Sha256), po, path: "dotnet/runtime/" + f);
        }).ToList();
        // il2wasm's own files of the library (Boundary/) and its generated resource strings (Generated/SR.g.cs, but not the platform-not-supported
        // and unavailable-interop stubs, which stand in for what the build has)
        foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(f);
            if (name is "PlatformNotSupported.g.cs") continue;
            trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8, SourceHashAlgorithm.Sha256), po, path: "il2wasm/upstream/" + lib + "/" + Path.GetRelativePath(dir, f).Replace('\\', '/')));
        }

        // the pack's own assembly: the identity the other stock libraries reference
        var stock = Path.Combine(outDir, lib + ".dll");
        if (!File.Exists(stock)) throw new ToolException($"{lib} is not in the pack ({stock})");
        ImmutableArray<byte> publicKey;
        Version version;
        using (var pe = new PEReader(File.OpenRead(stock)))
        {
            var md = pe.GetMetadataReader();
            var ad = md.GetAssemblyDefinition();
            publicKey = md.GetBlobContent(ad.PublicKey);
            version = ad.Version;
        }
        trees.Add(CSharpSyntaxTree.ParseText(SourceText.From($"[assembly: System.Reflection.AssemblyVersion(\"{version}\")]\n[assembly: System.Reflection.AssemblyTitle(\"{lib}\")]\n", Encoding.UTF8, SourceHashAlgorithm.Sha256), po, path: "il2wasm/generated/AssemblyInfo.g.cs"));

        var refs = Directory.EnumerateFiles(outDir, "*.dll").Where(f => !string.Equals(Path.GetFileNameWithoutExtension(f), lib, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, concurrentBuild: Environment.ProcessorCount > 1,
                nullableContextOptions: NullableContextOptions.Enable, optimizationLevel: OptimizationLevel.Release, deterministic: true, platform: Platform.AnyCpu,
                specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic> { ["CS0436"] = ReportDiagnostic.Suppress, ["CS0626"] = ReportDiagnostic.Suppress, ["CS8826"] = ReportDiagnostic.Suppress })
            .WithCryptoPublicKey(publicKey).WithPublicSign(true);
        var comp = CSharpCompilation.Create(lib, trees, refs, options);
        using var dll = new MemoryStream();
        using var pdb = new MemoryStream();
        var result = comp.Emit(dll, pdb, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb, pdbFilePath: lib + ".pdb",
            pdbChecksumAlgorithm: System.Security.Cryptography.HashAlgorithmName.SHA256));
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (!result.Success)
        {
            foreach (var g in errors.GroupBy(d => d.Id).OrderByDescending(g => g.Count())) Console.Error.WriteLine($"  {g.Key} x{g.Count()}: {g.First()}");
            File.WriteAllLines(Path.Combine(outDir, lib + "-errors.txt"), errors.Select(e => e.ToString()));
            throw new ToolException($"{lib} does not emit: {errors.Count} errors (in {Path.Combine(outDir, lib + "-errors.txt")})");
        }
        File.WriteAllBytes(stock, dll.ToArray());
        File.WriteAllBytes(Path.Combine(outDir, lib + ".pdb"), pdb.ToArray());
        Console.Error.WriteLine($"corelib: {sw.ElapsedMilliseconds,6} ms  {lib} built from source ({files.Count} upstream files)");
    }
}
