// A multicast delegate whose first target collects, and a delegate to a method whose type initializer collects: the
// arguments the caller passed are still whole when the later target reads them (NetWasm's
// DelegateInvocationGcTests.InvokerKeepsArgumentsAcrossMulticastTargetsAndTypeInitializers, its values only: when the
// witness's finalizer runs after the call is timing the CLR leaves open, SPEC 4.4).
using System;
using System.Runtime.CompilerServices;

public delegate int Probe(Witness witness, string label);

public sealed class Witness
{
    public static int Finalized;
    public int Id;
    public int Value;
    ~Witness() => Finalized |= 1 << Id;
}

public static class Initialized
{
    private static readonly int Ready = Setup();

    static Initialized() { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Setup()
    {
        Program.Collect();
        return 1;
    }

    public static int Read(Witness witness, string label) => witness.Value + label.Length - Ready;
}

public static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Collect()
    {
        for (var round = 0; round < 3; round++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CollectFirst(Witness witness, string label) { Collect(); return -1; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Read(Witness witness, string label) => witness.Value + label.Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Witness Fresh(int id, int value) => new() { Id = id, Value = value };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Label() => new('x', 1);

    static void Main()
    {
        Probe multicast = CollectFirst;
        multicast += Read;
        Console.WriteLine(multicast(Fresh(1, 41), Label()));
        Probe initialized = Initialized.Read;
        Console.WriteLine(initialized(Fresh(2, 42), Label()));
    }
}
