// gc-stress
// Reads of the allocator's state around an allocation are each read again: the redundant-load pass took two inlined
// GC.CollectionCount reads around a `new` for one value (a NewObj is not a call whose effects it saw), so a collection stress
// build (--gc-stress) said no collection had happened (NetWasm's RuntimeCloneRootsGcTests probe, with a class of the
// program's own replacing what a static held; f127 probes with `new object()`, whose load it did not merge). The same holds
// for GC.GetAllocatedBytesForCurrentThread, and in a loop that allocates until the count moves.
using System;
using System.Runtime.CompilerServices;

public sealed class Box
{
    public int Value;
}

static class Program
{
    static Box? Probe;

    static void Main()
    {
        Probe = new Box();
        var collections = GC.CollectionCount(0);
        Probe = new Box { Value = 42 };
        bool counted = GC.CollectionCount(0) != collections;
        Console.WriteLine(RuntimeFeature.IsDynamicCodeSupported || counted ? "counted" : "not counted");
        Console.WriteLine(Probe.Value);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Probe = new Box { Value = 7 };
        Console.WriteLine(GC.GetAllocatedBytesForCurrentThread() > before);
        Console.WriteLine(Probe.Value);

        // (bounded: .NET collects on its own schedule, the stress build at every allocation)
        int start = GC.CollectionCount(0), rounds = 0;
        while (GC.CollectionCount(0) == start && rounds < 50_000_000) { Probe = new Box { Value = rounds }; rounds++; }
        Console.WriteLine(GC.CollectionCount(0) != start);
    }
}
