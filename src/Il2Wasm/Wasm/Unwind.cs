namespace Il2Wasm.Wasm;

/// <summary>
/// The release lists of the handlers that let an exception go on (section 5), for size: a handler that releases n
/// locals and rethrows, `local.get a1; call r … local.get an; call r; throw_ref` (the exception's exnref below them on
/// the stack), becomes `local.get a1 … local.get an; call rt.unwind<n>; unreachable`, one function per release
/// function and count that releases its arguments in the same order and rethrows. Two bytes fewer per local, less two;
/// only the path of an exception changes. IL2WASM_NO_UNWIND_HELPERS=1: off.
/// </summary>
static class Unwind
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_NO_UNWIND_HELPERS") == "1";
    const int MinReleases = 2, MaxReleases = 16;

    public static void Run(WasmModule m)
    {
        if (s_off) return;
        var helpers = new Dictionary<(WasmFunction release, int n), WasmFunction>();
        // (a helper where its uses save more than it costs: its body, about 4n + 4 bytes, and its type, n + 4)
        var uses = new Dictionary<(WasmFunction release, int n), int>();
        foreach (var f in m.Functions)
            if (!f.IsImport && f.ForwardTo == null)
                for (int t = 0; t < f.Body.Count; t++)
                    if (f.Body[t].Op == Op.ThrowRef && List(f.Body, t) is { n: >= MinReleases } l)
                        uses[(l.r!, l.n)] = uses.GetValueOrDefault((l.r!, l.n)) + 1;
        // (in the order of the functions, so that the helpers' order, and the module's bytes, are the same on each run)
        foreach (var f in m.Functions.ToList())
        {
            if (f.IsImport || f.ForwardTo != null || f.Body.Count == 0) continue;
            var b = f.Body;
            List<Instr>? o = null;
            int copied = 0;
            for (int t = 0; t < b.Count; t++)
            {
                if (b[t].Op != Op.ThrowRef) continue;
                var (r, n) = List(b, t);
                int k = t - 2 * n;
                if (n < MinReleases || uses[(r!, n)] * (2 * n - 2) <= 5 * n + 8) continue;
                if (!helpers.TryGetValue((r!, n), out var h)) helpers[(r!, n)] = h = Helper(m, r!, n);
                o ??= new List<Instr>(b.Count);
                for (int q = copied; q < k; q++) o.Add(b[q]);
                for (int q = 0; q < n; q++) o.Add(b[k + 2 * q]);
                o.Add(new Instr { Op = Op.Call, Ref = h, Pos = b[t].Pos, Inl = b[t].Inl });
                o.Add(new Instr { Op = Op.Unreachable, Pos = -1 });
                copied = t + 1;
            }
            if (o == null) continue;
            for (int q = copied; q < b.Count; q++) o.Add(b[q]);
            f.Body = o;
        }
    }

    /// <summary>The release function and the count of the `local.get x; call r` pairs right before a throw_ref at t.</summary>
    static (WasmFunction? r, int n) List(List<Instr> b, int t)
    {
        int k = t, n = 0;
        WasmFunction? r = null;
        while (k >= 2 && n < MaxReleases && b[k - 1].Op == Op.Call && b[k - 1].Ref is WasmFunction g && Rc.IsRelease(g)
               && g.Type.Params.Length == 1 && g.Type.Results.Length == 0 && (r == null || g == r) && b[k - 2].Op == Op.LocalGet)
        {
            r = g; n++; k -= 2;
        }
        return (r, n);
    }

    static WasmFunction Helper(WasmModule m, WasmFunction release, int n)
    {
        var ps = new ValType[n + 1];
        ps[0] = ValType.ExnRef;
        for (int i = 1; i <= n; i++) ps[i] = ValType.I32;
        var h = m.AddFunction($"rt.unwind{n} {release.Name}", new FuncType(ps, []));
        for (int i = 1; i <= n; i++)
        {
            h.Body.Add(new Instr { Op = Op.LocalGet, Imm = i, Pos = -1 });
            h.Body.Add(new Instr { Op = Op.Call, Ref = release, Pos = -1 });
        }
        h.Body.Add(new Instr { Op = Op.LocalGet, Imm = 0, Pos = -1 });
        h.Body.Add(new Instr { Op = Op.ThrowRef, Pos = -1 });
        return h;
    }
}
