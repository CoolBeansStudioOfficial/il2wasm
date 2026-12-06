// no-threads
// A build with one thread runs timers and the pool's work when its only thread waits (Il2Wasm.Runtime.EventLoop): Task.Delay,
// a periodic Timer, a TaskCompletionSource set by a timer, Thread.Sleep with a timer due, Task.Run + GetResult, WhenAll,
// SemaphoreSlim.Wait with a timeout, and a timer still pending when Main returns (it does not run, as in .NET). The output is .NET's.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static int Main()
    {
        Task.Delay(60).Wait();
        Console.WriteLine("delay done");

        int ticks = 0;
        var done = new ManualResetEventSlim();
        using (var periodic = new Timer(_ => { if (Interlocked.Increment(ref ticks) == 3) done.Set(); }, null, 20, 40))
        {
            done.Wait();
        }
        Console.WriteLine("periodic ticks " + ticks);

        var tcs = new TaskCompletionSource<int>();
        using (var once = new Timer(_ => tcs.SetResult(7), null, 30, Timeout.Infinite))
            Console.WriteLine("tcs " + tcs.Task.GetAwaiter().GetResult());

        int fired = 0;
        using (var t = new Timer(_ => Volatile.Write(ref fired, 1), null, 10, Timeout.Infinite))
        {
            Thread.Sleep(120);
            Console.WriteLine("slept, timer fired " + fired);
        }

        Console.WriteLine("run " + Task.Run(() => 40 + 2).GetAwaiter().GetResult());

        var order = new List<int>();
        Task.WhenAll(Task.Delay(70).ContinueWith(_ => { lock (order) order.Add(2); }),
                     Task.Delay(20).ContinueWith(_ => { lock (order) order.Add(1); })).Wait();
        Console.WriteLine("when all " + string.Join(",", order));

        using var sem = new SemaphoreSlim(0);
        // (300 ms: the oracle is .NET in a loaded test process, and a release due 30 ms after it was set came before the
        // short wait when the process was descheduled that long, so .NET itself printed "short True, long False")
        using var release = new Timer(_ => sem.Release(), null, 300, Timeout.Infinite);
        Console.WriteLine("sem short " + sem.Wait(5));
        Console.WriteLine("sem long " + sem.Wait(2000));

        Console.WriteLine("work item " + Task.Factory.StartNew(() => 5).Result);

        // pending at the end of Main: does not run
        var late = new Timer(_ => Console.WriteLine("late timer ran"), null, 300, Timeout.Infinite);
        Console.WriteLine("end");
        return 0;
    }
}
