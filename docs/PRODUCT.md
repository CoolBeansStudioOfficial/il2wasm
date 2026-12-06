# il2wasm as a product: what users expect, and the gaps

Survey of 2026-12-05. Two inputs:
1. An audit of what a .NET developer who has never seen this repository can do with il2wasm today (main at d0b2097d).
2. What comparable tools give their users: Blazor WebAssembly and the `wasm-tools` workload, NativeAOT-LLVM,
   Uno, Avalonia, Unity WebGL, wasm-pack/trunk/wasm-bindgen, Emscripten, Go/TinyGo, Kotlin/Wasm, AssemblyScript,
   Vite/Bun, and wasmtime/jco. The second input also covers the problems users report with .NET's own WebAssembly.

The goal is the owner's: il2wasm should "just work" in an ordinary .NET workflow.

## 1. Where a new user stands today

You can use il2wasm only from a source checkout:

1. Clone the repository.
2. Build it with SDK 11.0.100, the exact pinned version.
3. Run `node tools/build-corelib.mjs`, which fetches dotnet/runtime.
4. Then do one of the following:
   - point the CLI at a project;
   - import `build/Il2Wasm.targets` by path and run `dotnet publish -p:Il2WasmPublish=true`;
   - run the module with `node host/run.mjs`.

What works well:

- one module output;
- .NET-format stack traces with file and line;
- MSBuild-format diagnostics with stable ids (IL2W1xxx–4xxx);
- NuGet packages compile as ordinary IL;
- `[WasmImportLinkage]` imports and `UnmanagedCallersOnly` exports;
- plugins.

What blocks an ordinary user:

| Gap | Evidence |
|---|---|
| Nothing is published: no NuGet package, no dotnet tool, no MSBuild SDK, no `dotnet new` template | `src/Il2Wasm.Cli/Il2Wasm.Cli.csproj`, no pack step in `.github/workflows` |
| The framework (CoreLib) is built from source on the user's machine | `tools/build-corelib.mjs`, `tools/BuildCoreLib/Build.cs` |
| The SDK pin (11.0.100) fails on other SDKs; CI deletes `global.json` to cope | `.github/actions/setup/action.yml` |
| No browser story: no loader, no HTML template, no publish folder; browser hosts don't load package host imports or native libraries | `host/web/module-worker.mjs`; contradicts `docs/PACKAGES.md` and SPEC's "a loader" |
| No dev loop: no `dotnet run`, no watch, no dev server that rebuilds | `tools/watch-run.mjs` is a memory cap, not a watcher |
| No embedding API for calling exports with arguments from JS | `host/run.mjs` calls one export with no arguments |
| No source-level debugging (breakpoints) | source maps and name sections only; no DWARF |
| Web bindings are on a branch, not on main | `work/web-bindings` |
| Only Windows is tested | `.github/workflows/ci.yml`; `work/linux-ci` is waiting to merge |
| No getting-started guide; README sends newcomers to STATUS.md (a contributor handoff) | `README.md` |
| Build cost: minutes and up to 8 GB for large programs | STATUS.md; shift 1 addresses it |

## 2. What users expect (from the comparable tools)

"Table stakes" means users assume it exists. "Differentiator" means few tools do it well, and doing it would set
il2wasm apart.

| Area | Expectation | Label | il2wasm today |
|---|---|---|---|
| Install | One step: a NuGet package reference or SDK, no workload, no source build | Differentiator (workload version clashes are a top .NET pain) | from source |
| Install | `dotnet new il2wasm-browser` / `-console` / `-plugin` templates | Table stakes | none |
| Build | `dotnet build` / `dotnet publish` with MSBuild properties; works in VS, Rider and VS Code | Table stakes | targets file by path |
| Build | The same compiler for dev and release (Blazor interprets in dev and AOT-compiles on publish, so dev and prod behave differently) | Differentiator | yes in principle; needs fast builds (shift 1) |
| Build | Size report: what keeps the bytes | Differentiator | internal tools only (shift 6 adds `size-keep`) |
| Dev loop | `dotnet run` opens a dev server; `dotnet watch` rebuilds and reloads | Table stakes | none |
| Debugging | Breakpoints in C# source in Chromium devtools and the IDE | Table stakes | none |
| Debugging | Readable managed stack traces in release | Table stakes | yes |
| Interop | JS↔C# without hand-written glue | Table stakes | exports and imports yes; generated glue on `work/web-bindings` |
| Interop | Typed Web API bindings generated from WebIDL (Rust's `web-sys`) | Differentiator | the owner's web framework plan |
| Interop | Generated TypeScript `.d.ts` for exports; publish as an npm package | Differentiator (.NET has none) | none |
| Libraries | NuGet packages just work; unsupported APIs flagged at build time (NativeAOT's trim and AOT analyzers) | Table stakes | IL2W diagnostics; analyzers not wired to the IDE |
| Deploy | Publish to a static folder with `.br`/`.gz`, fingerprinted names, cache headers | Table stakes | none |
| Deploy | Recipes for GitHub Pages, Netlify, Azure Static Web Apps, nginx, IIS | Table stakes | none |
| Deploy | No COOP/COEP needed unless threads are used | Differentiator | in progress (unshared memory for builds without threads) |
| Deploy | Firewall-safe artifacts (no `.dll` downloads) | Table stakes for .NET | yes: one module |
| Targets | Browser and Node from one build | Table stakes | Node yes, browser partial |
| Targets | WASI (`wasmtime run app.wasm`) and the component model (WIT, jco) for plugins | Differentiator | none |
| Docs | Getting started in under 5 minutes, an interop cookbook, deploy recipes, samples; a live playground is a plus | Table stakes | none |

## 3. .NET WebAssembly's top user complaints, and il2wasm's position

| Complaint | il2wasm |
|---|---|
| Download size and first load | One trimmed module, no runtime to download: a strength once shift 6 lands |
| Startup time (runtime init, reflection-based JSON) | No interpreter or runtime init; preinitialization at compile time |
| AOT is slow to build, so dev and prod differ | One compiler for both; needs shift 1's build times |
| Debugging gaps (startup breakpoints, a flaky proxy) | No debugger yet: a gap to fill |
| Hot reload unreliable | None yet; watch-and-reload first, state-preserving later |
| Trimming silently breaks reflection and JSON | Diagnostics exist (IL2W2001/2002); behaviour must stay identical to .NET, never silently trimmed |
| Threads experimental, COOP/COEP pain | Threads are first-class; builds without threads need no headers (in progress) |
| JS interop friction, no TypeScript types | Generated bindings and glue; `.d.ts` is the missing part |
| Workload/toolchain fragility | Package-only install would avoid it entirely |

## 4. Proposed work (a product shift)

Every item below is ordinary product work, independent of the six technical shifts except where noted.

1. **Distribution:**
   - a NuGet package (`Il2Wasm.Sdk` or a package reference that brings the targets) with the compiler;
   - a prebuilt framework artifact, versioned and downloaded or restored like a runtime pack, so no user builds
     CoreLib;
   - `dotnet new` templates: `il2wasm-browser` (a page, the loader, `Console` to the devtools console, one export
     called from JS, one import from a `.imports.mjs`; no DOM layer), console/Node, plugin, library. The web
     framework is a separate product and ships its own app template later, built on il2wasm's loader and publish,
     as Blazor's `blazorwasm` sits on .NET's plain `wasmbrowser`;
   - relax `global.json` to "11.0 with roll-forward".
2. **Browser host and publish:**
   - one JS loader (`il2wasm.mjs`) that runs a module in a page or in Node, loads package host imports and native
     libraries in both, and exposes exports with arguments;
   - `dotnet publish` producing a static folder (`index.html`, loader, module, `.br`/`.gz`, fingerprints);
   - headers only when the module uses threads.
3. **Dev loop:** `dotnet run` serves the app; `dotnet watch` rebuilds and reloads the page. Builds that are fast enough
   to make this pleasant come from shift 1.
4. **Debugging:** DWARF (or source maps plus a name section) good enough for breakpoints and stepping in Chromium
   devtools with the C/C++ DWARF extension; then IDE attach.
5. **Interop surface:**
   - `.d.ts` generation for exports and for the web bindings;
   - an npm package output (`--target web|node|bundler`, like wasm-pack).
6. **Platforms:**
   - Linux and macOS in CI (merge `work/linux-ci`, add macOS);
   - a WASI target (`wasmtime run`);
   - later, component-model output for plugins.
7. **Docs:**
   - a getting-started guide that works from a fresh machine;
   - an interop cookbook;
   - deploy recipes;
   - a sample gallery;
   - README rewritten for users, with STATUS.md kept for contributors.

Acceptance for the whole shift: on a fresh Windows, Linux and macOS machine with only the .NET SDK and Node,
`dotnet new il2wasm-browser && dotnet run` shows a page within five minutes of starting, and `dotnet publish` gives a
folder that runs from GitHub Pages.
