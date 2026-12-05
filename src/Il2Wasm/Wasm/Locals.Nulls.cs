namespace Il2Wasm.Wasm;

static partial class Locals
{
    static readonly bool s_noNullLocals = Environment.GetEnvironmentVariable("IL2WASM_NO_NULL_LOCALS") == "1";

    /// <summary>
    /// Releases of a local that holds zero, for size (section 5). A forward pass over the function's control flow
    /// (branches, loops, and the edges an exception takes to a try_table's catch) finds where each i32 local is zero on
    /// every path: a local is zero at the entry, after `i32.const 0; local.set`, and on the arm of a test of it for null
    /// (`local.get x; if`, `x; i32.eqz; if`, `x; i32.const 0; i32.eq; br_if`, ...) that is taken when it is. There
    /// `local.get x; call rt.release` (a release of null does nothing) and `i32.const 0; local.set x` (it holds zero
    /// already) go. The handler that releases a function's counts when an exception leaves it names every local that
    /// can hold one; a local that holds zero at each instruction an exception can come out of loses its release there,
    /// and then the zero stored into it after its release in the body is read by nothing and goes too (Run).
    /// IL2WASM_NO_NULL_LOCALS=1: off.
    /// </summary>
    public static bool NullReleases(WasmFunction f)
    {
        if (s_noNullLocals || f.IsImport || f.Body.Count == 0) return false;
        var b = f.Body;
        bool hasRelease = false;
        foreach (var ins in b) if (ins.Op == Op.Call && ins.Ref is WasmFunction g && Rc.IsRelease(g)) { hasRelease = true; break; }
        if (!hasRelease) return false;
        int n = b.Count;
        int np = f.Type.Params.Length, nl = np + f.Locals.Count;
        var fl = Analyze(f);
        int w = fl.Words;
        // maybe[i]: the locals that may be non-zero before instruction i (null: not reached yet)
        var maybe = new ulong[n + 1][];
        var entry = new ulong[w];
        for (int x = 0; x < np; x++) Set(entry, x);
        maybe[0] = entry;
        var work = new Stack<int>();
        var queued = new bool[n + 1];
        work.Push(0); queued[0] = true;
        var tmp = new ulong[w];
        bool Join(int s, ulong[] st)
        {
            if (s > n) s = n;
            if (maybe[s] == null) { maybe[s] = (ulong[])st.Clone(); return true; }
            bool ch = false;
            var m = maybe[s];
            for (int k = 0; k < w; k++) { ulong v = m[k] | st[k]; if (v != m[k]) { m[k] = v; ch = true; } }
            return ch;
        }
        void Flow(int s, ulong[] st) { if (Join(s, st) && !queued[Math.Min(s, n)]) { queued[Math.Min(s, n)] = true; work.Push(Math.Min(s, n)); } }
        while (work.Count > 0)
        {
            int i = work.Pop();
            queued[i] = false;
            if (i >= n) continue;
            var ins = b[i];
            var st = maybe[i];
            // (an exception leaves before the instruction's own store)
            foreach (var s in fl.Exc[i]) Flow(s, st);
            st.CopyTo(tmp, 0);
            if (ins.Op is Op.LocalSet or Op.LocalTee && ins.Imm < nl)
            {
                bool zero = i > 0 && b[i - 1].Op == Op.I32Const && b[i - 1].Imm == 0 && b[i - 1].Ref == null;
                if (zero) Clear(tmp, (int)ins.Imm); else Set(tmp, (int)ins.Imm);
            }
            // (a test of a local for null: on the arm where it is null, it is zero)
            int zeroLocal = -1; bool zeroWhenTrue = false;
            if (ins.Op is Op.If or Op.BrIf) (zeroLocal, zeroWhenTrue) = NullTest(b, i, nl);
            var succ = fl.Succ[i];
            for (int k = 0; k < succ.Count; k++)
            {
                int s = succ[k];
                if (zeroLocal >= 0)
                {
                    // If: succ[0] the then arm (condition true), succ[1] the else arm or the end; BrIf: succ[0] the
                    // fall-through (false), succ[1] the target (true)
                    bool isTrue = ins.Op == Op.If ? k == 0 : k == 1;
                    if (isTrue == zeroWhenTrue)
                    {
                        var t2 = (ulong[])tmp.Clone();
                        Clear(t2, zeroLocal);
                        Flow(s, t2);
                        continue;
                    }
                }
                Flow(s, tmp);
            }
        }
        // the rewrite
        var del = new bool[n];
        bool any = false;
        for (int i = 0; i + 1 < n; i++)
        {
            if (maybe[i] == null) continue;
            var a = b[i]; var c = b[i + 1];
            if (a.Op == Op.LocalGet && a.Imm < nl && c.Op == Op.Call && c.Ref is WasmFunction g && Rc.IsRelease(g) && !Has(maybe[i], (int)a.Imm))
            { del[i] = del[i + 1] = true; any = true; i++; continue; }
            if (a.Op == Op.I32Const && a.Imm == 0 && a.Ref == null && c.Op == Op.LocalSet && c.Imm < nl && maybe[i + 1] != null && !Has(maybe[i + 1], (int)c.Imm))
            { del[i] = del[i + 1] = true; any = true; i++; continue; }
        }
        if (!any) return false;
        int wpos = 0;
        for (int i = 0; i < n; i++) if (!del[i]) b[wpos++] = b[i];
        b.RemoveRange(wpos, n - wpos);
        return true;
    }

    /// <summary>The local an `if` or `br_if` at i tests for null, and whether the condition is true when it is null.</summary>
    static (int local, bool zeroWhenTrue) NullTest(List<Instr> b, int i, int nl)
    {
        static bool IsLocal(in Instr x, int nl) => x.Op is Op.LocalGet or Op.LocalTee && x.Imm < nl;
        // x; if  (true when non-zero)
        if (i >= 1 && IsLocal(b[i - 1], nl)) return ((int)b[i - 1].Imm, false);
        // x; i32.eqz; if
        if (i >= 2 && b[i - 1].Op == Op.I32Eqz && IsLocal(b[i - 2], nl)) return ((int)b[i - 2].Imm, true);
        // x; i32.const 0; i32.eq / i32.ne; if
        if (i >= 3 && b[i - 1].Op is Op.I32Eq or Op.I32Ne && b[i - 2].Op == Op.I32Const && b[i - 2].Imm == 0 && b[i - 2].Ref == null && IsLocal(b[i - 3], nl))
            return ((int)b[i - 3].Imm, b[i - 1].Op == Op.I32Eq);
        return (-1, false);
    }
}
