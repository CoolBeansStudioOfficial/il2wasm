// live: 0
// Locks on objects no other thread ever reaches (once the thread escape knows them Local, lock elision takes the
// thread's own table, Lower/MonitorElision.cs; IL2WASM_EXPERIMENT_MONITOR_LOCAL=1 forces it for every site,
// which is sound here): the same rules as any lock, reentrancy, IsEntered, the exception for an exit too many, a Wait that times out
// with nobody to pulse and keeps the depth, Pulse with no waiter; and a thread that does the same on its own objects.
using System;
using System.Threading;

sealed class Counter { public int N; }

static class Program
{
    static string LocalRun(int seed)
    {
        var c = new Counter();
        var o = new object();
        for (int i = 0; i < 1000; i++) lock (c) lock (o) lock (c) c.N += seed;
        string r = "n " + c.N + " entered " + Monitor.IsEntered(c);
        Monitor.Enter(o); Monitor.Enter(o);
        r += " depth2 " + Monitor.IsEntered(o);
        r += " wait " + Monitor.Wait(o, 5) + " still " + Monitor.IsEntered(o);
        Monitor.Pulse(o); Monitor.PulseAll(o);
        Monitor.Exit(o);
        r += " after one exit " + Monitor.IsEntered(o);
        Monitor.Exit(o);
        try { Monitor.Exit(o); r += " no throw"; } catch (SynchronizationLockException) { r += " threw"; }
        try { Monitor.Pulse(c); r += " no throw"; } catch (SynchronizationLockException) { r += " threw"; }
        // many objects held at once by the thread
        var many = new object[100];
        for (int i = 0; i < many.Length; i++) { many[i] = new object(); Monitor.Enter(many[i]); }
        int held = 0;
        for (int i = many.Length - 1; i >= 0; i--) { if (Monitor.IsEntered(many[i])) held++; Monitor.Exit(many[i]); }
        foreach (var m in many) if (Monitor.IsEntered(m)) held += 1000;
        return r + " held " + held;
    }

    static void Main()
    {
        Console.WriteLine("main: " + LocalRun(1));
        string? other = null;
        var t = new Thread(() => other = LocalRun(2));
        t.Start(); t.Join();
        Console.WriteLine("worker: " + other);
    }
}
