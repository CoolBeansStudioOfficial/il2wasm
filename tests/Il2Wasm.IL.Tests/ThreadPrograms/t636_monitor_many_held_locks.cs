// live: 0
// One thread holds 5,000 locks at once (far more than the lock table's first size: its entries all stay in use, so the
// table grows while they are held), another thread finds every one taken and every free object free; then they are let
// go in another order and the other thread takes each in turn. Then both threads hold disjoint halves of 2,000 at once.
using System;
using System.Collections.Generic;
using System.Threading;

static class Program
{
    static void Main()
    {
        var held = new List<object>();
        for (int i = 0; i < 5000; i++) held.Add(new object());
        var free = new List<object>();
        for (int i = 0; i < 100; i++) free.Add(new object());
        foreach (var o in held) Monitor.Enter(o);
        int busy = 0, open = 0;
        var t = new Thread(() =>
        {
            foreach (var o in held) if (!Monitor.TryEnter(o)) busy++; else Monitor.Exit(o);
            foreach (var o in free) if (Monitor.TryEnter(o)) { open++; Monitor.Exit(o); }
        });
        t.Start(); t.Join();
        int entered = 0;
        foreach (var o in held) if (Monitor.IsEntered(o)) entered++;
        for (int i = 1; i < held.Count; i += 2) Monitor.Exit(held[i]);
        for (int i = 0; i < held.Count; i += 2) Monitor.Exit(held[i]);
        int taken = 0;
        t = new Thread(() => { foreach (var o in held) if (Monitor.TryEnter(o)) { taken++; Monitor.Exit(o); } });
        t.Start(); t.Join();
        Console.WriteLine("held " + entered + ", other found taken " + busy + ", free " + open + ", taken after " + taken);

        var objs = new object[2000];
        for (int i = 0; i < objs.Length; i++) objs[i] = new object();
        var go = new ManualResetEventSlim();
        int bad = 0;
        Thread Half(int parity) => new Thread(() =>
        {
            for (int i = parity; i < objs.Length; i += 2) Monitor.Enter(objs[i]);
            go.Wait();
            for (int i = 1 - parity; i < objs.Length; i += 2) if (Monitor.IsEntered(objs[i])) Interlocked.Increment(ref bad);
            for (int i = parity; i < objs.Length; i += 2) { if (!Monitor.IsEntered(objs[i])) Interlocked.Increment(ref bad); Monitor.Exit(objs[i]); }
        });
        var a = Half(0); var b = Half(1);
        a.Start(); b.Start();
        Thread.Sleep(20);
        go.Set();
        a.Join(); b.Join();
        Console.WriteLine("halves wrong: " + bad);
    }
}
