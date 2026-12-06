// live: 0
// The depth rule's shapes (the Owned store, docs/design/SHIFT-2.md 2.5): under one root, a node read at depth 3 stored
// at depth 1 after it was taken out of its slot (shallower: no cycle), the same between two branches, and the negatives:
// a node stored below itself at depth 3 (`r.L.L.L = r.L`), and a node stored into a deeper node of another branch that
// holds it (`r.R.L.L = r.L` after `r.L.R = r.R`). The cycles must be freed with their groups; the output is .NET's.
using System;

sealed class D
{
    public D? L, R;
    public int Id;
}

static class Program
{
    static int s_ids;
    static D Make(int d) { var n = new D { Id = s_ids++ }; if (d > 0) { n.L = Make(d - 1); n.R = Make(d - 1); } return n; }
    static long Sum(D? n, int budget) => n == null || budget < 0 ? 0 : n.Id + 2 * Sum(n.L, budget - 1) + 3 * Sum(n.R, budget - 1);

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 6; round++)
        {
            var r = Make(4);
            var deep = r.L!.R!.L!;
            r.L.R.L = null;
            r.R!.L = deep;                  // depth 3 to depth 2: shallower, no cycle
            sum += Sum(r, 10);
            var t = r.R.R!.R!;
            r.R.R.R = null;
            r.L.L = t;                      // between branches
            sum += Sum(r, 10);
            if ((round & 1) == 0)
            {
                r.L.L!.L = r.L;             // below itself: a cycle
                sum += Sum(r, 10);
            }
            else
            {
                r.L.R = r.R;                // r.R now also under r.L
                r.R.L!.L = r.L;             // and r.L under r.R: a cycle
                sum += Sum(r, 10);
            }
        }
        Console.WriteLine(sum);
    }
}
