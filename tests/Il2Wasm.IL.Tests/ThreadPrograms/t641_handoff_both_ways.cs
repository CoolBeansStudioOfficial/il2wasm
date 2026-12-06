// Two threads hand objects to each other through two ConcurrentQueues, no lock: each makes objects of several shapes (an
// object holding a string and an array, an array of objects, a string, a small object chain), puts them in its outgoing
// queue, and takes and frees what the other put in its incoming one, both at once, in bursts. Nothing is held by both
// threads at any time: every object is made by one thread and freed by the other. The checks are computed from each
// object's contents when it is taken, so a corrupted, lost or twice-freed object shows; nothing is left at the end.
using System;
using System.Collections.Concurrent;
using System.Threading;

sealed class Node { public int V; public Node? Next; }
sealed class Box { public int Id; public string Name = ""; public int[] Data = null!; }

static class P
{
    static object Make(int i)
    {
        switch (i % 4)
        {
            case 0: { var d = new int[4 + (i & 7)]; for (int k = 0; k < d.Length; k++) d[k] = i + k; return new Box { Id = i, Name = "box" + (i & 31), Data = d }; }
            case 1: { var a = new Node[3]; for (int k = 0; k < 3; k++) a[k] = new Node { V = i * 3 + k }; return a; }
            case 2: return "s" + i;
            default: { Node? h = null; for (int k = 0; k < 5; k++) h = new Node { V = i + k, Next = h }; return h!; }
        }
    }

    static long Check(object o)
    {
        switch (o)
        {
            case Box b: { long t = b.Name.Length; foreach (var v in b.Data) t += v - b.Id; return t + b.Id; }
            case Node[] a: return a[0].V + a[1].V + a[2].V;
            case string s: return s.Length;
            case Node n: { long t = 0; for (Node? p = n; p != null; p = p.Next) t += p.V; return t; }
            default: return -1000000;
        }
    }

    static long Run(ConcurrentQueue<object> send, ConcurrentQueue<object> recv, int n, int salt)
    {
        long sum = 0;
        int sent = 0, got = 0;
        while (sent < n || got < n)
        {
            for (int k = 0; k < 50 && sent < n; k++, sent++) send.Enqueue(Make(sent * 2 + salt));
            for (int k = 0; k < 50 && recv.TryDequeue(out var o); k++) { sum += Check(o); got++; }
            if (sent >= n && got < n) Thread.Yield();
        }
        return sum;
    }

    static void Main()
    {
        const int N = 40000;
        var toWorker = new ConcurrentQueue<object>();
        var toMain = new ConcurrentQueue<object>();
        long w = 0;
        var t = new Thread(() => w = Run(toMain, toWorker, N, 1));
        t.Start();
        long m = Run(toWorker, toMain, N, 0);
        t.Join();
        Console.WriteLine("main " + m + " worker " + w + " left " + (toWorker.Count + toMain.Count));
    }
}
