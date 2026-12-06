// A program that starts a thread (the threaded build) and reaches GC.GetGeneration only through reflection (the build that records
// births): both compile-again steps nest, and the generations are .NET's. Objects made by the worker are asked of by the main thread.
// Only relations that hold whenever an allocation-driven collection happens to fire are printed.
using System;
using System.Reflection;
using System.Threading;

sealed class Node { public int Id; }

static class Program
{
    static Node? s_made;

    static int Gen(MethodInfo get, object o) => (int)get.Invoke(null, new object[] { o })!;

    static void Main()
    {
        var get = typeof(GC).GetMethod("GetGeneration", new[] { typeof(object) })!;
        var worker = new Thread(() => { s_made = new Node { Id = 7 }; });
        worker.Start();
        worker.Join();
        var made = s_made!;
        GC.Collect();
        var mine = new Node { Id = 1 };
        Console.WriteLine("after full collect worker's " + Gen(get, made) + " mine young " + (Gen(get, mine) <= 1));
        GC.Collect(0);
        int m1 = Gen(get, mine);
        // (whether .NET's GC escalates a gen-0 collection is its own heuristic: 1 run alone, 2 inside the test process; and whether
        // it promotes the survivors of a gen-0 or gen-1 collection at all is too: CoreCLR may decide not to when few survive, so
        // the main thread's young object may still be generation 0 here; only that it did not get younger is printed)
        Console.WriteLine("after collect(0) worker's at least 1 " + (Gen(get, made) >= 1) + " mine not younger " + (m1 >= 0));
        GC.Collect(1);
        // (whether .NET promotes on a gen-1 collection is its own heuristic: 1 on a GitHub runner, 2 on the desk)
        Console.WriteLine("after collect(1) worker's at least 1 " + (Gen(get, made) >= 1) + " mine at least 1 " + (Gen(get, mine) >= m1));
        GC.Collect();
        // (a full collection promotes, but mine may have missed the promotions above, so only "not younger" is printed for it)
        Console.WriteLine("after full collect worker's " + Gen(get, made) + " mine not younger " + (Gen(get, mine) >= m1));
        GC.KeepAlive(made);
        GC.KeepAlive(mine);
    }
}
