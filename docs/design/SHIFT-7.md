# Shift 7: il2wasm as a product

Design lead: `design-lead-7`. Branch `work/shift-7`, based on `work/web-bindings` (b67e341c) because the loader builds
on its hosts. Thread `shift-7`. Tests 850–899. The brief is docs/PRODUCT.md.

**APPROVED** by the lead (coord/shift-7/20261205-222648-lead.md), with five points, all folded in below:

1. Nothing may add bytes to a module that does not need them, so export signatures go in a sidecar file, not a
   section (2.5).
2. The sourceMappingURL fix lands before the pieces, with a test: 6c7ada0d plus `tools/sourcemap-section-check.mjs`.
3. `product.yml` runs on main and `workflow_dispatch` only; `release.yml` only on tags.
4. Packages go to GitHub Releases until the owner answers on nuget.org; the switch is one workflow change.
5. R1 is decided: shift 3's `IL2WASM_UNSHARED_MEMORY`.

**Goal.** il2wasm "just works" for an ordinary .NET developer. **Acceptance:** on a fresh Windows, Linux and macOS
machine with only the .NET SDK and Node:

- `dotnet new il2wasm-browser && dotnet run` shows a page within five minutes;
- `dotnet publish` gives a static folder that runs from GitHub Pages.

**Out of scope:** the web framework and its template, which come later on top of this shift's loader and publish.
Also out of scope: compile speed (shift 1) and module size (shift 6). This shift measures them, and its dev loop uses
whatever they deliver.

## 1. The problem, measured

The fresh-machine path was walked in a Linux cloud container (4 cores, 15 GB) on 2026-12-05 with main d0b2097d plus
work/web-bindings. The container had no .NET and Node 22.23 (not 24). Every number below comes from that run. The
commands are in 1.3.

### 1.1 Failures, in the order a new user hits them

| # | Step | What happened | Root cause |
|---|---|---|---|
| F1 | Install il2wasm | There is nothing to install: no NuGet package, tool or template. The user must clone the repository. | No pack step exists. |
| F2 | `dotnet build il2wasm.sln` with the SDK that `dotnet-install.sh --channel 11.0 --quality preview` gives (11.0.100-rc.3.26522.148) | `A compatible .NET SDK was not found` | `global.json` pins `11.0.100` with `latestFeature`, which never matches a prerelease. CI deletes the file to cope (`.github/actions/setup/action.yml`). |
| F3 | `node tools/build-corelib.mjs` | Worked: 55 s wall, 2 min 21 s CPU. It downloads dotnet/runtime's sources into a 57 MB cache plus the Mono browser-wasm runtime pack from NuGet, and writes a 27 MB `artifacts/framework` of 190 files. | The framework is built on the user's machine. A user should never run this. |
| F4 | A new console project, `<Import Project="…/build/Il2Wasm.targets"/>`, `dotnet publish -p:Il2WasmPublish=true` | Worked: 16 s. The targets file is imported by absolute path and hooks only `Publish`, so `dotnet build` and `dotnet run` never compile. The publish folder also holds the native apphost `Hello`, `Hello.dll`, `.pdb`, `.deps.json` and `.runtimeconfig.json`, none of which a page uses. | The targets were written for the repository's samples, not for users. |
| F5 | Run it in a page | Not possible. `host/web/run-module.mjs` needs COOP/COEP and a worker pool. There is no `index.html` and no publish folder. Package host imports and native libraries load only in `run.mjs` and `run-page.mjs`. | No public loader. Three internal hosts each have their own API (`run.mjs` argv, `runModule`, `runOnPage`). |
| F6 | Call `[UnmanagedCallersOnly(EntryPoint="add")] int Add(int a, int b)` | `node host/run.mjs Hello.wasm add` calls it with no arguments and prints nothing. There is no embedding API. | The loader does not exist. Exports carry no signature a loader or a `.d.ts` could read. |
| F7 | Breakpoints in Chromium | None. Details in 1.2. | A malformed custom section, plus no host that serves the sources. |
| F8 | Edit, then rebuild | Each hello compile takes 14.4–14.9 s (`il2wasm Hello.dll`, warm disk, twice). A no-op `dotnet build` takes 0.56 s. | Every compile reprocesses the framework (shift 1). |
| F9 | Size | hello is 216,822 B raw, 98,058 gzip -9, 84,756 brotli -q11 (without the source map). | Shift 6. Recorded here for the publish report. |
| F10 | `dotnet run`, `dotnet watch` | Nothing runs. | No `RunCommand`, no dev server. |
| F11 | CI | Windows only. | `work/linux-ci` is waiting to merge; macOS has no job. |
| F12 | Docs | README sends users to STATUS.md, which is a contributor handoff. | No user docs exist. |

What already works and stays: one module; .NET-format stack traces with file and line (`Unhandled exception.
System.InvalidOperationException: boom / at App.Throw() in …/Program.cs:line 4`); Node runs hello in 0.1 s; the
compiler runs unchanged on Linux.

### 1.2 Debugging: a measured near miss

Probe: hello with a throwing method, published with `-p:Il2WasmSourceMapUrl=Hello.wasm.map`, served with COOP/COEP,
loaded in Playwright's Chromium, and driven through CDP (`Debugger.*`).

1. With `WebAssembly.compile(bytes)` the script is `wasm://wasm/<hash>`, so DevTools cannot resolve a relative map.
   With `compileStreaming(fetch(url))` the script URL is `http://…/Hello.wasm`, but `sourceMapURL` is still empty.
2. The cause: `Il2WasmCompiler.WithCustomSection` writes the `sourceMappingURL` payload as raw bytes. The tool
   conventions require a length-prefixed string. After patching the bytes (`\x0e` before `Hello.wasm.map`, section size
   +1), Chromium reports `sourceMapURL=Hello.wasm.map` and `debugSymbols: [{type: SourceMap}]`.
3. A breakpoint at the offset the map gives for `Program.cs` line 4 (76494) pauses in `$App.Throw()`, with scopes
   `wasm-expression-stack, local, module`. So the line table is right and the name section is present.
4. The map's `sources` are absolute paths on the build machine, with no `sourcesContent`. DevTools could not show the
   file even with a valid section.
5. The map has one entry per source line (three lines, three entries). That is enough for line breakpoints and
   step-over, but not for column stepping. Locals appear only as wasm locals (`$var0`…).

So breakpoints in C# need four things: (a) the one-line section fix; (b) the loader compiles with `compileStreaming`;
(c) the dev server serves the map's sources; (d) Debug builds always write the URL. Showing C# variables needs DWARF
(4.4, phase 2).

### 1.3 Commands

```bash
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --quality preview   # 8 s; gives rc.3
dotnet build il2wasm.sln -c Release          # F2 with global.json; 23 s without it
node tools/build-corelib.mjs                 # 55 s, 27 MB
dotnet new console && <import targets> && dotnet publish -p:Il2WasmPublish=true   # 16 s
dotnet il2wasm.dll bin/Release/net11.0/Hello.dll -o h.wasm --framework artifacts/framework   # 14.4 s, 14.9 s
node host/run.mjs Hello.wasm add             # F6
# debugging probe: scratch page + Playwright CDP (setBreakpoint at a source-mapped offset), see 1.2
```

NuGet has `Microsoft.NETCore.App.Ref` 11.0.0 GA. `dotnet-install.sh --channel 11.0` without `--quality preview` gives
the released SDK, which today's `global.json` accepts. F2 hits contributors and CI only, never users of the package.

## 2. The design

The user-facing shape, mirroring .NET's own `wasmbrowser` and wasm-pack:

```
dotnet new install IL2Wasm.Templates
dotnet new il2wasm-browser -o MyApp && cd MyApp
dotnet run          # builds, compiles to wasm, serves http://localhost:5280, reloads on rebuild
dotnet watch        # rebuild + reload on every save
dotnet publish      # bin/Release/net11.0/publish/wwwroot: a static site (GitHub Pages, Netlify, nginx, IIS, Azure SWA)
```

A project becomes an il2wasm project through one package reference. No workload, no SDK pin, no source build.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Il2WasmTarget>browser</Il2WasmTarget>     <!-- browser | node | wasi | npm -->
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="IL2Wasm" Version="0.1.0-preview.1" />
  </ItemGroup>
</Project>
```

### 2.1 Distribution (piece A)

- **`IL2Wasm`**, the NuGet package. It holds:
  - `tools/net11.0/any/`: the compiler, framework-dependent. It runs on the SDK's own .NET 11 runtime, and
    `RollForward=Major` lets it run on a later one;
  - `build/Il2Wasm.props` and `build/Il2Wasm.targets` (2.6);
  - `host/`: the loader, the dev server and the publish tool (pieces B and C);
  - `analyzers/`: none yet. The IDE analyzers are a later item.
- **`IL2Wasm.Framework`**: the prebuilt framework (27 MB raw; about 9 MB as a nupkg, to be measured). It is versioned
  exactly with `IL2Wasm`, because the Upstream boundary is ABI.
  - **How it arrives:** `IL2Wasm` depends on it as an ordinary package dependency with an exact version
    (`[$(Il2WasmVersion)]`). Its only content is `framework/`, which is not a NuGet asset folder, so restore puts it in
    the NuGet cache once per machine and nothing reaches the compile references or the output.
  - **Measured by the design lead's spike** (two nupkgs, a local feed, a clean `NUGET_PACKAGES`): the dependency route
    works, and the targets find
    `$([MSBuild]::EnsureTrailingSlash('$(NuGetPackageRoot)'))il2wasm.framework/$(Il2WasmVersion)/framework/`.
  - `NuGetPackageRoot` has no trailing slash when `NUGET_PACKAGES` is set, so the slash must be ensured.
  - **`PackageDownload` does not work here:** an item in the package's own `build/*.props` is never restored, even on
    a second restore, because NuGet evaluates restore with package imports excluded. It would work only written into
    the user's project file, which is not acceptable.
  - **Test hygiene:** reused MSBuild nodes cache an imported targets file by path. pack-check therefore runs
    `dotnet build-server shutdown` (or `-nodeReuse:false`) between packs of the same version, or stale targets
    produce false failures (seen in the spike).
- **Framework stamp:** the pack step writes `framework/il2wasm.framework.json` as
  `{ "version", "abi", "upstream": <sha256 of the Upstream manifests> }`. The compiler compares it with its own and
  fails with **IL2W1007** ("framework <v> does not match compiler <v>") instead of miscompiling. A directory without a
  stamp (a contributor's `artifacts/framework`) is accepted, as today.
- **Built once, in CI, on Linux.** work/linux-ci makes the framework the same bytes on Linux and Windows.
  `tools/pack.mjs` runs `dotnet pack` over the package projects and lays out the framework from `artifacts/framework`.
  `tools/build-corelib.mjs` is shift 1's file and is not edited.
- **`IL2Wasm.Templates`**, a template pack with:
  - `il2wasm-browser`: `wwwroot/index.html`; `Program.cs` whose `Main` writes to `Console`, which goes to the devtools
    console and to a `<pre>` on the page; one export `[UnmanagedCallersOnly(EntryPoint="add")]` called from the page
    script; one import from `wwwroot/app.imports.mjs` through `[WasmImportLinkage]`; `.vscode/launch.json` for
    Chromium. No DOM layer;
  - `il2wasm-console`: a Node app;
  - `il2wasm-library`: npm output with exports and a `.d.ts`.

  A `plugin` template waits until the WASI and component-model work settles what a plugin is.
- **Versions:** `0.1.0-preview.N`. The source of truth is `src/Il2Wasm.Sdk/Version.props`, which every package
  project imports. The template's `PackageReference` version is replaced at pack time.
- **SDK roll-forward:** the repository's `global.json` becomes
  `{ "sdk": { "version": "11.0.100-rc.1", "rollForward": "latestMajor", "allowPrerelease": true } }`. Templates
  write no `global.json`, so a user's project builds with any SDK ≥ 11. A .NET 10 SDK user gets
  `NETSDK1045 (net11.0)`, a clear message. Multi-targeting the compiler to net10.0 is a later decision (risk R5).
- **Package ids** use the casing `IL2Wasm` (the owner's DECISION, coord/shift-7/20261205-224456-lead.md: .NET's rule for
  two-letter acronyms; the first upload's casing is what users see). Namespaces, assembly names, project folders
  (`src/Il2Wasm.Sdk/`) and the repository keep `Il2Wasm`. The NuGet cache path is lowercase either way
  (`il2wasm.framework/<v>/`).
- **Where packages go:** nuget.org, as `IL2Wasm`, `IL2Wasm.Framework` and `IL2Wasm.Templates` (the owner's DECISION,
  through `release.yml` with Trusted Publishing; 2.8). Until the owner's nuget.org policy exists, `release.yml` attaches the nupkgs to a GitHub Release, and
  the docs also give `dotnet new install <path>` with a `nuget.config` naming a local source.

### 2.2 The loader: `il2wasm.mjs` (piece B)

One ES module for a page, a worker and Node. It is the only public JavaScript API. The three internal hosts (`run.mjs`,
`run-module.mjs`, `run-page.mjs`) stay as test hosts and stop growing. B rebases them onto the loader's core after
the shift lands, not before (risk R3).

```ts
// host/il2wasm.d.ts (hand-written, shipped beside il2wasm.mjs)
export interface LoadOptions {
  args?: string[];                         // after the program name
  env?: Record<string, string>;
  /** Host import modules: extra ones, or replacements for a package's `<module>.imports.mjs`. */
  imports?: Record<string, Record<string, Function> | ((ctx: ImportContext) => Record<string, Function>)>;
  /** Logical file name (as the module's il2wasm.natives / il2wasm.hostimports sections name it) -> URL. The publish
   *  manifest fills this; by default files are resolved beside the module. */
  files?: Record<string, string>;
  /** Default: console.log / console.error in a page (the devtools console), stdout/stderr in Node. */
  onOutput?: (text: string, isError: boolean) => void;
  threads?: { pool?: number; processors?: number };   // only for a module with shared memory
  baseUrl?: string | URL;
}
export interface ImportContext { memory: WebAssembly.Memory; exports: () => WebAssembly.Exports; }
export interface Il2WasmApp {
  /** Typed wrappers of the [UnmanagedCallersOnly] exports, from the module's <App>.exports.json sidecar (2.5):
   *  int/uint/short/byte/char/float/double -> number, long/ulong/nint-as-i64 -> bigint, bool -> boolean,
   *  pointers -> number. A wrapper does nothing once the program has ended. */
  exports: Record<string, (...args: any[]) => any>;
  raw: WebAssembly.Exports;
  memory: WebAssembly.Memory;
  /** Runs Main (sync or async) with args; resolves with the exit code (3 after an unhandled exception). */
  run(args?: string[]): Promise<number>;
  readonly ended: boolean;
  end(): void;
}
export function load(module: string | URL | Response | BufferSource | WebAssembly.Module, options?: LoadOptions): Promise<Il2WasmApp>;
/** A page made by `dotnet publish`/the dev server: reads il2wasm.boot.json, loads, runs Main. */
export function boot(manifest?: string | URL, options?: LoadOptions): Promise<Il2WasmApp>;
```

- **Mode by the module's own memory flag**, which the hosts already read on web-bindings:
  - unshared (`--no-threads`, the browser template's default): run on the calling thread, with the page's event loop
    driving it (`run-page.mjs` semantics; `run.mjs --no-block` semantics in Node). No COOP/COEP;
  - shared: a page needs `crossOriginIsolated`, otherwise a clear error naming the headers and `Il2WasmThreads`. It
    then gets the worker pool (`run-module.mjs`). In Node it gets the spawner (`run.mjs`).
- **Package host imports and native libraries in both environments.** These go through `natives.mjs`
  (`linkNatives`, `loadHostImports`), with file names resolved through `options.files`, then `baseUrl`, then beside the
  module. web-bindings' `web.glue.mjs` is listed in `il2wasm.hostimports` and loads the same way. Check: the
  WebBindingPage probe runs through `boot()` in Chromium.
- **`compileStreaming`** whenever the input is a URL or Response, so DevTools resolves the source map (1.2). It falls
  back to `compile(bytes)` on a wrong MIME type, with one console warning naming `application/wasm`.
- **Node:** Node parts (`engine.mjs`, `fs.mjs`, `spawner.mjs`) are loaded with dynamic `import()` only when
  `process.versions.node` is set, so the page graph never touches `node:*`. As a command line,
  `node il2wasm.mjs app.wasm [-- args]` behaves as `run.mjs` does for exit code, output and threads.
- **Supported:** Node ≥ 20 (measured on 22) and evergreen Chromium, Firefox and Safari. A test in Firefox is a later
  item.

### 2.3 Static publish (piece C)

`dotnet publish` with `Il2WasmTarget=browser` writes `$(PublishDir)wwwroot/` and nothing else:

```
wwwroot/
  index.html                  the project's wwwroot/index.html (template has <script type=module> import { boot } …)
  il2wasm.boot.json           { "version": 1, "module": "MyApp.3f9a1c2b7d.wasm", "threads": false,
                                "files": { "web.glue.mjs": "web.glue.81c0….mjs", "app.imports.mjs": "app.imports.5e….mjs",
                                           "libfoo.wasm": "libfoo.0a….wasm" },
                                "integrity": { "<file>": "sha384-…" } }
  MyApp.3f9a1c2b7d.wasm  (+ .br, .gz)
  web.glue.81c0….mjs, app.imports.5e….mjs, libfoo.0a….wasm  (+ .br, .gz)
  il2wasm/<10-hex>/il2wasm.mjs … (the loader's file closure, in a content-hashed folder: relative imports keep working)
  .nojekyll                   GitHub Pages
  everything else from the project's wwwroot/ (css, images), copied as is
  _headers, staticwebapp.config.json, web.config     only when threads: COOP/COEP (+ cache rules for hashed files)
```

- **Fingerprints:** the first 10 hex digits of SHA-256 of the content, so they are deterministic. Only the module, the
  natives, the import files and the loader folder are fingerprinted. `index.html` and `il2wasm.boot.json` are not:
  they must be revalidated.
- **Package import files must be self-contained.** They may not import a sibling by a relative path, because
  fingerprinting breaks relative imports. Today's import files and `web.glue.mjs` already are. PACKAGES.md gains the
  rule.
- **Every URL is relative**, so the site runs under a subpath (`https://user.github.io/repo/`). The test serves it
  under one.
- **Compression:** `.br` (quality 11) and `.gz` (level 9) for `.wasm`, `.mjs`, `.json` and `.html` above 1 KB. GitHub
  Pages ignores them and compresses with gzip itself. nginx `gzip_static`/`brotli_static`, IIS and Azure SWA use them.
- **Headers only with threads.** For a module without threads (the default) nothing is written. With threads:
  - Netlify/Cloudflare get `_headers`, Azure gets `staticwebapp.config.json`, IIS gets `web.config`;
  - for GitHub Pages, which cannot set headers, the build warns with **IL2W5003** and names the opt-in
    `Il2WasmCoiServiceWorker=true`. That writes a small service worker which adds COOP/COEP;
  - the deploy recipes state the trade-off.
- **The tool:** `host/tools/publish.mjs <module dir> <project wwwroot> <out> [--threads] [--coi-sw]`, run with Node
  through `Exec` from the targets. Node ≥ 20 has SHA-256, brotli and gzip built in. Node is already required for the
  dev loop, so publish adds no new requirement. C# was considered and rejected: it would put piece C in
  `Program.cs`, which piece E owns.
- **Deterministic:** the same project gives the same folder bytes. The check publishes twice and compares.

### 2.4 The dev loop (piece C, with A's targets)

- **`dotnet build`** compiles to wasm after `Build` when the package is referenced (2.6). The output goes to
  `$(OutDir)il2wasm/`: the module, map and files. MSBuild `Inputs`/`Outputs` keep a no-op build no-op: the inputs are
  the main assembly, the `ReferencePath` assemblies and the framework stamp.
- **`dotnet run`:** the targets set `RunCommand=node` and
  `RunArguments="<pkg>/host/tools/dev-server.mjs" --module <OutDir>il2wasm/<App>.wasm --root <ProjectDir>wwwroot --port 5280`.
  The dev server:
  - serves the project's `wwwroot` overlaid with `il2wasm/` and the loader, with no-cache headers. It adds COOP/COEP
    only for a threaded module;
  - generates `il2wasm.boot.json` on the fly with unhashed names;
  - prints `Now listening on: http://localhost:5280` in ASP.NET's words, and opens the browser if
    `Il2WasmOpenBrowser=true`;
  - serves the map's `sources` under `/_src/<i>/<file name>`, rewriting the map it serves. Only the files the map
    lists are served, never an arbitrary path;
  - takes the next free port if 5280 is taken.
- **Reload:** the dev server injects `<script type=module src="/_il2wasm/reload.mjs">` into HTML responses. It opens
  an EventSource that carries a build id (the module's hash):
  - when the server sees a new module, it sends `reload`;
  - when the server is restarted (what `dotnet watch` does on a code change), the EventSource reconnects, sees a new id
    and reloads.

  So `dotnet watch` works without ASP.NET's browser-refresh middleware. The targets add `wwwroot/**` and `*.mjs` to
  `@(Watch)`, so static edits also restart.
- **`Il2WasmTarget=node`:** `dotnet run` runs `node <pkg>/host/il2wasm.mjs <module> -- $(RunArguments)`.
- **Build time:** a hello edit costs 14.5 s today (F8). That fits the five-minute acceptance, but it is not pleasant.
  Shift 1's cache is the fix. Agreed with design-lead-1 (coord/shift-1/20261205-222708):
  - `IL2Wasm.Framework` ships a read-only cache at `framework/il2wasm-cache`, built by `tools/pack.mjs` in the same
    run as the compiler it ships. The cache key is the compiler build's MVIDs, so a cache from any other build is
    silently cold;
  - it is warmed with `node tools/build-corelib.mjs --warm --warm-set <list>` (the IL test programs' framework set),
    in both the single-thread and threaded configurations;
  - the user's writable overlay is `~/.cache/il2wasm` (`XDG_CACHE_HOME`) / `%LOCALAPPDATA%\il2wasm\cache`, through
    shift 1's `CacheStore.Open(readOnlyBases[], writableRoot)`;
  - the key holds no absolute paths (shift 1 excludes `IL2WASM_FRAMEWORK` from it). A cache built in CI is valid on
    every machine;
  - piece A passes the base through whatever switch shift 1 exposes; until then, the package ships no cache.

### 2.5 Interop surface: exports with signatures, `.d.ts`, npm, WASI (piece E)

- **Export signatures in a sidecar file, `<App>.exports.json`**, never in the module, which gains no byte (the lead's
  size rule). It is written beside the module through `CompileResult.GeneratedFiles` (web-bindings' list of files
  written beside the module), by the new `Lower/ExportSignatures.cs` with one call from `Lower/Exports.cs`:

  ```json
  { "version": 1, "module": "MyApp.wasm",
    "exports": [ { "name": "add", "returns": "i32", "params": [ { "name": "a", "type": "i32" }, { "name": "b", "type": "i32" } ],
                   "method": "App.Add" } ] }
  ```

  The types are `void bool i8 u8 i16 u16 char i32 u32 i64 u64 f32 f64 ptr`; enums are their underlying type, and
  pointers and `nint` are `ptr`. The file is deterministic. It is omitted when the program has no export besides
  `main`. The loader fetches it beside the module, or through `boot.json`'s `files`. Without it, the exports are
  untyped pass-throughs, which is never an error. Publish fingerprints it like the other files.
- **`.d.ts`:** `host/tools/dts.mjs <module>` writes `<App>.d.ts` declaring an `Il2WasmApp` whose `exports` has each
  export typed per 2.2, with XML doc `<summary>` text when the project's documentation file exists (later). The
  targets run it for `npm` and for `browser` (the template's page script is plain JS, but VS Code reads the `.d.ts`).
- **npm** (`Il2WasmTarget=npm`): `dotnet publish` writes `$(PublishDir)npm/` with:
  - `package.json` (name from `PackageId`, lowercased; version from `Version`; `"type": "module"`;
    `"exports": { ".": { "types", "import" } }`);
  - `index.mjs`, which loads the module beside it and exports the typed functions after init;
  - `index.d.ts`, the module and its files, and the loader closure.

  The npm `--target web|node|bundler` split of wasm-pack collapses into one, because the loader detects the
  environment. Bundlers (Vite) take `new URL('./x.wasm', import.meta.url)`, which `index.mjs` uses.
- **WASI** (`Il2WasmTarget=wasi`, CLI `--target wasi`): a module that `wasmtime run app.wasm` runs, with no threads
  (wasi-threads later). The approach adds no second runtime:
  - the module exports its memory instead of importing it, exports `_start` (init, then main, then `proc_exit` with
    the code), and imports `wasi_snapshot_preview1`;
  - every `il2wasm.*` engine import is bound to a managed implementation in a new assembly
    `src/Il2Wasm.Wasi/Il2Wasm.Wasi.dll`. It is ordinary C#: `[UnmanagedCallersOnly(EntryPoint="il2wasm_wasi_<name>")]`
    methods over `[DllImport("wasi_snapshot_preview1"), WasmImportLinkage]` calls (fd_write, clock_time_get,
    random_get, args_get, environ_get, path_open/fd_read/…, proc_exit). The CLI adds it to the program the way `-r`
    does;
  - the compiler redirects each `il2wasm.<name>` import to that export when `Target == Wasi`. The hook lives in
    `Lower/NativeLibraries.cs`, where imports are bound, or wherever the engine imports are declared. The implementer
    confirms the site first (risk R6);
  - imports the adapter lacks become a trap that names the import, with build warning **IL2W5004** listing them.

  Tests: hello, args, env, files, exit code and an exception trace under `wasmtime run`, against .NET's output.
  wasmtime is downloaded by the test tool to the user cache. If it is missing, the test is skipped with a message,
  never passed.

### 2.6 MSBuild integration (piece A)

`build/Il2Wasm.props` sets defaults, `Il2WasmVersion` and the `PackageDownload`. `build/Il2Wasm.targets` is today's file
grown. The repository's samples keep importing it by path, and then it uses the repository's compiler and
`artifacts/framework`, as today.

| Property | Default | Meaning |
|---|---|---|
| `Il2WasmTarget` | `node` for an Exe without it, `browser` in the template | browser, node, wasi or npm |
| `Il2WasmThreads` | `false` for browser and wasi, `true` for node | `false` passes `--no-threads` (unshared memory: no headers) |
| `Il2WasmCompileOnBuild` | `true` | compile after Build (Debug and Release) |
| `Il2WasmChecked` | `false` | as today |
| `Il2WasmSourceMap` | `true` in Debug, `false` in Release | write `--source-map-url <App>.wasm.map`; publish the map only if `Il2WasmPublishSourceMap` |
| `Il2WasmOpenBrowser` | `false` | the dev server opens the default browser |
| `Il2WasmDevPort` | `5280` | the dev server's first port |
| `Il2WasmCoiServiceWorker` | `false` | 2.3 |
| `Il2WasmNode` | `node` | the Node executable. **IL2W5001** if it is missing or older than 20, with the install link |
| existing ones (`Il2WasmMaxPages`, `Il2WasmKeepMetadata`, `Il2WasmPlugin`, …) | as today | |

- Publish for browser and npm sets `UseAppHost=false` and copies none of the managed build output, so F4's leftovers
  disappear. The node target publishes the module, its files and the loader. wasi publishes the module alone.
- **Diagnostics** keep the MSBuild format with stable ids. IL2W5xxx is the product range: 5001 Node, 5002 framework
  download failed, 5003 threads without headers, 5004 WASI imports missing.

### 2.7 Debugging (piece D)

- **Phase 1, breakpoints and stepping in Chromium DevTools and VS Code, no extension:**
  - fix the `sourceMappingURL` payload (the design lead lands this before the pieces start, so `Il2WasmCompiler.cs` is
    E's alone afterwards);
  - Debug builds always name the map (2.6). The dev server serves the sources (2.4);
  - the template's `.vscode/launch.json` uses `pwa-chrome` against the dev server, and `node --inspect` for the node
    target.

  Test: `tools/debug-check.mjs` drives Chromium over CDP. It resolves `Program.cs:N` through the served map to a wasm
  offset, sets the breakpoint, and checks the pause lands in the right function, then step-over to the next line. The
  CDP backend does not resolve source maps itself (measured: `setBreakpointByUrl` on the `.cs` URL gives no
  locations); DevTools' front end does, from the same map the test reads. It also checks `debugSymbols` is
  `SourceMap`.
- **Finer line table:** one entry per sequence point, not per line, so that `a(); b();` on one line steps twice and
  columns are right. Today's writer is `Lower/DebugInfo.cs`. The column data goes in D's new `Lower/SourceColumns.cs`,
  and `BuildSourceMap` gets one call to it. design-lead-5 agreed that D adds that call (shift 5's own change to the
  file is baba772).
- **Phase 2, C# variables:** DWARF (`.debug_info`, `.debug_line`, `.debug_abbrev`, `.debug_str`), with subprograms and
  parameters and locals placed by `DW_OP_WASM_location`, for Chromium's "C/C++ DevTools Support (DWARF)" extension. It
  goes in a new `Lower/Dwarf.cs` behind `Il2WasmDebugInfo=dwarf` (CLI `--debug-info dwarf`, added by E). Locals need
  the IL-local-to-wasm-local map after the IR passes, which is the hard part; parameters and statics come first.
  Stretch goal: the acceptance needs phase 1 only.

### 2.8 CI, the acceptance check, docs (piece F)

- **`tools/product-check.mjs`** is the acceptance as a script. It takes a clean `HOME`/`NUGET_PACKAGES`/`DOTNET_CLI_HOME`
  and a local feed of the packed nupkgs, then:
  1. `dotnet new install` the templates;
  2. `dotnet new il2wasm-browser`;
  3. `dotnet run` in the background;
  4. in headless Chromium: the page shows Main's output, `add(2,3)` is 5, and the import was called;
  5. `dotnet publish`;
  6. serve `wwwroot` under `/repo/` with a static server that sends no special headers (GitHub Pages' behaviour);
  7. the same page check;
  8. `il2wasm-console`: `dotnet run` prints the output.

  It reports the wall time of each step against the five-minute bar. The same script runs in a container and in CI.
- **`.github/workflows/product.yml`:**
  - a pack job on ubuntu builds the compiler, the framework and the nupkgs, and uploads them;
  - then a matrix of windows-latest, ubuntu-latest and macos-latest runs `product-check.mjs` with the released .NET 11
    SDK (`actions/setup-dotnet`, `11.0.x`, no prerelease) and Node 22;
  - it triggers on pushes to main that touch `host/**`, `build/**`, `src/Il2Wasm.Sdk/**`, `src/Il2Wasm.Wasi/**`,
    `templates/**` or `tools/product-check.mjs`, and on `workflow_dispatch`. It never runs on `work/**` (the lead's
    rule). That is 4 jobs, inside the runner budget;
  - macOS IL suites are not added. The product check shows the compiler runs there, and the cross-OS determinism job
    (work/linux-ci) gains macOS through the integrator, who owns ci.yml.
- **`release.yml`:** only on a `v*` tag. It packs, runs the product check, and attaches the nupkgs to a GitHub Release.
  Then it pushes to nuget.org through **Trusted Publishing** (GitHub OIDC; the lead's DECISION
  coord/shift-7/20261205-223531-lead.md, which replaces the API-key secret). No long-lived secret exists anywhere:
  - the publish job is `nuget-publish`. It runs in the GitHub environment **`production`** (the policy's), and has `permissions: id-token: write`;
  - `NuGet/login` exchanges the OIDC token for a short-lived key. The nuget.org user name comes from the repository
    variable `NUGET_USER`. Then `dotnet nuget push --api-key <that key>` pushes;
  - the owner set up the Trusted Publishing policy on nuget.org: repository `CoolBeansStudioOfficial/il2wasm`,
    workflow `release.yml`, environment `production` (coord/shift-7/20261205-224456-lead.md). The workflow matches it
    exactly. `NUGET_USER` exists;
  - the owner asks nuget.org support for the `IL2Wasm` prefix reservation. No session does, and no workflow depends
    on it;
  - when the policy or `NUGET_USER` is missing, the push step fails with a message naming both. The GitHub Release
    job, which runs first and does not depend on it, still has the packages;
  - releases happen only from a `v*` tag the owner pushes. No session pushes a release tag.
- **User docs** in `docs/user/`:
  - `getting-started.md` (fresh machine to page, every command verified by product-check);
  - `interop.md` (exports, imports, `.imports.mjs`, web bindings, `.d.ts`);
  - `deploy.md` (GitHub Pages workflow, Netlify, Azure SWA, nginx, IIS; headers only with threads);
  - `debugging.md`, `node-and-wasi.md`, `troubleshooting.md` (every IL2W5xxx).
- **`README.md`** is rewritten for users: what it is, the 3-command start, links. STATUS.md stays the contributor
  handoff. `samples/` gains `browser-hello` and `npm-lib`.

## 3. Interfaces between the pieces

Pieces work in parallel against these interfaces. Changing one needs the design lead's answer in `shift-7`.

| Interface | Producer | Consumer | Spec |
|---|---|---|---|
| Package layout (`tools/net11.0/any/il2wasm.dll`, `build/*`, `host/**`, `framework/**` + stamp) | A | B, C, F | 2.1 |
| `load()`, `boot()`, `Il2WasmApp` (`host/il2wasm.d.ts`) | B | C (boot page, dev server), A (templates), E (npm `index.mjs`), F | 2.2 |
| `il2wasm.boot.json` v1 | C | B (`boot()` reads it) | 2.3 |
| `publish.mjs` and `dev-server.mjs` command lines | C | A (targets `Exec`, `RunCommand`) | 2.3, 2.4 |
| `<App>.exports.json` v1 (sidecar) | E | B (typed wrappers), C (publish copies it), E (`dts.mjs`, npm) | 2.5 |
| `--target wasi`, `--debug-info dwarf` CLI flags, `CompileOptions.Target`, `CompileOptions.DebugInfo` | E | A (targets), D (reads `DebugInfo`) | 2.5, 2.7 |
| IL2W5xxx ids | A, C, E | F (troubleshooting) | 2.6 |

Until a producer lands, consumers test against a fixture. B writes an `exports.json` fixture by hand. C's publish runs against today's modules with an empty export list.

## 4. Pieces

Every piece branches from `work/shift-7` as `work/shift-7-<piece>`, in thread `shift-7-<piece>`. No two pieces own a
file. "New" means the file does not exist yet.

| # | Piece | Owns | Depends on | Tested by | Tests |
|---|---|---|---|---|---|
| A | **pack** (`shift-7-pack`): packages, MSBuild, templates, SDK roll-forward | new `src/Il2Wasm.Sdk/**` (`Il2Wasm.Sdk.csproj` pack project, `Version.props`), new `src/Il2Wasm.Framework/**` (pack project), new `build/Il2Wasm.props`, `build/Il2Wasm.targets`, new `templates/**` (`Il2Wasm.Templates.csproj`, three templates), new `tools/pack.mjs`, `global.json`, `src/Il2Wasm.Cli/Il2Wasm.Cli.csproj` (`RollForward`), `il2wasm.sln` (adds the new projects) | B's and C's command lines (2.3, 2.4) as stubs until they land | `tools/pack-check.mjs` (new, owned): pack, then into a clean NuGet cache: restore downloads the framework once; `dotnet build` compiles and is a no-op the second time (asserted by timestamps); `dotnet run` for node prints; the stamp mismatch gives IL2W1007; publish has no apphost/dll | 850–857 |
| B | **loader** (`shift-7-loader`) | new `host/il2wasm.mjs`, new `host/il2wasm.d.ts`, new `host/loader/**` (its internal parts: mode selection, Node and page backends, typed export wrappers), `host/natives.mjs` (`bindNatives` keeps the module's exports in a module-level variable, so two modules on one page share it: make it per instance, keeping the old call for the test hosts) | E's `exports.json` format (fixture until it lands) | new `tools/loader-check.mjs`: Node: hello, args/env, exit codes, typed exports (i32, i64→bigint, f64, bool), a package host import and a native library (tests/Packages HostImportProbe, PInvokeProbe), a threaded program; Chromium: the same, plus WebBindingPage through `boot()`, unshared without COOP/COEP and shared with, and `compileStreaming` giving `debugSymbols: SourceMap` | 858–867 |
| C | **web** (`shift-7-web`): static publish and the dev server | new `host/tools/publish.mjs`, new `host/tools/dev-server.mjs`, new `host/tools/reload.mjs`, new `host/tools/coi-sw.js` | B's `boot()` | new `tools/web-publish-check.mjs`: publish a fixture twice, byte-identical; fingerprints and `boot.json` consistent; `.br`/`.gz` decode to the originals; served under a subpath with no headers in Chromium; headers files only with threads; dev server: module change → reload event; restart → reconnect and reload; `/_src/` serves only mapped files (a `../` request is a 404) | 868–875 |
| D | **debug** (`shift-7-debug`) | new `tools/debug-check.mjs`, `tools/sourcemap-section-check.mjs` (extends the design lead's check), one call in `Lower/DebugInfo.cs` (agreed with shift 5), new `src/Il2Wasm/IL/Lower/SourceColumns.cs` (sequence-point columns for the map), phase 2: new `src/Il2Wasm/IL/Lower/Dwarf.cs`, new `docs/DEBUGGING.md` (internals) | the section fix (design lead, before start); the `DebugInfo.cs` hook agreed with design-lead-5 | `debug-check.mjs` in Chromium: breakpoint by C# line pauses in the right function and line; step-over reaches the next statement (two on one line: two steps); `debugSymbols` is SourceMap; phase 2: the DWARF extension's symbol server is not scriptable, so `llvm-dwarfdump --verify` passes and a CDP evaluation of `Debugger.evaluateOnCallFrame` sees parameter values through the extension's protocol, if it can be loaded headless; otherwise a manual check recorded in DEBUGGING.md | 876–883 |
| E | **interop** (`shift-7-interop`): export signatures, `.d.ts`, npm, WASI, CLI flags | new `src/Il2Wasm/IL/Lower/ExportSignatures.cs`, `src/Il2Wasm/IL/Lower/Exports.cs` (one call), `src/Il2Wasm/IL/Il2WasmCompiler.cs` (`CompileOptions.Target`, `DebugInfo`), `src/Il2Wasm.Cli/Program.cs`, `src/Il2Wasm/IL/Lower/NativeLibraries.cs` (the WASI redirect), new `src/Il2Wasm.Wasi/**`, new `host/tools/dts.mjs`, new `host/tools/npm.mjs` | B's `load()` for `index.mjs` | IL tests f884–f889 (`exports.json` contents for each type; none for a program with only `main`; the module's bytes unchanged by the export feature, compared with the parent commit on hello and bench); new `tools/wasi-check.mjs` (hello, args, env, files, exit code, exception trace under wasmtime vs .NET); new `tools/npm-check.mjs` (the npm folder imported from Node and from a Vite build, `tsc --noEmit` against the `.d.ts`) | 884–893 |
| F | **ship** (`shift-7-ship`): acceptance, CI, docs | new `tools/product-check.mjs`, new `.github/workflows/product.yml`, new `.github/workflows/release.yml`, new `docs/user/**`, `README.md`, new `samples/browser-hello/**`, new `samples/npm-lib/**` | everything; it starts at once with the script against today's state (it fails, by measure) and turns green as pieces land | `product-check.mjs` in the container (Linux) and in `product.yml` on all three OSes; every docs command is run by it | 894–899 |

**Order.** All six start at once:

- A, B, C, E and F build against the interfaces and fixtures;
- D starts with `debug-check.mjs` against today's map plus the section fix;
- integration order on `work/shift-7`: E's `exports.json`, then B, then C, then A, then F's check turning green, then D's
  phase 2 when ready (it does not block READY TO MERGE).

**Verification**, for every piece, in addition to its own tests:

- default, `cycles` and `threads` IL suites, shipped and checked, compared with main in the same container (E touches
  the compiler; the others only to show nothing moved);
- `tools/host-imports-check.mjs` and `tools/web-bindings-check.mjs`, because B and C reuse their hosts;
- `bench-ab.mjs`/`frames-ab.mjs` only for E. The module's size must not move: E reports hello and bench bytes
  before and after. The WASI target is a separate build, so its size is its own row.

## 5. Migration

- `build/Il2Wasm.targets` keeps working by path for the samples and tests. `Il2WasmPublish=true` stays as an alias:
  with it, compile after Publish and no browser publish, which is today's behaviour.
- `host/run.mjs`, `run-module.mjs` and `run-page.mjs` stay unchanged as test hosts. After the shift lands, B moves
  their shared code into `host/loader/` and they become thin callers. That is a follow-up, so this shift does not
  move files the IL suites depend on.
- STATUS.md's "Build and check" stays for contributors. README points users to `docs/user/getting-started.md`.
- CI's setup action keeps deleting `global.json` until the integrator takes A's new file. Then the deletion line goes,
  in the integrator's commit, since ci.yml and the setup action are theirs.

## 6. Risks

- **R1, threads and headers (decided).** The acceptance needs a page without COOP/COEP, which needs unshared memory
  for `--no-threads`. The hosts' half is on web-bindings. The compiler's half is shift 3's `IL2WASM_UNSHARED_MEMORY`.
  Its default flips when web-bindings and shift 3's counts piece are both on main. Until then a published page needs
  headers and fails on GitHub Pages. Product-check step 7 stays red, by measure, not skipped, and its output names the
  cause: "module memory is shared: waiting for IL2WASM_UNSHARED_MEMORY's default (shift 3)". Piece A's targets may set
  `IL2WASM_UNSHARED_MEMORY=1` for the compile when `Il2WasmThreads=false`, so a user gets unshared memory as soon as
  shift 3's switch is on main, before the default flips.
- **R2, build time.** 14.5 s per hello edit is within the bar but not pleasant. A larger app (web bindings) is slower.
  Shift 1's cache fixes it, shipped prebuilt in `IL2Wasm.Framework` (agreed, 2.4).
- **R3, loader versus hosts drift.** Two code paths exist until the follow-up. B therefore imports the hosts' helpers
  (`natives.mjs`, `il2wasm-web.mjs`, `engine.mjs`) instead of copying them, and the loader check runs the same probes
  as the hosts.
- **R4, package size.** The framework is 27 MB raw. A nupkg compresses it (measured by A). nuget.org's limit is 250
  MB. If shift 1's shipped cache pushes it past about 100 MB, the cache becomes a third package,
  `IL2Wasm.Framework.Cache`, restored the same way.
- **R5, .NET 10 SDK users.** The compiler targets net11.0. Users on the .NET 10 LTS SDK cannot use it. They get a
  clear NETSDK error. Multi-targeting the compiler is the owner's call later.
- **R6, WASI import binding.** If the engine imports are raw wasm imports made in the lowering, not P/Invokes, the
  redirect moves to the import emission site. E confirms the site in its first STATUS and asks the owning shift if it
  is listed elsewhere.
- **R7, DWARF locals.** The IL-to-wasm local map after IR passes may not exist in usable form. Phase 2 is a stretch
  and does not block the shift.
- **R8, dotnet watch and a custom RunCommand.** Hot reload does not apply, so watch restarts the process. Reconnect
  and reload covers that (2.4). If watch's restart is too slow it is measured and reported, not hidden.
- **R9, GitHub Pages and `_` folders.** Jekyll drops them. `.nojekyll` plus a loader folder named without an
  underscore (`il2wasm/`) cover both.

## 7. Questions out

1. **lead/owner:** publishing to nuget.org. Settled: ids `IL2Wasm`, `IL2Wasm.Framework` and `IL2Wasm.Templates`;
   Trusted Publishing (OIDC) from `release.yml`, environment `production`, with the user name in `NUGET_USER`.
   Releases only from the owner's tags.
2. **design-lead-1:** a cache shipped read-only. Answered yes, with conditions (2.4).
3. **design-lead-5:** one call in `Lower/DebugInfo.cs`. Answered: piece D adds the call itself. Shift 5's change is
   done (work/shift-5 baba772); D rebases on it when it lands.
