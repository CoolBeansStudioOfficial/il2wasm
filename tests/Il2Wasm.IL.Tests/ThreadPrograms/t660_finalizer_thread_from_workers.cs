// SPEC 4.4 with threads: finalizers that run inline on worker threads (and on the main thread) all run as the one
// finalizer thread of .NET (Boundary/FinalizerThread.cs): the same Thread object, a background thread with no name, not
// the pool's, with an id no worker and not the main thread has; its [ThreadStatic] values are its own, kept from one
// finalizer to the next, and a worker's stay the worker's. One finalizer runs at a time (a second thread's waits for it).
// Printed after the joins, GC.Collect and GC.WaitForPendingFinalizers, where .NET has run them all on its finalizer thread.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Probe
{
    [ThreadStatic] public static int t_mark;
    public static readonly object Lock = new();
    public static int Count, Bad, Inside, Overlap, MaxSeen;
    public static Thread? FinThread;
    public static int[] WorkerIds = new int[4];
    public static int MainId;

    ~Probe()
    {
        if (Interlocked.Increment(ref Inside) != 1) Interlocked.Increment(ref Overlap);
        var t = Thread.CurrentThread;
        lock (Lock)
        {
            Count++;
            if (FinThread == null) FinThread = t; else if (!ReferenceEquals(FinThread, t)) Bad++;
            if (t.ManagedThreadId == MainId || Array.IndexOf(WorkerIds, t.ManagedThreadId) >= 0) Bad++;
            if (!t.IsBackground || t.Name != null || t.IsThreadPoolThread) Bad++;
            // (the finalizer thread's own value: 0 the first time, then the count it left)
            if (t_mark > MaxSeen) MaxSeen = t_mark;
            t_mark++;
        }
        Interlocked.Decrement(ref Inside);
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make(int n) { for (int i = 0; i < n; i++) _ = new Probe(); }

    static void Main()
    {
        Probe.MainId = Thread.CurrentThread.ManagedThreadId;
        Probe.t_mark = -100;
        int workerBad = 0;
        var threads = new Thread[4];
        for (int w = 0; w < 4; w++)
        {
            int k = w;
            threads[w] = new Thread(() =>
            {
                Probe.WorkerIds[k] = Thread.CurrentThread.ManagedThreadId;
                Probe.t_mark = 1000 + k;
                Make(50);
                GC.Collect(); GC.WaitForPendingFinalizers();
                if (Probe.t_mark != 1000 + k) Interlocked.Increment(ref workerBad);
            });
        }
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        Make(10);
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Probe.Count + ", wrong identity " + Probe.Bad + ", overlapping " + Probe.Overlap);
        Console.WriteLine("finalizer thread's own value went on: " + (Probe.MaxSeen == Probe.Count - 1));
        Console.WriteLine("workers kept theirs: " + (workerBad == 0) + ", main kept its own: " + (Probe.t_mark == -100));
    }
}
