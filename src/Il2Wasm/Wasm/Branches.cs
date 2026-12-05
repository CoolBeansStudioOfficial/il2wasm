namespace Il2Wasm.Wasm;

/// <summary>
/// Branch and block tidying on the final bodies (section 5), for size; each rewrite has the same meaning:
/// - code after an unconditional transfer (a `br` after a thrower's `unreachable`, which NoReturn adds late) goes;
/// - a `br` to the point the code falls through to anyway (only ends and `else` arms between it and its target's end,
///   nothing extra on the stack) goes;
/// - an `if` with an empty arm: `if else B end` is `if B end` on the negated condition (a compare flipped, an `i32.eqz`
///   taken off or put on), `if B else end` loses its `else`, `if else end` is a `drop`;
/// - an `if` whose then arm is only `br d`: `if br d end` is `br_if d-1`, and `if br d else B end` is `br_if d-1; B`;
/// - a block no branch targets is its body.
/// The lowering writes these shapes for IL's branches (`if (x == null) throw ...` is `block; x; if; br 1; else; throw;
/// unreachable; br 1; end; end`); together they were about a twentieth of the code. IL2WASM_NO_BRANCH_TIDY=1: off.
/// </summary>
static class Branches
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_BRANCH_TIDY") == "1";
    /// <summary>IL2WASM_BRANCH_TIDY_PARTS (a measurement aid, default 15): which rewrites run, by bit: 1 the branches to
    /// the fall-through, 2 the ifs with an empty arm, 4 the br_ifs, 8 the blocks no branch targets.</summary>
    static readonly int s_parts = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_BRANCH_TIDY_PARTS"), out var bp) ? bp : 15;

    public static void Run(WasmFunction f)
    {
        if (Off || f.IsImport || f.Body.Count == 0) return;
        for (int round = 0; round < 8; round++)
        {
            bool swept = SweepDead(f.Body);
            if (!s_noDeadEnds && DeadEnds(f.Body)) swept = true;
            if (!Round(f) && !swept) break;
        }
    }

    /// <summary>Removes the instructions after an unconditional transfer up to the end (or `else`) of their construct.</summary>
    public static bool SweepDead(List<Instr> b)
    {
        int w = 0;
        int n = b.Count;
        for (int i = 0; i < n; i++)
        {
            var ins = b[i];
            b[w++] = ins;
            if (ins.Op is Op.Br or Op.Return or Op.Unreachable or Op.Throw or Op.ThrowRef or Op.BrTable)
            {
                int depth = 0; int j = i + 1;
                for (; j < n; j++)
                {
                    var o = b[j].Op;
                    if (o is Op.Block or Op.Loop or Op.If or Op.TryTable) depth++;
                    else if (o == Op.End) { if (depth == 0) break; depth--; }
                    else if (o == Op.Else && depth == 0) break;
                }
                i = j - 1;
            }
        }
        if (w == n) return false;
        b.RemoveRange(w, n - w);
        return true;
    }

    static readonly bool s_noDeadEnds = Environment.GetEnvironmentVariable("IL2WASM_NO_DEAD_ENDS") == "1";

    /// <summary>The code after a construct whose end nothing reaches (its body ends in a transfer, an if's both arms do,
    /// and no branch targets it: `if … return else … return end; br 1`) goes up to the end (or `else`) of the construct
    /// around it, one `unreachable` in its place: the stack there is the one the construct's type says, which what follows
    /// may not consume as written.</summary>
    static bool DeadEnds(List<Instr> b)
    {
        int n = b.Count;
        var targeted = new bool[n];
        var ctl = new List<int>();
        bool anyEnd = false;
        for (int i = 0; i < n; i++)
        {
            var ins = b[i];
            void Mark(long depth) { int k = ctl.Count - 1 - (int)depth; if (k >= 0) targeted[ctl[k]] = true; }
            switch (ins.Op)
            {
                case Op.TryTable:
                    foreach (var c in ((TryTableInfo)ins.Ref!).Catches) Mark(c.Label);
                    ctl.Add(i);
                    break;
                case Op.Block: case Op.Loop: case Op.If: ctl.Add(i); break;
                case Op.End: if (ctl.Count > 0) ctl.RemoveAt(ctl.Count - 1); break;
                case Op.Br: case Op.BrIf: Mark(ins.Imm); break;
                case Op.BrTable: foreach (var d in (int[])ins.Ref!) Mark(d); Mark(ins.Imm); break;
                case Op.Return: case Op.Unreachable: case Op.Throw: case Op.ThrowRef: anyEnd = true; break;
            }
        }
        if (!anyEnd) return false;
        var st = new Stack<(int open, bool deadAtOpen, bool thenFalls, bool hasElse)>();
        bool unreach = false, changed = false;
        var o = new List<Instr>(n);
        for (int i = 0; i < n; i++)
        {
            var ins = b[i];
            o.Add(ins);
            switch (ins.Op)
            {
                case Op.Block: case Op.Loop: case Op.If: case Op.TryTable: st.Push((i, unreach, false, false)); break;
                case Op.Else:
                    {
                        var t = st.Pop();
                        st.Push((t.open, t.deadAtOpen, !unreach, true));
                        unreach = t.deadAtOpen;
                        break;
                    }
                case Op.End:
                    {
                        if (st.Count == 0) break;
                        var t = st.Pop();
                        var op = b[t.open].Op;
                        bool reach = !t.deadAtOpen && (targeted[t.open] && op != Op.Loop || !unreach || op == Op.If && (!t.hasElse || t.thenFalls));
                        unreach = !reach;
                        if (reach || t.deadAtOpen) break;
                        // (newly dead: what follows, to the end or else of the construct around it)
                        int depth = 0, j = i + 1;
                        for (; j < n; j++)
                        {
                            var oj = b[j].Op;
                            if (oj is Op.Block or Op.Loop or Op.If or Op.TryTable) depth++;
                            else if (oj == Op.End) { if (depth == 0) break; depth--; }
                            else if (oj == Op.Else && depth == 0) break;
                        }
                        if (j == i + 1 || j == i + 2 && b[i + 1].Op == Op.Unreachable) break;
                        o.Add(new Instr { Op = Op.Unreachable, Pos = -1 });
                        changed = true;
                        i = j - 1;
                        break;
                    }
                case Op.Br: case Op.BrTable: case Op.Return: case Op.Unreachable: case Op.Throw: case Op.ThrowRef: unreach = true; break;
            }
        }
        if (!changed) return false;
        b.Clear(); b.AddRange(o);
        return true;
    }

    static (int p, int r) Sig(object? bt) => bt switch
    {
        null => (0, 0),
        ValType => (0, 1),
        FuncType ft => (ft.Params.Length, ft.Results.Length),
        _ => (-1, -1),
    };

    static object? BlockTypeOf(in Instr ins) => ins.Op == Op.TryTable ? ((TryTableInfo)ins.Ref!).BlockType : ins.Ref;

    /// <summary>One analysis and one rewrite: false when nothing changed (or the body has an instruction the stack
    /// heights are not modelled for).</summary>
    static bool Round(WasmFunction f)
    {
        var b = f.Body;
        int n = b.Count;
        // structure: each construct's end and else; frames numbered by their opening instruction (-1: the function)
        var match = new int[n]; var elseOf = new int[n]; var parent = new int[n];
        Array.Fill(match, -1); Array.Fill(elseOf, -1);
        // for each branch-like instruction, its target frames (an opening index or -1); for a try_table, its catches'
        var target = new int[n][];
        var heightAt = new int[n];   // the operand stack's height before the instruction (-1: unknown, unreachable)
        var frameHeight = new int[n];
        var targeted = new bool[n];
        var ctl = new List<int>();
        int h = 0; bool unreach = false;
        int Resolve(int depth, int below)
        {
            int k = below - 1 - depth;
            return k < 0 ? -1 : ctl[k];
        }
        for (int i = 0; i < n; i++)
        {
            var ins = b[i];
            heightAt[i] = unreach ? -1 : h;
            parent[i] = ctl.Count > 0 ? ctl[^1] : -1;
            switch (ins.Op)
            {
                case Op.Block: case Op.Loop: case Op.If: case Op.TryTable:
                    {
                        var (p, r) = Sig(BlockTypeOf(ins));
                        if (p < 0) return false;
                        if (ins.Op == Op.If && !unreach) h--;
                        if (ins.Op == Op.TryTable)
                        {
                            var cs = ((TryTableInfo)ins.Ref!).Catches;
                            var t = new int[cs.Count];
                            for (int k = 0; k < cs.Count; k++) { t[k] = Resolve(cs[k].Label, ctl.Count); }
                            target[i] = t;
                        }
                        frameHeight[i] = unreach ? -1 : h - p;
                        ctl.Add(i);
                        break;
                    }
                case Op.Else:
                    {
                        int o = ctl[^1];
                        elseOf[o] = i;
                        var (p, _) = Sig(b[o].Ref);
                        unreach = frameHeight[o] < 0;
                        h = unreach ? 0 : frameHeight[o] + p;
                        break;
                    }
                case Op.End:
                    {
                        if (ctl.Count == 0) { if (i != n - 1) return false; break; }
                        int o = ctl[^1];
                        ctl.RemoveAt(ctl.Count - 1);
                        match[o] = i;
                        if (elseOf[o] >= 0) match[elseOf[o]] = i;
                        var (_, r) = Sig(BlockTypeOf(b[o]));
                        unreach = frameHeight[o] < 0;
                        h = unreach ? 0 : frameHeight[o] + r;
                        break;
                    }
                case Op.Br: target[i] = [Resolve((int)ins.Imm, ctl.Count)]; unreach = true; break;
                case Op.BrIf: target[i] = [Resolve((int)ins.Imm, ctl.Count)]; if (!unreach) h--; break;
                case Op.BrTable:
                    {
                        var ds = (int[])ins.Ref!;
                        var t = new int[ds.Length + 1];
                        for (int k = 0; k < ds.Length; k++) t[k] = Resolve(ds[k], ctl.Count);
                        t[ds.Length] = Resolve((int)ins.Imm, ctl.Count);
                        target[i] = t;
                        unreach = true;
                        break;
                    }
                case Op.Return: case Op.Unreachable: case Op.Throw: case Op.ThrowRef: unreach = true; break;
                default:
                    {
                        if (Locals.PlainEffect(ins) is not var (pop, push)) return false;
                        if (!unreach) h += push - pop;
                        break;
                    }
            }
            if (target[i] != null)
                foreach (var t in target[i]) if (t >= 0) targeted[t] = true;
        }
        if (ctl.Count != 0) return false;

        int ResultsOf(int o) => o < 0 ? f.Type.Results.Length : Sig(BlockTypeOf(b[o])).r;

        var del = new bool[n];
        var repl = new Instr?[n];
        var before = new List<Instr>?[n];   // instructions put before i (after any replacement of i - 1)
        var retarget = new int[n];           // a br_if made from an `if`: its target frame
        Array.Fill(retarget, int.MinValue);
        var unwrap = new bool[n];            // a frame whose opening and end go (its body stays)
        bool any = false;

        // a br that only reaches what falling through reaches
        bool FallsTo(int i, int t)
        {
            int j = i + 1;
            while (j < n)
            {
                var op = b[j].Op;
                if (op == Op.Else) { j = match[j]; continue; }
                if (op != Op.End) return false;
                // (which frame this end closes)
                int o = OpenerOf(j);
                if (o == t) return true;
                if (o < 0) return t < 0; // the function's end
                if (ResultsOf(o) != 0) return false;
                j++;
            }
            return t < 0; // (past the last instruction: the function's end)
        }
        Dictionary<int, int>? openerOf = null;
        int OpenerOf(int end)
        {
            if (openerOf == null) { openerOf = new(); for (int k = 0; k < n; k++) if (match[k] >= 0 && b[k].Op != Op.Else) openerOf[match[k]] = k; }
            return openerOf.TryGetValue(end, out var o) ? o : -1;
        }
        for (int i = 0; i < n; i++)
        {
            if ((s_parts & 1) == 0 || b[i].Op != Op.Br || heightAt[i] < 0) continue;
            int t = target[i][0];
            if (t >= 0 && b[t].Op == Op.Loop) continue;
            int inner = parent[i];
            int baseH = inner < 0 ? 0 : frameHeight[inner];
            if (baseH < 0) continue;
            if (inner == t)
            {
                if (heightAt[i] != baseH + ResultsOf(t)) continue;
                // (an if's then arm: falling to its else jumps to its end)
            }
            else if (heightAt[i] != baseH || ResultsOf(t) != 0) continue;
            if (!FallsTo(i, t)) continue;
            del[i] = true; any = true;
        }
        if (any) return Apply(f, del, repl, before, retarget, unwrap, target, match, elseOf);

        // ifs with an empty arm, or a then arm that is one br
        for (int i = 0; i < n; i++)
        {
            if (b[i].Op != Op.If || b[i].Ref != null || frameHeight[i] < 0) continue;
            int e = elseOf[i], end = match[i];
            bool thenEmpty = (e >= 0 ? e : end) == i + 1;
            bool elseEmpty = e < 0 || end == e + 1;
            if ((s_parts & 2) == 0 && (thenEmpty || elseEmpty)) continue;
            if (e >= 0 && elseEmpty && !thenEmpty) { del[e] = true; any = true; continue; }
            if (thenEmpty && elseEmpty)
            {
                // (no arm does anything: the condition is dropped)
                repl[i] = new Instr { Op = Op.Drop, Pos = b[i].Pos, Inl = b[i].Inl };
                if (e >= 0) del[e] = true;
                del[end] = true; any = true;
                continue;
            }
            if (thenEmpty)
            {
                // `if else B end` -> negated condition, `if B end`
                if (!Negate(i, del, repl, before)) continue;
                del[e] = true; any = true;
                continue;
            }
            // `if br d end` -> `br_if d-1`; `if br d else B end` -> `br_if d-1; B`
            int armEnd = e >= 0 ? e : end;
            if ((s_parts & 4) != 0 && armEnd == i + 2 && b[i + 1].Op == Op.Br && heightAt[i + 1] == frameHeight[i] && target[i + 1][0] != i && !targeted[i])
            {
                retarget[i] = target[i + 1][0];
                del[i + 1] = true;
                if (e >= 0) del[e] = true;
                unwrap[i] = true;
                any = true;
            }
        }
        // blocks no branch targets
        for (int i = 0; i < n; i++)
            if ((s_parts & 8) != 0 && b[i].Op == Op.Block && !targeted[i] && !del[i] && retarget[i] == int.MinValue) { unwrap[i] = true; any = true; }
        return any && Apply(f, del, repl, before, retarget, unwrap, target, match, elseOf);

        // the `if` at i on the negated condition: the instruction before it changed, or an i32.eqz put before it
        bool Negate(int i, bool[] del, Instr?[] repl, List<Instr>?[] before)
        {
            int k = i - 1;
            if (k >= 0 && !del[k] && repl[k] == null && b[k].Op is var op && b[k].Ref == null && !IsControl(op))
            {
                Op? flip = op switch
                {
                    Op.I32Eqz => Op.Nop,
                    Op.I32Eq => Op.I32Ne, Op.I32Ne => Op.I32Eq,
                    Op.I32LtS => Op.I32GeS, Op.I32GeS => Op.I32LtS, Op.I32GtS => Op.I32LeS, Op.I32LeS => Op.I32GtS,
                    Op.I32LtU => Op.I32GeU, Op.I32GeU => Op.I32LtU, Op.I32GtU => Op.I32LeU, Op.I32LeU => Op.I32GtU,
                    Op.I64Eqz => Op.I64Eqz, // (handled below: i64.eqz negated is i64 != 0, no shorter)
                    Op.I64Eq => Op.I64Ne, Op.I64Ne => Op.I64Eq,
                    Op.I64LtS => Op.I64GeS, Op.I64GeS => Op.I64LtS, Op.I64GtS => Op.I64LeS, Op.I64LeS => Op.I64GtS,
                    Op.I64LtU => Op.I64GeU, Op.I64GeU => Op.I64LtU, Op.I64GtU => Op.I64LeU, Op.I64LeU => Op.I64GtU,
                    _ => null,
                };
                if (flip == Op.Nop) { del[k] = true; return true; }
                if (flip is { } fo && fo != Op.I64Eqz) { repl[k] = b[k] with { Op = fo }; return true; }
            }
            (before[i] ??= []).Add(new Instr { Op = Op.I32Eqz, Pos = b[i].Pos, Inl = b[i].Inl });
            return true;
        }
    }

    static bool IsControl(Op op) => op is Op.Block or Op.Loop or Op.If or Op.Else or Op.End or Op.TryTable or Op.Br or Op.BrIf or Op.BrTable;

    /// <summary>Writes the body again: deleted instructions out, replacements in, unwrapped frames' openings and ends
    /// out, and every branch's depth (br, br_if, br_table, a try_table's catches) counted again on the frames left.</summary>
    static bool Apply(WasmFunction f, bool[] del, Instr?[] repl, List<Instr>?[] before, int[] retarget, bool[] unwrap, int[][] target, int[] match, int[] elseOf)
    {
        var b = f.Body;
        int n = b.Count;
        var endUnwrap = new bool[n];
        for (int i = 0; i < n; i++) if (unwrap[i]) endUnwrap[match[i]] = true;
        var o = new List<Instr>(n);
        var stack = new List<int>(); // kept frames' openings
        int Depth(int t)
        {
            if (t < 0) return stack.Count;
            int k = stack.LastIndexOf(t);
            if (k < 0) throw new InvalidOperationException($"{f.Name}: branch tidy: a branch to a frame that went");
            return stack.Count - 1 - k;
        }
        for (int i = 0; i < n; i++)
        {
            if (before[i] is { } pre) o.AddRange(pre);
            var ins = repl[i] ?? b[i];
            if (retarget[i] != int.MinValue)
            {
                // (the if becomes the br_if, in the frame around it)
                o.Add(new Instr { Op = Op.BrIf, Imm = Depth(retarget[i]), Pos = ins.Pos, Inl = ins.Inl });
                continue;
            }
            if (unwrap[i]) continue;
            if (endUnwrap[i]) continue;
            if (del[i]) continue;
            switch (ins.Op)
            {
                case Op.Block: case Op.Loop: case Op.If:
                    o.Add(ins); stack.Add(i); break;
                case Op.TryTable:
                    {
                        var tti = (TryTableInfo)ins.Ref!;
                        var ni = new TryTableInfo { BlockType = tti.BlockType };
                        for (int k = 0; k < tti.Catches.Count; k++)
                        {
                            var c = tti.Catches[k];
                            ni.Catches.Add(new CatchClause { Kind = c.Kind, Tag = c.Tag, Label = Depth(target[i][k]) });
                        }
                        o.Add(ins with { Ref = ni });
                        stack.Add(i);
                        break;
                    }
                case Op.End:
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    o.Add(ins);
                    break;
                case Op.Br: case Op.BrIf:
                    o.Add(ins with { Imm = Depth(target[i][0]) }); break;
                case Op.BrTable:
                    {
                        var t = target[i];
                        var ds = new int[t.Length - 1];
                        for (int k = 0; k < ds.Length; k++) ds[k] = Depth(t[k]);
                        o.Add(ins with { Ref = ds, Imm = Depth(t[^1]) });
                        break;
                    }
                default:
                    o.Add(ins); break;
            }
        }
        f.Body = o;
        return true;
    }
}
