# Projects, packages and native libraries

How a .NET project, its NuGet packages and its P/Invokes reach a module (SPEC 8).

## 1. A project as input

```
il2wasm <project | directory | assembly> -o <module.wasm> [--checked] [--framework <dir>]
           [-c <configuration>] [-p:<name>=<value>]... [-r <assembly>]... [--no-build]
```

- A project file (or a directory holding exactly one) is built by `dotnet build`, NuGet restore included, in the
  configuration `-c` (default Release) with the `-p:` properties; the assembly the build wrote (MSBuild's `TargetPath`) is
  the program. `--no-build` takes the last build's output.
- An assembly is compiled as it is: the `dotnet build` output next to its packages' assemblies.
- The program is the main assembly, every managed assembly next to it (project and package references) and the
  framework directory (`--framework`, `$IL2WASM_FRAMEWORK`, else `artifacts/framework`, which
  `node tools/build-corelib.mjs` makes). The framework's assemblies win over a copy next to the program.
- The roots: `Main`; when the program has none, its exports, the `[UnmanagedCallersOnly(EntryPoint = ...)]` methods of
  the main assembly and of every non-framework assembly next to it (a package can carry exports). A library with
  neither is an error. `-r` adds one more assembly (its exports are roots too).
- The project's `runtimeconfig.json` feature switches are read as before.

Packages are IL like the project's own code; nothing about a package is special.

## 2. P/Invoke into a native library's WebAssembly

A package carries the library's WASM build next to its assemblies (`<name>.wasm` or `lib<name>.wasm`, beside the
assembly or under `runtimes/browser-wasm/native/`), built as a side module with a shared memory:

```
clang --target=wasm32 -O2 -fPIC -nostdlib -matomics -mbulk-memory -fvisibility=hidden \
      -Wl,-shared -Wl,--shared-memory -Wl,--no-entry -Wl,--export-dynamic -o nativelib.wasm nativelib.c
```

(`emcc -sSIDE_MODULE=2` works as well.) The compiler reads the library's `dylink.0`, reserves its data and a 64 KiB
stack in the module's static data, and turns each P/Invoke into a call of an import (module = library name, field =
entry point) behind a stub that marshals as the CLR does, generated at compile time:

| Managed type | Native |
| --- | --- |
| blittable scalars, pointers, enums | as they are |
| `bool` | BOOL (4 bytes) by default; `U1`, `I1`, `VariantBool` as `MarshalAs` says |
| `char` | UTF-16 under `CharSet.Unicode`, else one byte (`?` past ASCII) |
| `string` | UTF-8 (default, `LPStr`, `LPUTF8Str`) or UTF-16 (`LPWStr`, `CharSet.Unicode`), copied for the call and freed |
| blittable arrays, `ref`/`out`/`in` of blittable types | the address of their data |
| blittable structs | by value as the wasm C ABI passes them (a single scalar as that scalar, else by address; results through the caller's buffer) |

`LibraryImport` (its generated `DllImport`) is the same path. Not yet marshalled: delegates, SafeHandles,
non-blittable structs and classes, `StringBuilder`, `PreserveSig = false`; each compiles to a `NotSupportedException`
naming it, with a build warning. `SetLastError` is honoured.

Link time and run time:

- The module's custom section `il2wasm.natives` lists each linked library (name, file, memory base, stack, table size).
  `il2wasm` copies the libraries' `.wasm` next to the module; `host/natives.mjs` (used by `host/run.mjs` and the
  worker) instantiates them on the module's memory before the module.
- A library whose entry point is missing throws `EntryPointNotFoundException`; one with no WASM build throws
  `DllNotFoundException`, as .NET does when the library is missing; each with a build warning naming the library
  (SPEC 8). A signature the declaration does not marshal to is an `EntryPointNotFoundException` too.

Known limit: a library with a stack of its own is callable from the main thread only; a call from a worker stops with
an error naming the library (`host/natives.mjs`).

## 3. The stock pack's own native shims

The stock pack's P/Invokes (libSystem.Native and friends) are served by il2wasm's runtime: the binding table
`il2wasm.natives.txt` (docs/CORELIB.md section 7). Every P/Invoke of every assembly in the framework directory is bound
by it or by a library the table names (checked by scanning the directory's assemblies for imports not in the table:
none). A program's own libraries come from its packages, as in section 2.

## 4. Tests

`node tools/packages.mjs [native|managed|json] [--checked-only|--shipped-only]` builds the native library twice
(WASM, and a Windows DLL for the oracle), packs it with its managed wrapper into a local feed, runs each probe under
.NET (the oracle), compiles it with `il2wasm <project>`, and compares byte for byte, as shipped and checked.

- `native`: `tests/Packages/PInvokeProbe`: scalars, bool, char, strings, arrays, `ref`, structs by value and result,
  pointers, `LibraryImport`, a missing entry point and a missing library.
- `managed`: `tests/Packages/PackagesProbe`: System.Collections.Immutable from NuGet.
- `json`: `tests/Packages/JsonProbe`: Newtonsoft.Json. Opt-in: its compile needs over 8 GB (the tool's own note).
- `stj`: `tests/Packages/SysJsonProbe`: System.Text.Json with its source generator.
- `markdig`, `di`, `diopen`: `tests/Packages/MarkdigProbe`, `DiProbe`, `DiOpenProbe`: Markdig and dependency
  injection (the latter over open generics, which use shared canonical code: docs/IL-FRONTEND.md section 4).

The oracle runs on Windows, so the probes avoid what differs by OS (ANSI strings past ASCII, exception messages).

## Host imports from a package (SPEC 6.1, 8.2)

A package gives C# code something of its host (the page's DOM, an engine's loader) through ordinary P/Invokes marked
`[WasmImportLinkage]` (System.Runtime.InteropServices, as NativeAOT-LLVM reads them):

```csharp
[DllImport("page", EntryPoint = "set_title"), WasmImportLinkage]
static extern void SetTitle([MarshalAs(UnmanagedType.LPUTF8Str)] string title);
```

Each becomes an import of the module (module `page`, field `set_title`) with the P/Invoke's marshalling generated at
compile time, the same as a call into a native library, and no library linked. The package carries the JavaScript that
implements the import module beside its assembly (or under `runtimes/browser-wasm/native/`): `page.imports.mjs`, whose
default export takes `{ memory, exports }` and returns the functions. il2wasm copies the file of every import module
the program uses next to the module and lists them in the `il2wasm.hostimports` section; the hosts load them
(`host/natives.mjs`). Callbacks from the host are `[UnmanagedCallersOnly(EntryPoint = ...)]` exports in the package,
which are roots. Nothing about it is special to one package: a web framework, an engine package and a test use the
same path, and a host that wants a module to have less supplies other functions. Check: `node tools/host-imports-check.mjs`
(tests/Packages/HostImportProbe, shipped and checked).

On a browser page's main thread (a module built with `--no-threads`, whose host's `main_can_block` answers 0) the page's
event loop drives the program, as .NET's single-threaded browser build (host/README.md, "A page's main thread"): `Main`
returns to the page and the program lives on, its timers and its thread pool's work run from the page's callbacks, and a
package's JavaScript may call the exports whenever its events happen (`exports().page_later(id)` from a `setTimeout`, a DOM
listener, a promise's settling). Such an event runs with the whole runtime: it may complete a `TaskCompletionSource` that
an async method awaits (the awaiting code goes on from the page's next work callback, not inside the event), allocate,
write to the console; an exception that escapes it is reported through `report_exception` and ends the program. A
blocking wait inside it throws `PlatformNotSupportedException` as on .NET's browser build, so an event handler that needs
to wait awaits. Check: the page variant of `tools/host-imports-check.mjs` (`host/run.mjs --no-block`), and
`tools/page-check.mjs` in Chromium (`host/web/run-page.mjs`).

A Web API package (generated from WebIDL) marks its P/Invokes `[WebMember]` instead and carries no JavaScript: the
compiler's binding backend writes the glue for the members the program reaches (docs/WEB-BINDINGS.md).
