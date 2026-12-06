// expect: before\nUnhandled exception. System.InvalidOperationException: thrown by a finalizer\n
// SPEC 4.4 (docs/MEMORY-IR.md 6.9, Q12): an exception that escapes a finalizer ends the process under .NET; under
// il2wasm the finalizer runs inline, and the exception is reported to the host and ends the instance
// (FinalizerThread.Escaped): nothing after the release runs. The oracle cannot run this in the test's process (it
// would end it), so the expected text is what .NET's crash prints first: the output before, then the exception.
// A finalizer that catches its own exception goes on as any code does.
using System;
using System.Runtime.CompilerServices;

sealed class Quiet
{
    public static string? Seen;
    ~Quiet()
    {
        try { throw new InvalidOperationException("caught inside"); }
        catch (InvalidOperationException e) { Seen = e.Message; }
    }
}

sealed class Loud
{
    ~Loud() => throw new InvalidOperationException("thrown by a finalizer");
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void MakeQuiet() { _ = new Quiet(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void MakeLoud() { _ = new Loud(); }

    static void Main()
    {
        MakeQuiet();
        GC.Collect(); GC.WaitForPendingFinalizers();
        if (Quiet.Seen == "caught inside") Console.WriteLine("before");
        MakeLoud();
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("after (never printed)");
    }
}
