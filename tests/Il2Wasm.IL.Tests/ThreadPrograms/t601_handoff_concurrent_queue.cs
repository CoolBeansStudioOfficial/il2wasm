// live: 0
// Shift 3, piece handoff: items made on one thread and freed on another through a ConcurrentQueue, no lock. Its segments'
// slots are structs read through addresses (Volatile, Interlocked): not a handoff key, so the items stay Shared, and the
// program must behave exactly as before. Every item is taken once, whatever the interleaving.
using System;
using System.Collections.Concurrent;
using System.Threading;

sealed class Item { public int Id; public int[] Payload; public Item(int id) { Id = id; Payload = new int[] { id, id * 2, id * 3 }; } }

static class Program
{
    static void Main()
    {
        var q = new ConcurrentQueue<Item>();
        const int N = 20000;
        long[] sums = new long[2];
        int[] counts = new int[2];
        bool done = false;
        var takers = new Thread[2];
        for (int t = 0; t < 2; t++)
        {
            int me = t;
            takers[t] = new Thread(() =>
            {
                while (true)
                {
                    if (q.TryDequeue(out var it)) { sums[me] += it.Payload[0] + it.Payload[2]; counts[me]++; continue; }
                    if (Volatile.Read(ref done) && q.IsEmpty) break;
                    Thread.Yield();
                }
            });
            takers[t].Start();
        }
        for (int i = 0; i < N; i++) q.Enqueue(new Item(i));
        Volatile.Write(ref done, true);
        foreach (var t in takers) t.Join();
        Console.WriteLine("taken " + (counts[0] + counts[1]) + " sum " + (sums[0] + sums[1]));
    }
}
