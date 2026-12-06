// SPEC 4.4: a finalizer runs inline, at the release that frees its object, but as .NET's finalizer thread
// (Boundary/FinalizerThread.cs, docs/MEMORY-IR.md 6.9): Thread.CurrentThread there is a thread of its own (id 2, a
// background thread with no name, not the pool's), with its own [ThreadStatic] values and AsyncLocal state, kept from one
// finalizer to the next; the code it interrupted keeps its own. Printed only after GC.Collect and
// GC.WaitForPendingFinalizers, where .NET has run them on its finalizer thread. The ids themselves are not printed: .NET 11
// gives its finalizer thread 1 and the main thread 2 (SPEC 4.4 has the finalizer thread's 2, the main thread's 1).
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Probe
{
    [ThreadStatic] public static int t_value;
    [ThreadStatic] public static string? t_text;
    public static readonly AsyncLocal<string?> s_flow = new();
    public static string? Seen;
    public static Thread? FinThread;
    public static bool SameThread;
    public static int MainId;

    ~Probe()
    {
        var t = Thread.CurrentThread;
        SameThread = FinThread == null || ReferenceEquals(FinThread, t);
        FinThread = t;
        Seen = "id is main's " + (t.ManagedThreadId == MainId) + " env same " + (Environment.CurrentManagedThreadId == t.ManagedThreadId) + " bg " + t.IsBackground
            + " name " + (t.Name ?? "null") + " pool " + t.IsThreadPoolThread + " tls " + t_value + " " + (t_text ?? "null")
            + " flow " + (s_flow.Value ?? "null");
        t_value += 77;
        t_text = "finalizer's";
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make() { _ = new Probe(); }

    static void Main()
    {
        Probe.t_value = 5;
        Probe.t_text = "main's";
        Probe.s_flow.Value = "main";
        var main = Thread.CurrentThread;
        Probe.MainId = main.ManagedThreadId;
        Make();
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Probe.Seen);
        Console.WriteLine("main id kept " + (Thread.CurrentThread.ManagedThreadId == Probe.MainId) + " same " + ReferenceEquals(main, Thread.CurrentThread)
            + " bg " + main.IsBackground + " tls " + Probe.t_value + " " + Probe.t_text + " flow " + Probe.s_flow.Value);
        Make();
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Probe.Seen);
        Console.WriteLine("one finalizer thread " + Probe.SameThread + ", not main " + !ReferenceEquals(Probe.FinThread, main));
        Console.WriteLine("main again tls " + Probe.t_value + " " + Probe.t_text + " id kept " + (Environment.CurrentManagedThreadId == Probe.MainId));
    }
}
