// live: 1
// A program that starts no thread: compiled once, as the build without threads, whose memory is unshared under
// IL2WASM_UNSHARED_MEMORY=1 (lead DECISION, shift 3 piece counts). Everything that waits or synchronizes still works
// and executes no memory.atomic.wait (which traps on unshared memory): Interlocked, Volatile, a lock, Monitor.Wait with
// a timeout (nobody pulses: it times out), Thread.Sleep, SpinWait, a ManualResetEventSlim already set, Lazy<T>. (The one live
// object at the end is the lambda's cached closure class, which a static holds.)
using System;
using System.Threading;

static class Program
{
    static int s_word;
    static readonly object s_gate = new object();

    static void Main()
    {
        Console.WriteLine(Interlocked.Increment(ref s_word));
        Console.WriteLine(Interlocked.CompareExchange(ref s_word, 5, 1));
        Console.WriteLine(Interlocked.Exchange(ref s_word, 7));
        Console.WriteLine(Interlocked.Add(ref s_word, 3));
        Volatile.Write(ref s_word, 11);
        Console.WriteLine(Volatile.Read(ref s_word));
        Interlocked.MemoryBarrier();
        lock (s_gate)
        {
            Console.WriteLine(Monitor.IsEntered(s_gate));
            Console.WriteLine(Monitor.Wait(s_gate, 20));
            Console.WriteLine(Monitor.IsEntered(s_gate));
        }
        Console.WriteLine(Monitor.IsEntered(s_gate));
        long t0 = Environment.TickCount64;
        Thread.Sleep(15);
        Console.WriteLine(Environment.TickCount64 - t0 >= 10);
        var sw = new SpinWait();
        for (int i = 0; i < 20; i++) sw.SpinOnce();
        Console.WriteLine(sw.Count);
        using (var ev = new ManualResetEventSlim(true)) Console.WriteLine(ev.Wait(10));
        var lazy = new Lazy<string>(() => "lazy " + s_word, LazyThreadSafetyMode.ExecutionAndPublication);
        Console.WriteLine(lazy.Value);
        Console.WriteLine(Thread.CurrentThread.ManagedThreadId == Environment.CurrentManagedThreadId);
    }
}
