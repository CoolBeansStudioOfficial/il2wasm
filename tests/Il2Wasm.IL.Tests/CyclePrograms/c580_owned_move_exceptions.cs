// live: 0
// A move under exceptions (the Owned store, docs/design/SHIFT-2.md 2.5): a child taken out of one parent and stored into
// another, with a throw between the take and the store on some rounds (the handler puts it back, or into its own
// descendant: a cycle, or drops it), a finally that reattaches, and a filter that reads the tree; the same with a tree
// of plain fields (a component of its own). Every node is freed
// (the heap check) and the output, exceptions included, is .NET's.
using System;
using System.Collections.Generic;

sealed class M
{
    public List<M> Kids = new();
    public M? Other;
    public int Id;
}

sealed class FM
{
    public FM? L, R;
    public int Id;
}

static class Program
{
    static int s_ids;
    static M Make(int d) { var n = new M { Id = s_ids++ }; if (d > 0) for (int i = 0; i < 2; i++) n.Kids.Add(Make(d - 1)); return n; }
    static long Sum(M n, int budget) { long s = n.Id; if (budget > 0) { foreach (var k in n.Kids) s += 2 * Sum(k, budget - 1); if (n.Other != null) s += Sum(n.Other, budget - 1); } return s; }
    static FM MakeF(int d) { var n = new FM { Id = s_ids++ }; if (d > 0) { n.L = MakeF(d - 1); n.R = MakeF(d - 1); } return n; }
    static long SumF(FM? n, int budget) => n == null || budget < 0 ? 0 : n.Id + SumF(n.L, budget - 1) + 3 * SumF(n.R, budget - 1);
    static void Check(int round, M m) => Check(round, m.Id);
    static void Check(int round, FM m) => Check(round, m.Id);
    static void Check(int round, int id) { if (round % 3 == 1) throw new InvalidOperationException("round " + round + " at " + id); }

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 9; round++)
        {
            var root = Make(3);
            var from = root.Kids[0];
            var moved = from.Kids[1];
            from.Kids.RemoveAt(1);
            try
            {
                Check(round, moved);
                root.Kids[1].Kids.Add(moved);
            }
            catch (InvalidOperationException e) when (Sum(root, 1) > 0)
            {
                Console.WriteLine(e.Message);
                if (round % 2 == 0) from.Kids.Add(moved);
                else moved.Kids[0].Kids.Add(moved);        // into its own descendant: a cycle cut off from root
            }
            finally
            {
                root.Other = round % 4 == 0 ? root.Kids[1] : null;
            }
            sum += Sum(root, 6);

            var fr = MakeF(3);
            var fm = fr.L!.R!;
            fr.L.R = null;
            try
            {
                Check(round, fm);
                fr.R!.R = fm;
            }
            catch (InvalidOperationException)
            {
                if (round % 2 == 0) fr.L.R = fm;
                else fm.L!.L = fm;                       // below itself: a cycle cut off from fr
            }
            sum += SumF(fr, 6);
        }
        Console.WriteLine(sum);
    }
}
