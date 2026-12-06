// live: 1
// Shift 3, piece handoff, a racy program (SPEC 4.5): a ring of slots that producers fill with Interlocked.CompareExchange
// (a put only into an empty slot) and consumers drain with Interlocked.Exchange (a take), with no lock. Every item is
// consumed exactly once and freed exactly once whatever the interleaving (checked mode; tools/stress.mjs runs it at once
// many times).
using System;
using System.Threading;

sealed class Item { public int Value; public string Label; public Item(int v) { Value = v; Label = "i" + (v % 100); } }

static class Program
{
    static readonly Item?[] Ring = new Item?[64];
    static int s_produced, s_consumed;
    static long s_sum, s_labels;

    static void Main()
    {
        const int PerProducer = 20000;
        var threads = new Thread[4];
        for (int p = 0; p < 2; p++)
        {
            int me = p;
            threads[p] = new Thread(() =>
            {
                for (int i = 0; i < PerProducer; i++)
                {
                    var item = new Item(me * PerProducer + i);
                    int slot = (i * 7 + me) & 63;
                    while (Interlocked.CompareExchange(ref Ring[slot], item, null) != null) { slot = (slot + 1) & 63; Thread.SpinWait(4); }
                    Interlocked.Increment(ref s_produced);
                }
            });
        }
        for (int c = 2; c < 4; c++)
        {
            threads[c] = new Thread(() =>
            {
                int slot = 0;
                while (Volatile.Read(ref s_consumed) < 2 * PerProducer)
                {
                    var it = Interlocked.Exchange(ref Ring[slot], null);
                    slot = (slot + 1) & 63;
                    if (it == null) { Thread.SpinWait(4); continue; }
                    Interlocked.Add(ref s_sum, it.Value);
                    Interlocked.Add(ref s_labels, it.Label.Length);
                    Interlocked.Increment(ref s_consumed);
                }
            });
        }
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        Console.WriteLine("produced " + s_produced + " consumed " + s_consumed + " sum " + s_sum + " labels " + s_labels);
    }
}
