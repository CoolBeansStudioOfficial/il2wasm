// no-block
// expect: multithreading False, processors 1\nTask.Wait: PlatformNotSupportedException: Operation is not supported on this platform.\nTask.Wait(0): False\ncompleted Wait: True, Result 5\nGetResult: PlatformNotSupportedException\nWaitAll: PlatformNotSupportedException\nWaitAny: PlatformNotSupportedException\nWaitAny(0): -1\nManualResetEventSlim.Wait: PlatformNotSupportedException\nManualResetEventSlim.Wait(0): False\nset Wait: True\nSemaphoreSlim.Wait: PlatformNotSupportedException\nSemaphoreSlim.Wait(0): False\nfree SemaphoreSlim.Wait: True\nMonitor.Wait: PlatformNotSupportedException\nMonitor.Wait(0): False\nThread.Start: PlatformNotSupportedException\nslept True, timer fired during the sleep 0\nafter an await, timer fired 1\nlock taken True\n
// A wait that would block, on a page's main thread (host/run.mjs --no-block): what .NET's single-threaded browser build does,
// where RuntimeFeature.IsMultithreadingSupported is false. The waits .NET 11 guards with ThrowIfMultithreadingIsNotSupported
// throw PlatformNotSupportedException (Task.Wait and GetResult on a task not done, WaitAll, WaitAny, ManualResetEventSlim,
// SemaphoreSlim, Monitor.Wait, Thread.Start), a wait of 0 answers at once, a wait on what is done returns, and Thread.Sleep
// holds the thread for its time with nothing run meanwhile (the timer due during it fires after, from the host's loop). There is
// no .NET oracle here (it would take the browser build), so the output is given: the types and messages are .NET's.
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static void Try(string what, Action a)
    {
        try { a(); Console.WriteLine(what + ": no exception"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name); }
    }

    static async Task Main()
    {
        Console.WriteLine("multithreading " + System.Runtime.CompilerServices.RuntimeFeature.IsMultithreadingSupported + ", processors " + Environment.ProcessorCount);
        var pending = Task.Delay(1000);
        try { pending.Wait(); } catch (Exception e) { Console.WriteLine("Task.Wait: " + e.GetType().Name + ": " + e.Message); }
        Console.WriteLine("Task.Wait(0): " + pending.Wait(0));
        var done = Task.FromResult(5);
        Console.WriteLine("completed Wait: " + done.Wait(100) + ", Result " + done.Result);
        Try("GetResult", () => pending.GetAwaiter().GetResult());
        Try("WaitAll", () => Task.WaitAll(pending));
        Try("WaitAny", () => Task.WaitAny(pending));
        Console.WriteLine("WaitAny(0): " + Task.WaitAny([pending], 0));

        var mres = new ManualResetEventSlim();
        Try("ManualResetEventSlim.Wait", () => mres.Wait(50));
        Console.WriteLine("ManualResetEventSlim.Wait(0): " + mres.Wait(0));
        mres.Set();
        Console.WriteLine("set Wait: " + mres.Wait(50));

        var sem = new SemaphoreSlim(0);
        Try("SemaphoreSlim.Wait", () => sem.Wait(50));
        Console.WriteLine("SemaphoreSlim.Wait(0): " + sem.Wait(0));
        Console.WriteLine("free SemaphoreSlim.Wait: " + new SemaphoreSlim(1).Wait(50));

        var gate = new object();
        lock (gate)
        {
            Try("Monitor.Wait", () => Monitor.Wait(gate, 50));
            Console.WriteLine("Monitor.Wait(0): " + Monitor.Wait(gate, 0));
        }
        Try("Thread.Start", () => new Thread(() => { }).Start());

        int fired = 0;
        using var timer = new Timer(_ => fired = 1, null, 5, Timeout.Infinite);
        var sw = Stopwatch.StartNew();
        Thread.Sleep(40);
        Console.WriteLine("slept " + (sw.ElapsedMilliseconds >= 39) + ", timer fired during the sleep " + fired);
        await Task.Delay(20);
        Console.WriteLine("after an await, timer fired " + fired);

        var l = new Lock();
        using (l.EnterScope()) Console.WriteLine("lock taken " + l.IsHeldByCurrentThread);
    }
}
