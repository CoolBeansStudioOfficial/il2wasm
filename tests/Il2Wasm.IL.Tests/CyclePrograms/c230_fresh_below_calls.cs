// live: 0
// A fresh object that a call fills before it is stored (FreshBelow, MemoryIR 5.2): t.SetNext(y) and Array.Copy(src, t)
// put into t what the call is given, not only what this body stores into it, so t does not hold only what was read out
// of the container. Here y is the container itself and src holds it: each store closes a cycle, which must be freed.
using System;

sealed class N
{
    public N? Next;
    public int Id;
    public void SetNext(N n) { Next = n; }
}

sealed class K
{
    public K[] Kids = new K[1];
    public int Id;
}

static class Program
{
    static void Link(N x, N y) { var t = new N { Id = 100 }; t.SetNext(y); x.Next = t; }
    static void Copy(K x, K[] src) { var t = new K[src.Length]; Array.Copy(src, t, src.Length); x.Kids = t; }

    static void Main()
    {
        long sum = 0;
        for (int i = 0; i < 4; i++)
        {
            var a = new N { Id = i };
            Link(a, a);
            sum += a.Next!.Next!.Id;
            var b = new K { Id = 10 + i };
            Copy(b, new K[] { b, new K { Id = 20 } });
            sum += b.Kids[0].Id + b.Kids[1].Id;
        }
        Console.WriteLine(sum);
    }
}
