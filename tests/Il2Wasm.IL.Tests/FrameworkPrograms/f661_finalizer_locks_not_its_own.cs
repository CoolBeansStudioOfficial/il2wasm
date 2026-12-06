// SPEC 4.4: the locks the code a finalizer interrupted holds are not the finalizer's own (Boundary/FinalizerThread.cs):
// the finalizer runs inline, inside the lock statement whose release frees its object, yet as .NET's finalizer thread it
// does not own the Monitor or the Lock the main thread holds (TryEnter fails, IsEntered is false), and a lock of its own
// it takes and gives back as any thread. Under .NET the finalizer thread runs it while Main waits in
// GC.WaitForPendingFinalizers, still inside the lock statements.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Probe
{
    public static readonly object Gate = new();
    public static readonly Lock Latch = new();
    public static string? Seen;

    ~Probe()
    {
        bool entered = Monitor.IsEntered(Gate);
        bool took = Monitor.TryEnter(Gate);
        if (took) Monitor.Exit(Gate);
        bool held = Latch.IsHeldByCurrentThread;
        bool tookLatch = Latch.TryEnter();
        if (tookLatch) Latch.Exit();
        var own = new object();
        int depth = 0;
        lock (own) { lock (own) { depth = Monitor.IsEntered(own) ? 2 : 0; } }
        bool ownFree = !Monitor.IsEntered(own);
        var ownLatch = new Lock();
        bool ownLatchHeld;
        using (ownLatch.EnterScope()) ownLatchHeld = ownLatch.IsHeldByCurrentThread;
        Seen = "gate entered " + entered + " took " + took + "; latch held " + held + " took " + tookLatch
            + "; own lock " + depth + " free after " + ownFree + "; own latch held " + ownLatchHeld + " free after " + !ownLatch.IsHeldByCurrentThread;
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make() { _ = new Probe(); }

    static void Main()
    {
        lock (Probe.Gate)
        {
            using (Probe.Latch.EnterScope())
            {
                Make();
                GC.Collect(); GC.WaitForPendingFinalizers();
                Console.WriteLine("main still holds: gate " + Monitor.IsEntered(Probe.Gate) + ", latch " + Probe.Latch.IsHeldByCurrentThread);
            }
        }
        Console.WriteLine(Probe.Seen);
        Console.WriteLine("released: gate " + Monitor.IsEntered(Probe.Gate) + ", latch " + Probe.Latch.IsHeldByCurrentThread);
    }
}
