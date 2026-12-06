// expect: before\nUnhandled exception. System.InvalidOperationException: A finalizer would block on a lock that the code it interrupted holds (the finalizer runs inline, at the release that freed its object).\n
// SPEC 4.4, as f663 but for System.Threading.Lock (the manifest's edit of Lock.cs calls FinalizerThread.CheckBlock
// before its wait): a finalizer that would block on a Lock the code it interrupted holds is reported to the host and ends
// the instance. (Under .NET this program waits for ever; the expected text is il2wasm's report.)
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Probe
{
    public static readonly Lock Latch = new();
    ~Probe()
    {
        if (!Latch.TryEnter()) Console.WriteLine("before");
        Latch.Enter();
        Console.WriteLine("entered (never printed)");
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make() { _ = new Probe(); }

    static void Main()
    {
        using (Probe.Latch.EnterScope())
        {
            Make();
            GC.Collect(); GC.WaitForPendingFinalizers();
        }
        Console.WriteLine("after (never printed)");
    }
}
