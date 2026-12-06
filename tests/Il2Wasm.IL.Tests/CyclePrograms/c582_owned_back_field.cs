// live: 0
// A back field that is no part (the Owned store's negative, docs/design/SHIFT-2.md 2.5): each node has two children and
// two counted fields that point up (Owner and Prev, so no part pair), set before the node is stored into its parent.
// The node is detached at the store and the container is reached by owning steps, but the node already refers to the
// container: a cycle through a counted back field, which no Owned case may take as acyclic. The tree is dropped and
// every node freed (the heap check); the output is .NET's.
using System;

sealed class P
{
    public P? A, Bk;
    public P? Owner, Prev;
    public int Id;
}

static class Program
{
    static int s_ids;
    static P? s_root;

    static P Make(P? owner, int d)
    {
        var n = new P { Id = s_ids++, Owner = owner, Prev = owner };
        if (d > 0) { n.A = Make(n, d - 1); n.Bk = Make(n, d - 1); }
        return n;
    }

    static long Sum(P? n, int budget) => n == null || budget < 0 ? 0 : n.Id + (n.Owner?.Id ?? 0) + 2 * Sum(n.A, budget - 1) + 3 * Sum(n.Bk, budget - 1);

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            s_root = Make(null, 3);
            var c = s_root.A!.Bk!;
            var x = new P { Id = 1000 + round, Owner = c, Prev = c.Owner };
            c.A = x;
            var y = s_root.Bk!.A!;
            s_root.Bk.A = null;
            y.Prev = s_root.A;
            s_root.A.A = y;
            sum += Sum(s_root, 8);
        }
        s_root = null;
        Console.WriteLine(sum);
    }
}
