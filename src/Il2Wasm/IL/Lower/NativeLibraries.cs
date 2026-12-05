#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// P/Invoke into a native library shipped as WASM (SPEC 8). A package carries the library's WASM build next to its
// assemblies (`<name>.wasm` or `lib<name>.wasm`, beside the assembly or under runtimes/browser-wasm/native/), built as
// a WebAssembly side module (the tool-conventions dynamic linking ABI: a dylink.0 section, the memory imported, data
// placed at an imported __memory_base): `emcc -sSIDE_MODULE=2` or `clang --target=wasm32 -fPIC -shared`, with atomics
// and bulk memory, since the module's memory is shared.
//
// The library shares the module's memory: the compiler reserves the library's data and a stack of its own in the
// module's static data, and each P/Invoke becomes a call of an import of module `<name>`, field the entry point, with
// the marshalling generated here at compile time, as the CLR's rules define it for what is marshalled (blittable
// values directly; bool as BOOL or as MarshalAs says; char by the char set; strings copied to UTF-8 or UTF-16 for the
// call; blittable arrays and byrefs as the address of their data; blittable structs by value as the wasm C ABI passes
// them). The custom section `il2wasm.natives` tells the host where each library goes:
//   one line per library: name, file, memory base, stack low, stack high, table size (tab-separated, decimal)
// and the host instantiates each library on the module's memory before the module (host/natives.mjs).
//
// What the CLR would marshal but this does not yet (delegates, SafeHandles, non-blittable structs and classes,
// StringBuilder, PreserveSig false) compiles to a NotSupportedException naming it, with a build warning; a library
// whose WASM build cannot be loaded (it needs an import nothing provides) is DllNotFoundException, as .NET's is when
// dlopen fails; an entry point the library does not export is EntryPointNotFoundException; both with a warning.
//
// Host imports from packages: a P/Invoke marked [WasmImportLinkage] (System.Runtime.InteropServices, as NativeAOT-LLVM
// reads it) is an import of the module's host, module the DllImport's library name, field the entry point, with the
// same marshalling and no library linked. A package that declares such imports may carry their JavaScript beside its
// assemblies (or under runtimes/browser-wasm/native/): `<module>.imports.mjs`, whose default export takes { memory,
// exports } (exports: a function giving the instance's exports once it exists) and returns the module's functions.
// The compiler copies the file of each module the program imports next to the output and lists them in the custom
// section `il2wasm.hostimports` (one line per module: module, file); hosts load them (host/natives.mjs). A host that
// wants a module to have less gives other functions for the same imports (SPEC 9).
public sealed partial class IlCompiler
{
    /// <summary>A native library's WASM build, as the compiler reads it.</summary>
    sealed class WasmLibrary
    {
        public required string Name, Path;
        public int MemorySize, MemoryAlign, TableSize;
        public readonly Dictionary<string, FuncType> Functions = new(StringComparer.Ordinal);
        public readonly List<string> Unresolved = [];
        public IAddress? Base;
        public bool Used;
    }

    /// <summary>The stack a native library gets for its own calls (it does not share the module's).</summary>
    const int NativeStackSize = 64 * 1024;

    readonly Dictionary<string, WasmLibrary> _wasmLibraries = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _libraryDirs = [];

    /// <summary>The native libraries' WASM builds in these directories (and their runtimes/*-wasm/native/).</summary>
    public void FindNativeLibraries(IEnumerable<string> dirs)
    {
        foreach (var d in dirs)
        {
            if (_libraryDirs.Contains(d)) continue;
            _libraryDirs.Add(d);
            foreach (var sub in new[] { d, System.IO.Path.Combine(d, "runtimes", "browser-wasm", "native"), System.IO.Path.Combine(d, "runtimes", "wasi-wasm", "native") })
            {
                if (!Directory.Exists(sub)) continue;
                foreach (var f in Directory.GetFiles(sub, "*.imports.mjs").OrderBy(x => x, StringComparer.Ordinal))
                    _hostGlue.TryAdd(System.IO.Path.GetFileName(f)[..^".imports.mjs".Length], f);
                foreach (var f in Directory.GetFiles(sub, "*.wasm").OrderBy(x => x, StringComparer.Ordinal))
                {
                    var lib = ReadLibrary(f);
                    if (lib == null) continue;
                    var stem = System.IO.Path.GetFileNameWithoutExtension(f);
                    _wasmLibraries.TryAdd(stem, lib);
                    if (stem.StartsWith("lib", StringComparison.Ordinal) && stem.Length > 3) _wasmLibraries.TryAdd(stem[3..], lib);
                }
            }
        }
    }

    /// <summary>The libraries any round linked (the set is shared by the rounds: the first compiler copies what the last used).</summary>
    HashSet<string> _linkedLibraries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Host-import modules' JavaScript (`<module>.imports.mjs`) found beside the program's assemblies.</summary>
    readonly Dictionary<string, string> _hostGlue = new(StringComparer.Ordinal);
    /// <summary>The host-import modules any round imported (shared by the rounds, as the linked libraries are).</summary>
    SortedSet<string> _hostModules = new(StringComparer.Ordinal);

    void CarryOverLibraries(IlCompiler next) { next._linkedLibraries = _linkedLibraries; next._hostModules = _hostModules; next.FindNativeLibraries(_libraryDirs); }

    /// <summary>Copies the WASM builds of the libraries the module links next to it, where the host looks.</summary>
    /// <summary>The files a host needs beside the module: the native libraries' WASM builds any round linked and the
    /// JavaScript of the host-import modules the program uses.</summary>
    public IEnumerable<string> FilesBesideModule()
    {
        foreach (var lib in _wasmLibraries.Values.Distinct().Where(l => l.Used || _linkedLibraries.Contains(l.Path))) yield return lib.Path;
        foreach (var mod in _hostModules) if (_hostGlue.TryGetValue(mod, out var glue)) yield return glue;
    }

    /// <summary>Copies FilesBesideModule into the module's directory.</summary>
    public void CopyNativeLibraries(string dir)
    {
        foreach (var f in FilesBesideModule())
        {
            var to = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(f));
            if (!string.Equals(System.IO.Path.GetFullPath(f), System.IO.Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) File.Copy(f, to, true);
        }
    }

    /// <summary>The library a P/Invoke's module name names: `name`, `libname`, with or without an extension.</summary>
    WasmLibrary? LinkedLibrary(string module)
    {
        var n = System.IO.Path.GetFileName(module);
        foreach (var ext in new[] { ".dll", ".so", ".dylib", ".wasm" })
            if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { n = n[..^ext.Length]; break; }
        if (_wasmLibraries.TryGetValue(n, out var l)) return l;
        if (n.StartsWith("lib", StringComparison.Ordinal) && _wasmLibraries.TryGetValue(n[3..], out l)) return l;
        return null;
    }

    // ------------------------------------------------------------------ the call

    /// <summary>A P/Invoke into a linked library: the function that marshals, calls the library's export and
    /// marshals back; or what .NET throws when the library cannot be loaded or has no such entry point.</summary>
    WasmFunction? LinkedNativeFunction(MethodDesc m, EcmaMethod em, PInvokeMetadata md, string entry)
    {
        if (em.HasCustomAttribute("System.Runtime.InteropServices", "WasmImportLinkageAttribute")) return HostImportFunction(m, em, md, entry);
        var lib = LinkedLibrary(md.Module);
        if (lib == null) return null;
        if (lib.Unresolved.Count > 0)
        {
            Warn(DiagnosticIds.LibraryUnresolvedImports, $"P/Invoke into '{md.Module}' ({entry}): its WASM build {System.IO.Path.GetFileName(lib.Path)} needs {string.Join(", ", lib.Unresolved.Take(5))}, which nothing provides; the call throws DllNotFoundException", m);
            return Thrower(m, "System", "DllNotFoundException", $"Unable to load shared library '{md.Module}' or one of its dependencies.");
        }
        if (!lib.Functions.TryGetValue(entry, out var nativeType))
        {
            Warn(DiagnosticIds.EntryPointMissing, $"P/Invoke into '{md.Module}' ({entry}): its WASM build exports no '{entry}'; the call throws EntryPointNotFoundException", m);
            return Thrower(m, "System", "EntryPointNotFoundException", $"Unable to find an entry point named '{entry}' in shared library '{md.Module}'.");
        }
        var plan = PlanMarshalling(m, em, md.Flags);
        if (plan.Unsupported != null)
        {
            Warn(DiagnosticIds.MarshallingUnsupported, $"P/Invoke {m}: il2wasm does not marshal {plan.Unsupported} yet; the call throws NotSupportedException", m);
            return Thrower(m, "System", "NotSupportedException", $"il2wasm does not marshal {plan.Unsupported} for a P/Invoke yet ({m}).");
        }
        var wanted = new FuncType((plan.Return.Kind == MK.StructIndirect ? [ValType.I32] : Array.Empty<ValType>()).Concat(plan.Params.SelectMany(p => p.Native)).ToArray(), plan.Return.Native);
        if (!wanted.Equals(nativeType))
        {
            Warn(DiagnosticIds.EntryPointSignature, $"P/Invoke {m}: '{entry}' of {System.IO.Path.GetFileName(lib.Path)} is ({string.Join(", ", nativeType.Params)}) -> ({string.Join(", ", nativeType.Results)}), the declaration marshals to ({string.Join(", ", wanted.Params)}) -> ({string.Join(", ", wanted.Results)}); the call throws EntryPointNotFoundException", m);
            return Thrower(m, "System", "EntryPointNotFoundException", $"Unable to find an entry point named '{entry}' in shared library '{md.Module}' with the signature the declaration marshals to.");
        }
        ReserveLibrary(lib);
        var import = Module.AddImport(lib.Name, entry, $"native {lib.Name}.{entry}", wanted);
        return EmitNativeStub(m, plan, import, md.Flags.SetLastError);
    }

    /// <summary>A [WasmImportLinkage] P/Invoke: an import of the host's module `md.Module`, marshalled as a linked
    /// library's call is.</summary>
    WasmFunction HostImportFunction(MethodDesc m, EcmaMethod em, PInvokeMetadata md, string entry)
    {
        var plan = PlanMarshalling(m, em, md.Flags);
        if (plan.Unsupported != null)
        {
            Warn(DiagnosticIds.MarshallingUnsupported, $"P/Invoke {m}: il2wasm does not marshal {plan.Unsupported} yet; the call throws NotSupportedException", m);
            return Thrower(m, "System", "NotSupportedException", $"il2wasm does not marshal {plan.Unsupported} for a P/Invoke yet ({m}).");
        }
        var wanted = new FuncType((plan.Return.Kind == MK.StructIndirect ? [ValType.I32] : Array.Empty<ValType>()).Concat(plan.Params.SelectMany(p => p.Native)).ToArray(), plan.Return.Native);
        _hostModules.Add(md.Module);
        _nativeSection = true;
        var import = Module.AddImport(md.Module, entry, $"host {md.Module}.{entry}", wanted);
        return EmitNativeStub(m, plan, import, md.Flags.SetLastError);
    }

    void ReserveLibrary(WasmLibrary lib)
    {
        if (lib.Used) return;
        lib.Used = true;
        _linkedLibraries.Add(lib.Path);
        int align = Math.Max(16, 1 << Math.Min(lib.MemoryAlign, 12));
        int size = (lib.MemorySize + 15) / 16 * 16 + NativeStackSize;
        lib.Base = NamedStatic("native." + lib.Name, size, align);
        _nativeSection = true;
    }

    bool _nativeSection;

    /// <summary>The il2wasm.natives section (after layout: the libraries' addresses are known).</summary>
    void AddNativeLibrarySection()
    {
        if (!_nativeSection) return;
        var glue = new StringBuilder();
        foreach (var mod in _hostModules)
            if (_hostGlue.TryGetValue(mod, out var file)) glue.Append(mod).Append('\t').Append(System.IO.Path.GetFileName(file)).Append('\n');
        if (glue.Length > 0) Module.CustomSections.Add(new CustomSection("il2wasm.hostimports", Encoding.UTF8.GetBytes(glue.ToString())));
        if (!_wasmLibraries.Values.Any(l => l.Used)) return;
        var sb = new StringBuilder();
        foreach (var lib in _wasmLibraries.Values.Distinct().Where(l => l.Used).OrderBy(l => l.Name, StringComparer.Ordinal))
        {
            int b = lib.Base!.Address;
            int low = b + (lib.MemorySize + 15) / 16 * 16;
            sb.Append(lib.Name).Append('\t').Append(System.IO.Path.GetFileName(lib.Path)).Append('\t').Append(b).Append('\t').Append(low).Append('\t').Append(low + NativeStackSize).Append('\t').Append(lib.TableSize).Append('\n');
        }
        Module.CustomSections.Add(new CustomSection("il2wasm.natives", Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // ------------------------------------------------------------------ marshalling (compile time)

    enum MK { Direct, Bool, Char, StringUtf8, StringUtf16, Array, StructScalar, StructIndirect, Void }

    sealed record MParam(MK Kind, ValType[] Native, TypeDesc Type, int BoolBytes = 4, bool AnsiChar = false, int Size = 0, ValType Scalar = ValType.I32, Op ScalarLoad = WOp.I32Load);

    sealed class MarshalPlan
    {
        public readonly List<MParam> Params = [];
        public MParam Return = new(MK.Void, [], null!);
        public string? Unsupported;
    }

    MarshalPlan PlanMarshalling(MethodDesc m, EcmaMethod em, PInvokeFlags flags)
    {
        var plan = new MarshalPlan();
        var meta = em.GetParameterMetadata();
        MarshalAsDescriptor? Desc(int index) => meta.FirstOrDefault(p => p.Index == index && p.HasFieldMarshal).MarshalAsDescriptor;
        bool unicode = flags.CharSet == System.Runtime.InteropServices.CharSet.Unicode;
        if (!flags.PreserveSig) { plan.Unsupported = "PreserveSig = false (an HRESULT turned into an exception)"; return plan; }
        for (int i = 0; i < m.Signature.Length; i++)
        {
            var p = PlanOne(m.Signature[i], Desc(i + 1), unicode, false, out var why);
            if (p == null) { plan.Unsupported = $"parameter {i + 1} ({m.Signature[i]}{(why != null ? ": " + why : "")})"; return plan; }
            plan.Params.Add(p);
        }
        var r = m.Signature.ReturnType;
        if (!r.IsVoid)
        {
            var p = PlanOne(r, Desc(0), unicode, true, out var why);
            if (p == null) { plan.Unsupported = $"the result ({r}{(why != null ? ": " + why : "")})"; return plan; }
            plan.Return = p;
        }
        // (a structure returned indirectly: the caller's buffer is the C ABI's first parameter)
        return plan;
    }

    MParam? PlanOne(TypeDesc t, MarshalAsDescriptor? desc, bool unicode, bool isReturn, out string? why)
    {
        why = null;
        var native = desc?.Type ?? NativeTypeKind.Default;
        switch (t.Category)
        {
            case TypeFlags.Boolean:
                return native switch
                {
                    NativeTypeKind.U1 or NativeTypeKind.I1 => new MParam(MK.Bool, [ValType.I32], t, BoolBytes: 1),
                    NativeTypeKind.VariantBool => new MParam(MK.Bool, [ValType.I32], t, BoolBytes: 2),
                    NativeTypeKind.Default or NativeTypeKind.Boolean => new MParam(MK.Bool, [ValType.I32], t, BoolBytes: 4),
                    _ => Fail(out why, $"bool as {native}"),
                };
            case TypeFlags.Char:
                {
                    bool wide = native is NativeTypeKind.U2 or NativeTypeKind.I2 || native == NativeTypeKind.Default && unicode;
                    if (!wide && isReturn) return Fail(out why, "an ANSI char result");
                    return new MParam(MK.Char, [ValType.I32], t, AnsiChar: !wide);
                }
            case TypeFlags.SByte: case TypeFlags.Byte: case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.UInt32:
            case TypeFlags.Int64: case TypeFlags.UInt64: case TypeFlags.Single: case TypeFlags.Double: case TypeFlags.IntPtr: case TypeFlags.UIntPtr:
            case TypeFlags.Pointer: case TypeFlags.FunctionPointer: case TypeFlags.Enum:
                return new MParam(MK.Direct, [FunctionLowering.ValOf(Kinds.Of(t))], t);
            case TypeFlags.ByRef:
                {
                    var e = ((ByRefType)t).ParameterType;
                    if (!IsBlittable(e)) return Fail(out why, "a byref of a type that is not blittable");
                    return new MParam(MK.Direct, [ValType.I32], t);
                }
            case TypeFlags.SzArray:
                {
                    var e = ((ArrayType)t).ElementType;
                    if (isReturn) return Fail(out why, "an array result");
                    if (!IsBlittable(e)) return Fail(out why, "an array of a type that is not blittable");
                    return new MParam(MK.Array, [ValType.I32], t);
                }
            case TypeFlags.Class when t.IsString:
                {
                    bool wide = native == NativeTypeKind.LPWStr || native == NativeTypeKind.Default && unicode;
                    if (native is not (NativeTypeKind.Default or NativeTypeKind.LPWStr or NativeTypeKind.LPStr or NativeTypeKind.LPUTF8Str)) return Fail(out why, $"a string as {native}");
                    return new MParam(wide ? MK.StringUtf16 : MK.StringUtf8, [ValType.I32], t);
                }
            case TypeFlags.ValueType:
                {
                    if (!IsBlittable(t)) return Fail(out why, "a structure that is not blittable");
                    int size = IlContext.InstanceSize((DefType)t);
                    if (size == 0) return Fail(out why, "an empty structure");
                    // (the wasm C ABI: a structure of one scalar, at any depth, goes as that scalar; any other by address)
                    if (SingleScalar(t) is { } s)
                    {
                        var vt = FunctionLowering.ValOf(Kinds.Of(s));
                        var load = s.Category switch
                        {
                            TypeFlags.SByte => WOp.I32Load8S, TypeFlags.Byte or TypeFlags.Boolean => WOp.I32Load8U, TypeFlags.Int16 => WOp.I32Load16S,
                            TypeFlags.UInt16 or TypeFlags.Char => WOp.I32Load16U, TypeFlags.Int64 or TypeFlags.UInt64 => WOp.I64Load, TypeFlags.Single => WOp.F32Load,
                            TypeFlags.Double => WOp.F64Load, _ => WOp.I32Load,
                        };
                        return new MParam(MK.StructScalar, [vt], t, Size: size, Scalar: vt, ScalarLoad: load);
                    }
                    return new MParam(MK.StructIndirect, isReturn ? [] : [ValType.I32], t, Size: size);
                }
            default:
                return Fail(out why, null);
        }
    }

    static MParam? Fail(out string? why, string? text) { why = text; return null; }

    /// <summary>A type the CLR passes to native code as it is (ECMA-335's blittable types: no bool, no char, no
    /// reference, a structure with sequential or explicit layout of blittable fields).</summary>
    static bool IsBlittable(TypeDesc t)
    {
        switch (t.Category)
        {
            case TypeFlags.SByte: case TypeFlags.Byte: case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.UInt32:
            case TypeFlags.Int64: case TypeFlags.UInt64: case TypeFlags.Single: case TypeFlags.Double: case TypeFlags.IntPtr: case TypeFlags.UIntPtr:
            case TypeFlags.Pointer: case TypeFlags.FunctionPointer: case TypeFlags.Enum:
                return true;
            case TypeFlags.ValueType:
                if (t is not MetadataType mt || mt.HasInstantiation || mt.IsAutoLayout) return false;
                return mt.GetFields().Where(f => !f.IsStatic).All(f => IsBlittable(f.FieldType));
            default:
                return false;
        }
    }

    /// <summary>The scalar a structure is when it holds exactly one (at any depth), or null.</summary>
    static TypeDesc? SingleScalar(TypeDesc t)
    {
        if (t.Category != TypeFlags.ValueType) return t.Category == TypeFlags.Enum ? t.UnderlyingType : t;
        var fs = ((MetadataType)t).GetFields().Where(f => !f.IsStatic).ToList();
        if (fs.Count != 1) return null;
        return SingleScalar(fs[0].FieldType);
    }

    WasmFunction EmitNativeStub(MethodDesc m, MarshalPlan plan, WasmFunction import, bool setLastError)
    {
        var f = Module.AddFunction("pinvoke " + m, Sig(m));
        var e = new Emitter(f);
        int nParams = m.Signature.Length;
        bool sret = plan.Return.Kind == MK.StructIndirect;
        // (the structure result's buffer: the managed signature's last parameter; the C ABI's first)
        int resultBuffer = sret ? nParams : -1;
        var temps = new List<(int local, MParam p)>();
        // the arguments, marshalled to locals first (a string's copy is freed after the call)
        var args = new List<int>();
        int savedSp = -1;
        for (int i = 0; i < nParams; i++)
        {
            var p = plan.Params[i];
            int l = e.AddLocal(p.Native.Length == 0 ? ValType.I32 : p.Native[0]);
            switch (p.Kind)
            {
                case MK.Direct: e.Get(i); break;
                case MK.Bool:
                    // (true is 1 as BOOL and as U1; VARIANT_BOOL's true is -1)
                    e.Get(i); if (p.BoolBytes == 2) { e.I32(0); e.Op(WOp.I32Ne); e.I32(-1); e.Op(WOp.I32Mul); } break;
                case MK.Char:
                    e.Get(i);
                    if (p.AnsiChar)
                    {
                        // (ANSI is UTF-8 here: a char past ASCII has no one-byte form and goes as '?', as the CLR's best fit does)
                        int c = e.AddLocal(ValType.I32);
                        e.Set(c); e.Get(c); e.I32(0x3F); e.Get(c); e.I32(0x80); e.Op(WOp.I32LtU); e.Op(WOp.Select);
                    }
                    break;
                case MK.StringUtf16:
                    {
                        // (pinned, as the CLR passes an [In] LPWStr: the address of the string's own chars, which end in
                        // a 0 char; null is a null pointer. No copy, nothing to free; the caller holds the string for the call)
                        e.Get(i); e.I32(StringCharsOffset); e.Op(WOp.I32Add); e.I32(0); e.Get(i); e.Op(WOp.Select);
                        break;
                    }
                case MK.StringUtf8:
                    {
                        // (a string of up to PInvokeStrings.StackChars chars into a buffer on the module's stack, as the
                        // CLR's stubs use a stack buffer for a short string; a longer one into Marshal.StringToCoTaskMemUTF8's
                        // block, freed after the call; null is a null pointer)
                        if (savedSp < 0) { savedSp = e.AddLocal(ValType.I32); e.GGet(StackPointer); e.Set(savedSp); }
                        int heap = e.AddLocal(ValType.I32), len = e.AddLocal(ValType.I32);
                        e.I32(0); e.Set(l);
                        e.Get(i);
                        e.If();
                        {
                            e.Get(i); e.Load(WOp.I32Load, StringLengthOffset); e.Set(len);
                            e.Get(len); e.I32(StackStringChars); e.Op(WOp.I32LeU);
                            e.If();
                            {
                                // ((len + 1) * 3 + 1 bytes, rounded up to 16)
                                e.GGet(StackPointer); e.Get(len); e.I32(3); e.Op(WOp.I32Mul); e.I32(4 + 15); e.Op(WOp.I32Add); e.I32(-16); e.Op(WOp.I32And); e.Op(WOp.I32Sub);
                                e.Tee(l); e.GSet(StackPointer);
                                e.Get(i); e.Get(l); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "PInvokeStrings", "Write")));
                            }
                            e.Else();
                            {
                                e.Get(i); e.Call(FunctionFor(CoreMethod("System.Runtime.InteropServices", "Marshal", "StringToCoTaskMemUTF8")));
                                e.Tee(l); e.Set(heap);
                            }
                            e.End();
                        }
                        e.End();
                        e.Get(l);
                        temps.Add((heap, p));
                        break;
                    }
                case MK.Array:
                    {
                        // (the address of the first element; null is a null pointer)
                        e.Get(i); e.Get(i); e.I32(ArrayDataOffset((ArrayType)p.Type)); e.Op(WOp.I32Add); e.Get(i); e.Op(WOp.I32Eqz); e.Op(WOp.Select);
                        // (select picks its first operand when the condition is non-zero: null -> the null itself)
                        break;
                    }
                case MK.StructScalar: e.Get(i); e.Load(p.ScalarLoad); break;
                case MK.StructIndirect:
                    {
                        // (by value: a copy the callee may change, on the module's stack)
                        if (savedSp < 0) { savedSp = e.AddLocal(ValType.I32); e.GGet(StackPointer); e.Set(savedSp); }
                        e.GGet(StackPointer); e.I32((p.Size + 15) / 16 * 16); e.Op(WOp.I32Sub); e.Tee(l); e.GSet(StackPointer);
                        e.Get(l); e.Get(i); e.I32(p.Size); e.Emit(WOp.MemoryCopy);
                        e.Get(l);
                        break;
                    }
            }
            e.Set(l);
            args.Add(l);
        }
        if (setLastError && TryCoreMethod("System.Runtime.InteropServices", "Marshal", "SetLastSystemError") is { } clear) { e.I32(0); e.Call(FunctionFor(clear)); }
        if (sret) e.Get(resultBuffer);
        foreach (var a in args) e.Get(a);
        e.Call(import);
        // the result back
        int result = -1;
        switch (plan.Return.Kind)
        {
            case MK.Bool:
                if (plan.Return.BoolBytes == 1) { e.I32(0xFF); e.Op(WOp.I32And); }
                else if (plan.Return.BoolBytes == 2) { e.I32(0xFFFF); e.Op(WOp.I32And); }
                e.I32(0); e.Op(WOp.I32Ne);
                break;
            case MK.Char: e.I32(0xFFFF); e.Op(WOp.I32And); break;
            case MK.StringUtf8:
            case MK.StringUtf16:
                {
                    // (the native text copied; the CLR frees the native buffer with the native allocator's free,
                    // which a side module's allocator does not share with the module: left to the library)
                    e.Call(FunctionFor(StringConverter(plan.Return.Kind == MK.StringUtf8 ? "PtrToStringUTF8" : "PtrToStringUni")));
                    break;
                }
            case MK.StructScalar:
                {
                    // (the scalar stored into the caller's buffer, the managed signature's last parameter)
                    result = e.AddLocal(plan.Return.Scalar);
                    e.Set(result);
                    e.Get(nParams); e.Get(result);
                    e.Store(plan.Return.ScalarLoad switch
                    {
                        WOp.I32Load8S or WOp.I32Load8U => WOp.I32Store8, WOp.I32Load16S or WOp.I32Load16U => WOp.I32Store16, WOp.I64Load => WOp.I64Store,
                        WOp.F32Load => WOp.F32Store, WOp.F64Load => WOp.F64Store, _ => WOp.I32Store,
                    });
                    break;
                }
        }
        bool hasResult = Sig(m).Results.Length > 0;
        if (temps.Count > 0 || savedSp >= 0)
        {
            int keep = -1;
            if (hasResult) { keep = e.AddLocal(Sig(m).Results[0]); e.Set(keep); }
            var free = CoreMethod("System.Runtime.InteropServices", "Marshal", "FreeCoTaskMem");
            foreach (var (l, _) in temps) { e.Get(l); e.If(); e.Get(l); e.Call(FunctionFor(free)); e.End(); }
            if (savedSp >= 0) { e.Get(savedSp); e.GSet(StackPointer); }
            if (hasResult) e.Get(keep);
        }
        if (setLastError && TryCoreMethod("System.Runtime.InteropServices", "Marshal", "SetLastPInvokeError") is { } set) { int keep2 = -1; if (hasResult) { keep2 = e.AddLocal(Sig(m).Results[0]); e.Set(keep2); } e.I32(0); e.Call(FunctionFor(set)); if (hasResult) e.Get(keep2); }
        return f;
    }

    /// <summary>The longest string a stub converts to UTF-8 on the module's stack (PInvokeStrings.StackChars).</summary>
    const int StackStringChars = 256;

    /// <summary>Where a string's chars start, and its length (String._firstChar, String._stringLength).</summary>
    int StringCharsOffset => IlContext.FieldOffset(((MetadataType)_ctx.GetWellKnownType(WellKnownType.String)).GetField("_firstChar"u8)!);
    int StringLengthOffset => IlContext.FieldOffset(((MetadataType)_ctx.GetWellKnownType(WellKnownType.String)).GetField("_stringLength"u8)!);

    /// <summary>Marshal.PtrToStringUTF8(IntPtr) or PtrToStringUni(IntPtr): the overload of one parameter.</summary>
    MethodDesc StringConverter(string name)
    {
        var t = _ctx.SystemModule.GetType(Encoding.UTF8.GetBytes("System.Runtime.InteropServices"), Encoding.UTF8.GetBytes("Marshal"));
        return t.GetMethods().First(x => x.GetName() == name && x.Signature.Length == 1);
    }

    // ------------------------------------------------------------------ the library's WASM

    /// <summary>What the host gives a library from the module itself (module "il2wasm"): the module's allocator, so
    /// a library's malloc is the one heap (the module owns the memory's growth; native/libc/ is the C side).</summary>
    static readonly HashSet<string> s_providedHost = ["alloc", "free"];

    static readonly HashSet<string> s_providedEnv = ["memory", "__memory_base", "__table_base", "__stack_pointer", "__indirect_function_table"];

    /// <summary>A side module's dylink.0 memory info, functions and imports; null when the file is not a side module.</summary>
    static WasmLibrary? ReadLibrary(string path)
    {
        byte[] b;
        try { b = File.ReadAllBytes(path); } catch (IOException) { return null; }
        if (b.Length < 8 || b[0] != 0 || b[1] != 0x61 || b[2] != 0x73 || b[3] != 0x6D) return null;
        var lib = new WasmLibrary { Name = System.IO.Path.GetFileNameWithoutExtension(path), Path = path };
        if (lib.Name.StartsWith("lib", StringComparison.Ordinal) && lib.Name.Length > 3) lib.Name = lib.Name[3..];
        int pos = 8;
        bool dylink = false;
        var types = new List<FuncType>();
        var funcTypes = new List<int>();
        int importedFuncs = 0;
        var exports = new List<(string name, int index)>();
        var exportNames = new HashSet<string>(StringComparer.Ordinal);
        var gotImports = new List<string>();
        uint U() { uint r = 0; int s = 0; while (true) { byte x = b[pos++]; r |= (uint)(x & 0x7F) << s; if ((x & 0x80) == 0) return r; s += 7; } }
        string Name() { int n = (int)U(); var s = Encoding.UTF8.GetString(b, pos, n); pos += n; return s; }
        void Limits() { byte flag = b[pos++]; U(); if ((flag & 1) != 0) U(); }
        ValType Val() => (ValType)b[pos++];
        while (pos < b.Length)
        {
            byte id = b[pos++];
            int size = (int)U();
            int end = pos + size;
            switch (id)
            {
                case 0:
                    {
                        var name = Name();
                        if (name == "dylink.0")
                        {
                            dylink = true;
                            while (pos < end)
                            {
                                byte sub = b[pos++]; int len = (int)U(); int subEnd = pos + len;
                                if (sub == 1) { lib.MemorySize = (int)U(); lib.MemoryAlign = (int)U(); lib.TableSize = (int)U(); U(); }
                                pos = subEnd;
                            }
                        }
                        break;
                    }
                case 1:
                    for (uint n = U(), i = 0; i < n; i++)
                    {
                        pos++; // 0x60
                        var ps = new ValType[U()]; for (int k = 0; k < ps.Length; k++) ps[k] = Val();
                        var rs = new ValType[U()]; for (int k = 0; k < rs.Length; k++) rs[k] = Val();
                        types.Add(new FuncType(ps, rs));
                    }
                    break;
                case 2:
                    for (uint n = U(), i = 0; i < n; i++)
                    {
                        var module = Name(); var field = Name(); byte kind = b[pos++];
                        switch (kind)
                        {
                            case 0: U(); importedFuncs++; break;
                            case 1: pos++; Limits(); break;
                            case 2: Limits(); break;
                            case 3: pos += 2; break;
                            case 4: pos++; U(); break;
                        }
                        bool ok = module == "env" && s_providedEnv.Contains(field) || module is "GOT.mem" or "GOT.func" || module == "il2wasm" && s_providedHost.Contains(field);
                        if (module is "GOT.mem" or "GOT.func") gotImports.Add(field);
                        if (!ok) lib.Unresolved.Add(module + "." + field);
                    }
                    break;
                case 3:
                    for (uint n = U(), i = 0; i < n; i++) funcTypes.Add((int)U());
                    break;
                case 7:
                    for (uint n = U(), i = 0; i < n; i++)
                    {
                        var name = Name(); byte kind = b[pos++]; int index = (int)U();
                        exportNames.Add(name);
                        if (kind == 0) exports.Add((name, index));
                    }
                    break;
            }
            pos = end;
        }
        if (!dylink) return null;
        // (an export's type: imported functions come first in the index space, and a side module imports none it
        // can resolve, so an exported import is not a definition of its own)
        foreach (var (name, index) in exports)
        {
            int local = index - importedFuncs;
            if (local >= 0 && local < funcTypes.Count) lib.Functions[name] = types[funcTypes[local]];
        }
        // (a GOT entry resolves to the library's own export of that name)
        foreach (var g in gotImports) if (!exportNames.Contains(g)) lib.Unresolved.Add("GOT." + g);
        return lib;
    }
}
