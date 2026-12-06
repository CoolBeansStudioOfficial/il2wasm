// live: 0
// The frames tree's shape (the Owned store, docs/design/SHIFT-2.md 2.5): entities with a Parent link and a List of
// children, a subtree replaced every round and a leaf group moved to another parent (`moved` read at depth 4, `to` at
// depth 2, RemoveAt in between), the whole tree rebuilt now and then. The moves never put a node below itself; every
// entity cut off is freed (the heap check), and the output is .NET's.
using System;
using System.Collections.Generic;

sealed class Ent
{
    public Ent? Parent;
    public List<Ent> Children = new();
    public int Id;
}

static class Program
{
    static uint s_seed = 7;
    static int s_ids;
    static uint Next() { s_seed = s_seed * 1664525u + 1013904223u; return s_seed >> 8; }

    static Ent Build(Ent? parent, int depth, int fan)
    {
        var e = new Ent { Parent = parent, Id = s_ids++ };
        if (depth > 0) for (int i = 0; i < fan; i++) e.Children.Add(Build(e, depth - 1, fan));
        return e;
    }

    static long Walk(Ent e, int d)
    {
        long s = e.Id * (d + 1);
        foreach (var c in e.Children) { if (c.Parent != e) throw new Exception("parent"); s += Walk(c, d + 1); }
        return s;
    }

    static Ent? s_root;

    static void Main()
    {
        long sum = 0;
        for (int f = 0; f < 60; f++)
        {
            if (s_root == null || f % 20 == 0) s_root = Build(null, 4, 3);
            var a = s_root.Children[(int)(Next() % 3)];
            var b = a.Children[(int)(Next() % 3)];
            b.Children[(int)(Next() % (uint)b.Children.Count)] = Build(b, 1, 2);
            var c = s_root.Children[(int)(Next() % 3)].Children[(int)(Next() % 3)].Children[0];
            if (c.Children.Count > 0)
            {
                var moved = c.Children[c.Children.Count - 1];
                c.Children.RemoveAt(c.Children.Count - 1);
                var to = s_root.Children[(int)(Next() % 3)].Children[(int)(Next() % 3)];
                moved.Parent = to;
                to.Children.Add(moved);
            }
            sum += Walk(s_root, 0);
        }
        s_root = null;
        Console.WriteLine(sum);
    }
}
