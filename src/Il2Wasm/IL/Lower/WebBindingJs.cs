#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Il2Wasm.IL.Lower;

/// <summary>The binding backends a build can choose (CompileOptions.WebBinding, `il2wasm --web-binding`).</summary>
internal static class WebBindingBackends
{
    public static readonly string[] Names = ["js"];

    public static IWebBindingBackend? Make(string name) => name switch { "js" => new WebBindingJs(), _ => null };
}

// The JavaScript backend (docs/WEB-BINDINGS.md 2.1): every binding is an import of the module "web.glue", and
// web.glue.mjs, written beside the module and listed in il2wasm.hostimports, has one function per reached binding,
// made from its kind and plan, plus the helpers those functions use (string decoding and encoding over views of the
// memory, the handle table with its thread check and release, callbacks, promises) and nothing else. Deterministic: the
// functions in the order of their fields, names written as JSON string literals.
internal sealed class WebBindingJs : IWebBindingBackend
{
    public string Name => "js";
    public string ImportModule => "web.glue";
    const string File = "web.glue.mjs";

    public bool Accepts(WebBinding b, out string? why) { why = null; return true; }

    public void Prepare(WebBinding b, IlCompiler c)
    {
        b.Uses["error"] = c.WebErrorExport();
        bool handles = false, strIn = false, strOut = false;
        void Value(WebType t, bool toHost)
        {
            switch (t.Kind)
            {
                case WT.Handle: handles = true; break;
                case WT.String: if (toHost) strIn = true; else strOut = true; break;
                case WT.Delegate:
                    {
                        var cb = t.Callback!;
                        b.Uses["cb" + cb.Index] = c.WebCallbackExport(cb);
                        b.Uses["release_ref"] = c.WebReleaseRefExport();
                        foreach (var p in cb.Params) Value(p, false);
                        Value(cb.Result, true);
                        if (cb.Result.Kind == WT.String) b.Uses["release_ref"] = c.WebReleaseRefExport();
                        break;
                    }
                case WT.Task:
                    b.Uses["resolve:" + t.Inner!.Code] = c.WebResolveExport(t.Inner);
                    b.Uses["reject"] = c.WebRejectExport();
                    Value(t.Inner, false);
                    break;
            }
        }
        foreach (var p in b.Params) Value(p, true);
        Value(b.Result, false);
        if (handles) b.Uses["thread"] = c.WebThreadExport();
        // (an error's message is a string made in the module)
        strOut = true;
        if (strOut) b.Uses["string"] = c.WebStringExport();
        _ = strIn;
    }

    public IEnumerable<(string Module, string File, byte[] Content)> HostFiles(IReadOnlyList<WebBinding> bindings, WebLayout layout)
    {
        yield return (ImportModule, File, Encoding.UTF8.GetBytes(Glue(bindings, layout)));
    }

    // ------------------------------------------------------------------ the glue

    static string Lit(string s) => JsonSerializer.Serialize(s);

    static bool IsIdentifier(string s)
    {
        if (s.Length == 0 || !(char.IsAsciiLetter(s[0]) || s[0] is '_' or '$')) return false;
        foreach (var ch in s) if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '$')) return false;
        return true;
    }

    /// <summary>A property access: `.name` or `["name"]`.</summary>
    static string Prop(string name) => IsIdentifier(name) ? "." + name : "[" + Lit(name) + "]";

    /// <summary>A name of the global scope, dotted: `globalThis.a.b`.</summary>
    static string Global(string path) => "globalThis" + string.Concat(path.Split('.').Select(Prop));

    static readonly HashSet<string> s_reserved = ["break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum", "export", "extends", "false", "finally", "for", "function", "if", "import", "in", "instanceof", "new", "null", "return", "super", "switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "yield", "let", "static", "implements", "interface", "package", "private", "protected", "public", "await", "arguments", "eval"];

    static string TypedArray(char e) => e switch
    {
        'a' => "Int8Array", 'A' => "Uint8Array", 's' => "Int16Array", 'S' => "Uint16Array", 'i' => "Int32Array", 'I' => "Uint32Array",
        'l' => "BigInt64Array", 'L' => "BigUint64Array", 'f' => "Float32Array", _ => "Float64Array",
    };

    sealed class Needs
    {
        public bool Str, MStr, Handles, Ids, Big, Promise, Span;
        public readonly SortedDictionary<int, WebCallback> Callbacks = new();
        public readonly SortedDictionary<string, (WebType Inner, string Export)> Resolvers = new(StringComparer.Ordinal);
        public readonly List<(string Name, WebBinding B)> Bodies = [];
    }

    /// <summary>A wasm value v (the import's parameter) as the host value it is.</summary>
    static string ToHost(WebType t, string v, string? len, Needs n)
    {
        switch (t.Kind)
        {
            case WT.I32: return t.Letter == 'u' ? $"({v} >>> 0)" : v;
            case WT.I64: n.Big = true; return t.Letter == 'k' ? $"Number(BigInt.asUintN(64, {v}))" : $"Number({v})";
            case WT.Bool: return $"({v} !== 0)";
            case WT.String: n.Str = true; return $"str({v})";
            case WT.Handle: n.Handles = true; return $"obj({v})";
            case WT.Span: return $"s{v}";
            case WT.Delegate: n.Callbacks[t.Callback!.Index] = t.Callback; return $"fn({v}, mk{t.Callback.Index})";
            default: return v;
        }
    }

    /// <summary>A host value r as the wasm value it crosses as (a result to the module).</summary>
    static string ToModule(WebType t, string r, bool identity, Needs n)
    {
        switch (t.Kind)
        {
            case WT.I64: n.Big = true; return $"big({r})";
            case WT.Bool: return $"({r} ? 1 : 0)";
            case WT.String: n.MStr = true; return $"mstr({r})";
            case WT.Handle: n.Handles = true; if (identity) n.Ids = true; return identity ? $"handleId({r})" : $"handle({r})";
            case WT.Task:
                {
                    n.Promise = true;
                    ToModule(t.Inner!, "r", false, n);
                    var key = t.Inner!.Code;
                    return $"promise({r}, settle_{Sanitize(key)})";
                }
            default: return r;
        }
    }

    static string Sanitize(string code) => string.Concat(code.Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch.ToString() : "_" + ((int)ch).ToString("x")));

    static string Glue(IReadOnlyList<WebBinding> bindings, WebLayout layout)
    {
        var n = new Needs();
        var fns = new StringBuilder();
        int bodies = 0;
        foreach (var b in bindings)
        {
            // the parameters: one or two wasm values each (a span's address and length)
            var ps = new List<string>();
            var args = new List<string>();
            for (int i = 0; i < b.Params.Length; i++)
            {
                var t = b.Params[i];
                string v = "p" + i, len = "p" + i + "n";
                ps.Add(v);
                if (t.Kind == WT.Span) ps.Add(len);
                args.Add(ToHost(t, v, len, n));
            }
            string call;
            switch (b.Kind)
            {
                case WebKind.Method: call = $"{args[0]}{Prop(b.Member)}({string.Join(", ", args.Skip(1))})"; break;
                case WebKind.Getter: call = $"{args[0]}{Prop(b.Member)}"; break;
                case WebKind.Setter: call = $"{args[0]}{Prop(b.Member)} = {args[1]}"; break;
                case WebKind.Constructor: call = $"new ({Global(b.Interface)})({string.Join(", ", args)})"; break;
                case WebKind.StaticMethod: call = $"{Global(b.Interface)}{Prop(b.Member)}({string.Join(", ", args)})"; break;
                case WebKind.StaticGetter: call = $"{Global(b.Interface)}{Prop(b.Member)}"; break;
                case WebKind.StaticSetter: call = $"{Global(b.Interface)}{Prop(b.Member)} = {args[0]}"; break;
                case WebKind.Release: n.Handles = true; call = $"release(p0)"; break;
                default:
                    {
                        var name = "body" + bodies++;
                        n.Bodies.Add((name, b));
                        call = $"{name}({string.Join(", ", args)})";
                        break;
                    }
            }
            fns.Append("    ").Append(Lit(b.Field)).Append(": (").Append(string.Join(", ", ps)).Append(") => {\n");
            // (a span: a view of the module's memory, or a copy of it; a copy of a span the host may write goes back after the call)
            var back = new List<string>();
            for (int i = 0; i < b.Params.Length; i++)
            {
                var t = b.Params[i];
                if (t.Kind != WT.Span) continue;
                if (!b.AllowShared) n.Span = true;
                if (b.AllowShared) { fns.Append($"      const sp{i} = new {TypedArray(t.Letter)}(memory.buffer, p{i}, p{i}n);\n"); continue; } // ([AllowShared]: a view, never a copy)
                fns.Append($"      const sp{i} = span({TypedArray(t.Letter)}, p{i}, p{i}n);\n");
                if (!t.IsReadOnly) back.Add($"back({TypedArray(t.Letter)}, p{i}, p{i}n, sp{i});");
            }
            fns.Append("      try {\n");
            if (b.Result.Kind == WT.Void || b.Kind is WebKind.Setter or WebKind.StaticSetter) fns.Append("        ").Append(call).Append(";\n");
            else fns.Append("        const r = ").Append(call).Append(";\n        return ").Append(ToModule(b.Result, "r", b.Identity, n)).Append(";\n");
            fns.Append("      } catch (e) { throw failure(e); }");
            if (back.Count > 0) fns.Append(" finally { ").Append(string.Join(" ", back)).Append(" }");
            fns.Append("\n");
            fns.Append("    },\n");
            foreach (var (k, v) in b.Uses.Where(u => u.Key.StartsWith("resolve:", StringComparison.Ordinal))) n.Resolvers[k["resolve:".Length..]] = (FindInner(b.Result, k["resolve:".Length..])!, v);
        }
        // (the callbacks' own values)
        foreach (var cb in n.Callbacks.Values.ToList())
        {
            foreach (var p in cb.Params) ToModule(p, "a", false, n);
            ToHost(cb.Result, "r", null, n);
        }

        var g = new StringBuilder();
        g.Append("// web.glue.mjs: the host side of this module's Web API bindings, generated by il2wasm's JavaScript binding backend\n");
        g.Append("// (docs/WEB-BINDINGS.md). One function per binding the program reaches, imported as module \"web.glue\". Do not edit.\n");
        g.Append("export default function ({ memory, exports }) {\n");
        g.Append("  let X = null;\n  const x = () => X ?? (X = exports());\n");
        g.Append("  const failure = (e) => e instanceof WebAssembly.Exception ? e : thrown(1, e instanceof Error ? `${e.name}: ${e.message}` : String(e));\n");
        g.Append("  const thrown = (kind, message) => new WebAssembly.Exception(x().il2wasm_exception, [x().il2wasm_web_error(kind, mstr(message))]);\n");
        n.MStr = true;
        if (n.Str || n.MStr)
        {
            g.Append("  let u16 = new Uint16Array(memory.buffer), i32 = new Int32Array(memory.buffer);\n");
            g.Append("  const views = () => { u16 = new Uint16Array(memory.buffer); i32 = new Int32Array(memory.buffer); };\n");
        }
        if (n.Str)
        {
            g.Append($"  // a string of the module: its length at {layout.StringLength}, its UTF-16 chars at {layout.StringChars}, read in place\n");
            g.Append("  const str = (p) => {\n");
            g.Append("    if (p === 0) return null;\n");
            g.Append($"    if (p + {layout.StringChars} > i32.byteLength) views();\n");
            g.Append($"    const n = i32[(p + {layout.StringLength}) >> 2], a = (p + {layout.StringChars}) >> 1;\n");
            g.Append("    if (a + n > u16.length) views();\n");
            g.Append("    let s = '', i = 0;\n");
            g.Append("    if (n <= 64) {\n");
            g.Append("      for (; i + 8 <= n; i += 8) s += String.fromCharCode(u16[a + i], u16[a + i + 1], u16[a + i + 2], u16[a + i + 3], u16[a + i + 4], u16[a + i + 5], u16[a + i + 6], u16[a + i + 7]);\n");
            g.Append("      for (; i < n; i++) s += String.fromCharCode(u16[a + i]);\n");
            g.Append("      return s;\n");
            g.Append("    }\n");
            g.Append("    for (; i < n; i += 4096) s += String.fromCharCode.apply(null, u16.subarray(a + i, a + Math.min(n, i + 4096)));\n");
            g.Append("    return s;\n");
            g.Append("  };\n");
        }
        if (n.MStr)
        {
            g.Append("  // a new string of the module with the chars of s (null for null and undefined)\n");
            g.Append("  const mstr = (s) => {\n");
            g.Append("    if (s == null) return 0;\n");
            g.Append("    if (typeof s !== 'string') s = String(s);\n");
            g.Append("    const n = s.length, p = x().il2wasm_web_string(n);\n");
            g.Append("    if (n === 0) return p;\n");
            g.Append($"    const a = (p + {layout.StringChars}) >> 1;\n");
            g.Append("    if (a + n > u16.length) views();\n");
            g.Append("    for (let i = 0; i < n; i++) u16[a + i] = s.charCodeAt(i);\n");
            g.Append("    return p;\n");
            g.Append("  };\n");
        }
        if (n.Span)
        {
            g.Append("  // a span of the module's memory: a view of it, or a copy when the memory is shared (most Web APIs refuse a view of\n");
            g.Append("  // shared memory); a copy the host may have written goes back after the call (a span lives only for the call)\n");
            g.Append("  const shared = typeof SharedArrayBuffer === 'function' && memory.buffer instanceof SharedArrayBuffer;\n");
            g.Append("  const span = (T, p, n) => shared ? new T(memory.buffer, p, n).slice() : new T(memory.buffer, p, n);\n");
            g.Append("  const back = (T, p, n, c) => { if (shared) new T(memory.buffer, p, n).set(c); };\n");
        }
        if (n.Big) g.Append("  const big = (v) => { const d = Number(v); return Number.isFinite(d) ? BigInt.asIntN(64, BigInt(Math.trunc(d))) : 0n; };\n");
        if (n.Handles)
        {
            g.Append("  // the handle table: slot | the thread's id << 24; a slot holds an object and its count of holders\n");
            g.Append("  const objs = [undefined], refs = [0], free = [];\n");
            g.Append("  let T = -1;\n");
            g.Append("  const tag = () => T >= 0 ? T : (T = (x().il2wasm_web_thread() & 0x7f) << 24);\n");
            g.Append("  const handle = (v) => {\n");
            g.Append("    if (v == null) return 0;\n");
            g.Append("    let s = free.pop();\n");
            g.Append("    if (s === undefined) { s = objs.length; objs.push(v); refs.push(1); } else { objs[s] = v; refs[s] = 1; }\n");
            g.Append("    return s | tag();\n");
            g.Append("  };\n");
            g.Append("  const owner = (h) => { if ((h & 0x7f000000) !== tag()) throw thrown(0, `The JSHandle belongs to thread ${h >>> 24}; it was used on thread ${tag() >>> 24}.`); return h & 0xffffff; };\n");
            g.Append("  const obj = (h) => h === 0 ? null : objs[owner(h)];\n");
            g.Append("  const release = (h) => {\n");
            g.Append("    if (h === 0) return;\n");
            g.Append("    const s = owner(h);\n");
            g.Append("    if (refs[s] <= 0 || --refs[s] > 0) return;\n");
            if (n.Ids) g.Append("    const o = objs[s];\n    if (o !== null && (typeof o === 'object' || typeof o === 'function') && ids.get(o) === s) ids.delete(o);\n");
            g.Append("    objs[s] = undefined;\n");
            g.Append("    free.push(s);\n");
            g.Append("  };\n");
            if (n.Ids)
            {
                g.Append("  // identity: the same object, the same slot while one is held (each holder releases once)\n");
                g.Append("  const ids = new WeakMap();\n");
                g.Append("  const handleId = (v) => {\n");
                g.Append("    if (v == null) return 0;\n");
                g.Append("    if (typeof v !== 'object' && typeof v !== 'function') return handle(v);\n");
                g.Append("    const s = ids.get(v);\n");
                g.Append("    if (s !== undefined) { refs[s]++; return s | tag(); }\n");
                g.Append("    const h = handle(v);\n");
                g.Append("    ids.set(v, h & 0xffffff);\n");
                g.Append("    return h;\n");
                g.Append("  };\n");
            }
        }
        if (n.Callbacks.Count > 0)
        {
            g.Append("  // callbacks: one function per delegate, the delegate kept alive by the module until the function is collected\n");
            g.Append("  const fns = new Map();\n");
            g.Append("  const gone = new FinalizationRegistry((t) => { if (fns.get(t.p) === t.r) fns.delete(t.p); x().il2wasm_web_release_ref(t.p); });\n");
            g.Append("  const fn = (p, make) => {\n");
            g.Append("    if (p === 0) return null;\n");
            g.Append("    const had = fns.get(p)?.deref();\n");
            g.Append("    if (had !== undefined) { x().il2wasm_web_release_ref(p); return had; }\n");
            g.Append("    const f = make(p), r = new WeakRef(f);\n");
            g.Append("    fns.set(p, r);\n");
            g.Append("    gone.register(f, { p, r });\n");
            g.Append("    return f;\n");
            g.Append("  };\n");
            foreach (var cb in n.Callbacks.Values)
            {
                var ps = Enumerable.Range(0, cb.Params.Length).Select(i => "a" + i).ToList();
                var args = cb.Params.Select((p, i) => ToModule(p, "a" + i, false, n));
                var callExpr = $"x().{cb.Export}({string.Join(", ", new[] { "p" }.Concat(args))})";
                g.Append($"  // {cb.Delegate}\n");
                g.Append($"  const mk{cb.Index} = (p) => function ({string.Join(", ", ps)}) {{\n");
                switch (cb.Result.Kind)
                {
                    case WT.Void: g.Append($"    {callExpr};\n"); break;
                    case WT.String: g.Append($"    const r = {callExpr};\n    const s = str(r);\n    x().il2wasm_web_release_ref(r);\n    return s;\n"); break;
                    default: g.Append($"    return {ToHost(cb.Result, callExpr, null, n)};\n"); break;
                }
                g.Append("  };\n");
            }
        }
        if (n.Promise)
        {
            g.Append("  // promises: an id per promise; the module tracks it as a task until it settles\n");
            g.Append("  let next = 1;\n");
            g.Append("  const promise = (v, settle) => {\n");
            g.Append("    const id = next++;\n");
            g.Append("    Promise.resolve(v).then((r) => settle(id, r), (e) => x().il2wasm_web_reject(id, x().il2wasm_web_error(1, mstr(e instanceof Error ? `${e.name}: ${e.message}` : String(e)))));\n");
            g.Append("    return id;\n");
            g.Append("  };\n");
            foreach (var (code, (inner, export)) in n.Resolvers)
            {
                if (inner.Kind == WT.Void) g.Append($"  const settle_{Sanitize(code)} = (id) => x().{export}(id);\n");
                else g.Append($"  const settle_{Sanitize(code)} = (id, r) => x().{export}(id, {ToModule(inner, "r", false, n)});\n");
            }
        }
        foreach (var (name, b) in n.Bodies)
        {
            var names = b.ParamNames.Select((p, i) => IsIdentifier(p) && !s_reserved.Contains(p) ? p : "$" + i);
            g.Append($"  // [JSBody] of {b.Method}\n");
            g.Append($"  function {name}({string.Join(", ", names)}) {{\n    {b.Body}\n  }}\n");
        }
        g.Append("  return {\n");
        g.Append(fns);
        g.Append("  };\n");
        g.Append("}\n");
        return g.ToString();
    }

    static WebType? FindInner(WebType t, string code) => t.Kind == WT.Task && t.Inner!.Code == code ? t.Inner : null;
}
