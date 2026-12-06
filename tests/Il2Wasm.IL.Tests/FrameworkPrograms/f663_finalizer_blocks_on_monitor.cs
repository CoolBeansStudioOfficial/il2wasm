// expect: before\nUnhandled exception. System.InvalidOperationException: A finalizer would block on a lock that the code it interrupted holds (the finalizer runs inline, at the release that freed its object).\n
// SPEC 4.4: a finalizer that would block on a lock the code it interrupted holds is reported to the host and ends the
// instance (FinalizerThread.CheckBlock, from Monitor's wait): the finalizer runs inline, so that code cannot go on to
// release it. (Under .NET this program waits for ever: Main holds the lock while it waits for the finalizer, which waits
// for the lock; the oracle cannot run it, so the expected text is il2wasm's report.) A wait with a timeout is no block:
// it times out (TryEnter with 0 and with 10 ms both fail), and the finalizer goes on to the wait without one.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Probe
{
    public static readonly object Gate = new();
    ~Probe()
    {
        bool a = Monitor.TryEnter(Gate), b = Monitor.TryEnter(Gate, 10);
        if (!a && !b) Console.WriteLine("before");
        Monitor.Enter(Gate);
        Console.WriteLine("entered (never printed)");
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make() { _ = new Probe(); }

    static void Main()
    {
        lock (Probe.Gate)
        {
            Make();
            GC.Collect(); GC.WaitForPendingFinalizers();
        }
        Console.WriteLine("after (never printed)");
    }
}
