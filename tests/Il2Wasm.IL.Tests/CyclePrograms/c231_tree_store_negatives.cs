// live: 0
// Stores of a builder's result that close a cycle (ported from the speed-tree branch; the Owned store's Tree case,
// Memory/OwnedStores.cs, must not take them as proven):
// - the builder lets its new node out through an old object it stored into a new one and read back (a.H.N = x), so the
//   node the caller reads back from that old object is the result itself: v.Next = v;
// - a builder's result stored into its own descendant (the container read out of the result before the store);
// - a parameter that a builder-result caller passes on, stored twice (two parents);
// - a list child added to a list the child itself holds;
// - a parameter stored by a callee that then throws, and stored again in the handler below its first parent.
using System;
using System.Collections.Generic;

sealed class T1 { public T1? Next; public int Id; }
sealed class Holder { public T1? N; }
sealed class Box1 { public Holder? H; }

sealed class T2 { public T2? Left, Right; public int Id; }
sealed class T3 { public List<T3> Kids = new(); public int Id; }

static class Program
{
    static int s_ids;

    static T1 Leak(Holder o)
    {
        var a = new Box1();
        a.H = o;
        var x = new T1 { Id = s_ids++ };
        a.H.N = x;
        return x;
    }

    static T2 Build2(int d) { var e = new T2 { Id = s_ids++ }; if (d > 0) { e.Left = Build2(d - 1); e.Right = Build2(d - 1); } return e; }
    static void Twice(T2 p, T2 v) { p.Left = v; p.Right!.Left = v; }
    static T2 Own(T2 v) { v.Left!.Right = v; return v; }

    static void StoreThenThrow(T2 c, T2 v) { c.Left = v; if (v.Id >= 0) throw new InvalidOperationException("after"); }
    static void Rescue(T2 c, T2 v)
    {
        try { StoreThenThrow(c, v); }
        catch (InvalidOperationException) { var o = c.Left!.Left!; o.Left = v; }
    }

    static T3 Build3(int d) { var e = new T3 { Id = s_ids++ }; if (d > 0) for (int i = 0; i < 2; i++) e.Kids.Add(Build3(d - 1)); return e; }

    static void Main()
    {
        long sum = 0;
        for (int i = 0; i < 4; i++)
        {
            var h = new Holder();
            T1 v = Leak(h);
            T1 c = h.N!;
            c.Next = v;
            sum += c.Next.Id;

            var root = Build2(2);
            Twice(root, Build2(1));
            sum += root.Left!.Id + root.Right!.Left!.Id;

            var w = Build2(1);
            var below = w.Left!;
            below.Left = w;
            sum += below.Left.Id;

            var r3 = Own(Build2(1));
            sum += r3.Left!.Right!.Id;

            var top = new T2 { Id = -1 };
            Rescue(top, Build2(1));
            sum += top.Left!.Left!.Left!.Id;

            var t = Build3(2);
            var kid = t.Kids[0];
            kid.Kids.Add(t);
            sum += kid.Kids.Count;
        }
        Console.WriteLine(sum);
    }
}
