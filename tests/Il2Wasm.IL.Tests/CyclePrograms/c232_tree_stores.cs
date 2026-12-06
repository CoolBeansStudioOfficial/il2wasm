// live: 0
// Trees built by recursive builders (ported from the speed-tree branch; the Owned store's Tree case, Memory/OwnedStores.cs,
// once the ownership facts answer): a node with a child array that starts as
// Array.Empty, a node with a List of children (List<T>.Add and its growth through its own array), and a binary node,
// each built, partly replaced and walked; a builder reached through a virtual call. These types stay acyclic (no
// cycle group). A copy of the list node whose subtrees also move between parents (no tree store: cycle-capable).
// Every node is freed when its tree is let go (the heap check), and the output is .NET's.
using System;
using System.Collections.Generic;

sealed class AE { public AE[] Kids = Array.Empty<AE>(); public int Id; }
sealed class NE { public List<NE> Children = new(); public int Id; }
sealed class BN { public BN? Left, Right; public int Id; }
sealed class NM { public List<NM> Children = new(); public int Id; }

abstract class Maker { public abstract BN Make(int d); }
sealed class LeftMaker : Maker { public override BN Make(int d) { var n = new BN { Id = d }; if (d > 0) n.Left = Make(d - 1); return n; } }
sealed class BothMaker : Maker { public override BN Make(int d) { var n = new BN { Id = -d }; if (d > 0) { n.Left = Make(d - 1); n.Right = Make(d - 1); } return n; } }

static class Program
{
    static int s_ids;

    static AE BuildA(int depth, int fan)
    {
        var e = new AE { Id = s_ids++ };
        if (depth > 0) { e.Kids = new AE[fan]; for (int i = 0; i < fan; i++) e.Kids[i] = BuildA(depth - 1, fan); }
        return e;
    }
    static NE BuildN(int depth, int fan)
    {
        var e = new NE { Id = s_ids++ };
        if (depth > 0) for (int i = 0; i < fan; i++) e.Children.Add(BuildN(depth - 1, fan));
        return e;
    }
    static BN BuildB(int d) { var n = new BN { Id = s_ids++ }; if (d > 0) { n.Left = BuildB(d - 1); n.Right = BuildB(d - 1); } return n; }
    static void Attach(NE parent, NE child) => parent.Children.Add(child);
    static NM BuildM(int depth, int fan)
    {
        var e = new NM { Id = s_ids++ };
        if (depth > 0) for (int i = 0; i < fan; i++) e.Children.Add(BuildM(depth - 1, fan));
        return e;
    }
    static long WalkM(NM e) { long s = e.Id; foreach (var c in e.Children) s += WalkM(c); return s; }

    static long WalkA(AE e) { long s = e.Id; foreach (var c in e.Kids) s += WalkA(c); return s; }
    static long WalkN(NE e) { long s = e.Id; foreach (var c in e.Children) s += WalkN(c); return s; }
    static long WalkB(BN? n) => n == null ? 0 : n.Id + WalkB(n.Left) + WalkB(n.Right);

    static void Main()
    {
        long sum = 0;
        Maker[] makers = { new LeftMaker(), new BothMaker() };
        for (int round = 0; round < 3; round++)
        {
            var a = BuildA(3, 3);
            for (int i = 0; i < 9; i++) a.Kids[i % 3].Kids[i / 3] = BuildA(1, 2);
            sum += WalkA(a);

            var n = BuildN(3, 4);
            for (int i = 0; i < 8; i++) n.Children[i % 4].Children[i / 4] = BuildN(1, 3);
            Attach(n.Children[0], BuildN(2, 2));
            sum += WalkN(n);

            var m = BuildM(3, 3);
            m.Children[0].Children[1] = BuildM(1, 2);
            var moved = m.Children[1].Children[0];
            m.Children[1].Children.RemoveAt(0);
            m.Children[2].Children.Add(moved);
            sum += WalkM(m);

            var b = BuildB(4);
            b.Left!.Right = BuildB(2);
            b.Right = makers[round & 1].Make(3);
            b.Left.Left = null;
            sum += WalkB(b);
        }
        Console.WriteLine(sum);
    }
}
