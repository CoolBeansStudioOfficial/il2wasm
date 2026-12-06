// live: 0
// A tree under a static root (the Owned store's detached-root case, docs/design/SHIFT-2.md 2.5): a scene held by a
// static, whose nodes keep children in arrays and a List; new nodes and detached subtrees stored into containers read
// from the static, nodes swapped between two slots by takes, a builder's result stored at once, and a subtree dropped.
// Then a store of the root into a node of its own tree (a cycle through the static's object), freed when the static
// lets go; the same with a scene of plain fields under a second static. Every node is freed (the heap check); the output
// is .NET's.
using System;
using System.Collections.Generic;

sealed class S
{
    public S?[] Slots = new S?[3];
    public List<S> More = new();
    public int Id;
}

sealed class SF
{
    public SF? A, B, C;
    public int Id;
}

static class Program
{
    static int s_ids;
    static S? s_scene;
    static SF? s_fields;
    static SF MakeF(int d) { var n = new SF { Id = s_ids++ }; if (d > 0) { n.A = MakeF(d - 1); n.B = MakeF(d - 1); n.C = MakeF(d - 1); } return n; }
    static long SumF(SF? n, int budget) => n == null || budget < 0 ? 0 : (n.Id + 2 * SumF(n.A, budget - 1) + 3 * SumF(n.B, budget - 1) + 5 * SumF(n.C, budget - 1)) & 0xFFFFFFFFF;

    static S Make(int d) { var n = new S { Id = s_ids++ }; if (d > 0) for (int i = 0; i < 3; i++) n.Slots[i] = Make(d - 1); return n; }
    static long Sum(S? n, int budget)
    {
        if (n == null || budget < 0) return 0;
        long s = n.Id;
        foreach (var k in n.Slots) s = s * 3 + Sum(k, budget - 1);
        foreach (var k in n.More) s = s * 5 + Sum(k, budget - 1);
        return s & 0xFFFFFFFFF;
    }

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            s_scene = Make(3);
            s_scene.Slots[0]!.Slots[1] = Make(1);                // a builder's result
            var a = s_scene.Slots[1]!.Slots[0]!;                  // swap two subtrees by takes
            s_scene.Slots[1]!.Slots[0] = null;
            var b = s_scene.Slots[2]!.Slots[2]!;
            s_scene.Slots[2]!.Slots[2] = a;
            s_scene.Slots[1]!.Slots[0] = b;
            var n = new S { Id = -round };
            n.More.Add(Make(1));
            s_scene.Slots[0]!.More.Add(n);                        // a new node with children
            s_scene.Slots[2]!.Slots[0] = null;                    // a subtree dropped
            sum += Sum(s_scene, 6);
            s_fields = MakeF(3);
            var fa = s_fields.B!.A!;
            s_fields.B.A = null;
            s_fields.C!.C!.B = fa;                                 // a detached subtree reattached under the static
            s_fields.A!.A = MakeF(1);
            if ((round & 1) == 1) s_fields.A.A.C = s_fields;      // the static's object below itself
            sum += SumF(s_fields, 6);
            if (round == 2)
            {
                s_scene.Slots[1]!.Slots[1]!.More.Add(s_scene);    // the root below itself
                sum += Sum(s_scene, 6);
            }
        }
        s_scene = null;
        s_fields = null;
        Console.WriteLine(sum);
    }
}
