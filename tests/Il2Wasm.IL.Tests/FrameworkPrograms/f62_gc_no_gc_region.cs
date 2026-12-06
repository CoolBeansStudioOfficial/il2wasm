// GC.TryStartNoGCRegion and EndNoGCRegion as .NET's (SPEC 4.4): a region starts once, ends once; a collection induced
// in it, allocating past its size, or asking for another ends it, and EndNoGCRegion then finds none in progress. The
// full GC notification: argument checks, NotApplicable before it is registered, a timed wait with none coming.
// GCSettings as .NET reports them. (The oracle runs in the test process: no size its GC would commit memory for.)
using System;
using System.Runtime;

static class Program
{
    static object? s_sink;

    static void Try(string what, Action a)
    {
        try { a(); Console.WriteLine(what + ": ok"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + " " + e.Message); }
    }

    static void Main()
    {
        Try("end without a region", () => GC.EndNoGCRegion());
        Try("start with size 0", () => GC.TryStartNoGCRegion(0));
        Try("start with lohSize above totalSize", () => GC.TryStartNoGCRegion(1000, 2000));

        int g2 = GC.CollectionCount(2);
        Console.WriteLine("start: " + GC.TryStartNoGCRegion(1024 * 1024));
        Console.WriteLine("starting collected: " + (GC.CollectionCount(2) > g2));
        Console.WriteLine("latency mode in the region: " + GCSettings.LatencyMode);
        Try("start again", () => GC.TryStartNoGCRegion(1024 * 1024));
        int g0 = GC.CollectionCount(0);
        for (int i = 0; i < 100; i++) s_sink = new byte[100];
        Console.WriteLine("no collection in the region: " + (GC.CollectionCount(0) == g0));
        Try("end", () => GC.EndNoGCRegion());
        Try("end again", () => GC.EndNoGCRegion());

        GC.TryStartNoGCRegion(1024 * 1024);
        GC.Collect();
        Try("end after a collection", () => GC.EndNoGCRegion());
        Try("end after that", () => GC.EndNoGCRegion());

        GC.TryStartNoGCRegion(1024 * 1024);
        for (int i = 0; i < 64 * 1024; i++) s_sink = new byte[1000];
        s_sink = null;
        Try("end after allocating past it", () => GC.EndNoGCRegion());
        Try("end after that", () => GC.EndNoGCRegion());

        Try("register 0", () => GC.RegisterForFullGCNotification(0, 10));
        Try("register 100", () => GC.RegisterForFullGCNotification(10, 100));
        Console.WriteLine("approach, not registered: " + GC.WaitForFullGCApproach(0));
        Console.WriteLine("complete, not registered: " + GC.WaitForFullGCComplete(0));
        Try("approach -2", () => GC.WaitForFullGCApproach(-2));
        Try("register 10, 10", () => GC.RegisterForFullGCNotification(10, 10));
        Try("approach in 0 ms", () => Console.WriteLine("  " + GC.WaitForFullGCApproach(0)));
        Try("complete in 20 ms", () => Console.WriteLine("  " + GC.WaitForFullGCComplete(20)));
        Try("cancel", () => GC.CancelFullGCNotification());
        Try("approach after cancel", () => Console.WriteLine("  " + GC.WaitForFullGCApproach(0)));

        Try("callback outside a region", () => GC.RegisterNoGCRegionCallback(1000, () => { }));
        GC.TryStartNoGCRegion(1024 * 1024);
        Try("callback of size 0", () => GC.RegisterNoGCRegionCallback(0, () => { }));
        // (256 KB, not 1000 bytes: .NET refuses a callback whose size the region has already allocated, and the oracle is
        // .NET in a loaded test process, whose own allocations since the region started (the size-0 call's exception, the
        // runtime's) passed 1000 bytes there: "Allocated memory exceeds specified memory"; il2wasm allocates nothing behind
        // the program's back)
        Try("callback", () => GC.RegisterNoGCRegionCallback(256 * 1024, () => { }));
        Try("callback again", () => GC.RegisterNoGCRegionCallback(256 * 1024, () => { }));
        Try("set the latency mode in a region", () => GCSettings.LatencyMode = GCLatencyMode.Batch);
        Try("end", () => GC.EndNoGCRegion());

        Console.WriteLine("server GC: " + GCSettings.IsServerGC);
        Console.WriteLine("latency mode: " + GCSettings.LatencyMode);
        foreach (var mode in new[] { GCLatencyMode.Batch, GCLatencyMode.LowLatency, GCLatencyMode.SustainedLowLatency, GCLatencyMode.Interactive, GCLatencyMode.NoGCRegion, (GCLatencyMode)9 })
            Try("set " + mode, () => { GCSettings.LatencyMode = mode; Console.WriteLine("  " + GCSettings.LatencyMode); });
        Console.WriteLine("LOH compaction: " + GCSettings.LargeObjectHeapCompactionMode);
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        Console.WriteLine("LOH compaction set: " + GCSettings.LargeObjectHeapCompactionMode);
        GC.Collect(0);
        Console.WriteLine("after Collect(0): " + GCSettings.LargeObjectHeapCompactionMode);
        GC.Collect();
        Console.WriteLine("after Collect(): " + GCSettings.LargeObjectHeapCompactionMode);

        // the large object heap is generation 2 from the start
        Try("generation of null", () => GC.GetGeneration(null!));
        Console.WriteLine("generation of a new object: " + GC.GetGeneration(new object()));
        Console.WriteLine("generation of byte[100000]: " + GC.GetGeneration(new byte[100000]));
        Console.WriteLine("generation of byte[1000]: " + GC.GetGeneration(new byte[1000]));
        Console.WriteLine("generation of a 50,000 char string: " + GC.GetGeneration(new string('a', 50000)));
        Console.WriteLine("generation of a 40,000 char string: " + GC.GetGeneration(new string('a', 40000)));
        Console.WriteLine("AllocateArray pinned: " + GC.AllocateArray<int>(10, pinned: true).Length + ", uninitialized pinned: " + GC.AllocateUninitializedArray<long>(5, pinned: true).Length);
        Try("RefreshMemoryLimit", () => GC.RefreshMemoryLimit());
    }
}
