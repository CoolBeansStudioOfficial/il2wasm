// live: 0
// A child-array tree (the Owned store, docs/design/SHIFT-2.md 2.5): nodes holding an array of children, built by a
// recursive builder, subtrees replaced in place, and subtrees moved between parents by a take (`x = p.Kids[i];
// p.Kids[i] = null; q.Kids[j] = x`) where q is not below x. No node is ever below itself, every replaced subtree is
// freed at once (the heap check), and the output is .NET's.
using System;

sealed class TN
{
    public TN?[] Kids;
    public int Id;
    public TN(int id, int fan) { Id = id; Kids = new TN?[fan]; }
}

static class Program
{
    static int s_ids;
    static uint s_seed = 3;
    static uint Next() { s_seed = s_seed * 1103515245u + 12345u; return s_seed >> 9; }

    static TN Build(int depth)
    {
        var n = new TN(s_ids++, depth > 0 ? 3 : 0);
        for (int i = 0; i < n.Kids.Length; i++) n.Kids[i] = Build(depth - 1);
        return n;
    }

    static long Walk(TN? n) { if (n == null) return 1; long s = n.Id; foreach (var k in n.Kids) s = s * 31 + Walk(k); return s & 0xFFFFFFF; }

    static TN s_root = null!;

    static void Main()
    {
        long sum = 0;
        s_root = Build(4);
        for (int f = 0; f < 50; f++)
        {
            var p = s_root.Kids[Next() % 3]!;
            int i = (int)(Next() % 3);
            p.Kids[i] = Build(2);
            var q = s_root.Kids[Next() % 3]!.Kids[Next() % 3]!;
            var src = s_root.Kids[Next() % 3]!;
            int j = (int)(Next() % 3);
            if (src != q && q.Kids.Length > 0 && src.Kids[j] is { } x && x != q)
            {
                bool qBelowX = false;
                foreach (var k in x.Kids) if (k == q) qBelowX = true;
                if (!qBelowX)
                {
                    src.Kids[j] = null;
                    var old = q.Kids[0];
                    q.Kids[0] = x;
                    src.Kids[j] = old;
                }
            }
            sum = (sum * 7 + Walk(s_root)) & 0xFFFFFFFFFF;
        }
        s_root = null!;
        Console.WriteLine(sum);
    }
}
