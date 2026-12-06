// live: 0
// A detached subtree reattached (the Owned store's detached-root case, docs/design/SHIFT-2.md 2.5): a subtree taken out
// of a tree held by a static (`x = s_tree.Left.Right; s_tree.Left.Right = null`), changed while detached, and stored
// back into a node reached from the static by field reads, at a place that is not below it. Then the negative twin: a
// detached node that was given a reference to the container before the store (`x.Up = c; c.Right = x`), a real cycle
// through a counted field, which must be freed with its group. The output is .NET's; every node is freed.
using System;

sealed class B
{
    public B? Left, Right;
    public B? Up;
    public int Id;
}

static class Program
{
    static int s_ids;
    static B? s_tree;

    static B Make(int d) { var n = new B { Id = s_ids++ }; if (d > 0) { n.Left = Make(d - 1); n.Right = Make(d - 1); } return n; }
    static long Sum(B? n, int budget) => n == null || budget < 0 ? 0 : n.Id + 3 * Sum(n.Left, budget - 1) + 5 * Sum(n.Right, budget - 1);

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            s_tree = Make(4);
            var x = s_tree.Left!.Right!;
            s_tree.Left.Right = null;
            x.Left = Make(1);                       // changed while detached
            s_tree.Right!.Left!.Left = x;           // reattached at a node not below it
            sum += Sum(s_tree, 8);

            var c = s_tree.Right.Right!;
            var y = Make(2);
            y.Up = c;                               // y now refers to c ...
            c.Right = y;                            // ... and c to y: a cycle
            sum += Sum(c, 8) + y.Up.Id;
            var z = s_tree.Left.Left!;
            s_tree.Left.Left = null;
            z.Left!.Up = z;                         // a cycle inside the detached subtree, then dropped
            sum += z.Left.Up.Id;
        }
        s_tree = null;
        Console.WriteLine(sum);
    }
}
