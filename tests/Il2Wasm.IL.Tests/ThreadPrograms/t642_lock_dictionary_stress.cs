// The lock scene of tools/frames-threads (lockN) at volume: four threads share one Dictionary under one lock. Each inserts
// items of its own key range, removes the item 256 keys older and looks up a recent key of its own, counting a use, so
// its results do not depend on the interleaving while every operation contends for the lock and the dictionary's
// buckets, entries and resizes are shared. Then every thread counts into 64 shared counters, each increment replacing
// the counter object (the old one, made by whichever thread, freed by this one) under the lock: the totals are exact.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class LItem { public int Key; public string Name = ""; public int Uses; }
sealed class Counter { public int N; public string By = ""; }

static class P
{
    const int Ops = 30000, Live = 256, Range = 1000000, Threads = 4;
    static readonly Dictionary<int, LItem> s_map = new();
    static readonly Dictionary<int, Counter> s_counts = new();
    static readonly string[] s_words = "ore wood stone iron gold gem fish meat herb cloth rope nail plank brick glass coal".Split(' ');

    static long Run(int id)
    {
        uint seed = 4242 + (uint)id * 7919;
        int bas = id * Range;
        long sum = 0;
        for (int i = 0; i < Ops; i++)
        {
            seed = seed * 1664525u + 1013904223u;
            uint r = seed >> 8;
            int key = bas + i;
            var item = new LItem { Key = key, Name = s_words[r & 15] };
            lock (s_map)
            {
                s_map[key] = item;
                if (s_map.Remove(key - Live, out var old)) sum += old.Name.Length + old.Uses;
                if (s_map.TryGetValue(key - (int)((r >> 4) & (Live - 1)), out var it)) { it.Uses++; sum += it.Key & 7; }
            }
        }
        lock (s_map) for (int k = Ops - Live; k < Ops; k++) if (s_map.Remove(bas + k, out var old)) sum += old.Uses;
        string by = "t" + id;
        for (int i = 0; i < 20000; i++)
        {
            int k = (i * 7 + id) & 63;
            lock (s_counts)
            {
                s_counts.TryGetValue(k, out var c);
                s_counts[k] = new Counter { N = (c?.N ?? 0) + 1, By = by };
            }
        }
        return sum;
    }

    static void Main()
    {
        var sums = new long[Threads];
        var threads = new Thread[Threads];
        for (int i = 0; i < Threads; i++) { int id = i; threads[i] = new Thread(() => sums[id] = Run(id)); threads[i].Start(); }
        for (int i = 0; i < Threads; i++) threads[i].Join();
        for (int i = 0; i < Threads; i++) Console.WriteLine("thread " + i + " " + sums[i]);
        long total = 0, keys = 0;
        foreach (var kv in s_counts) { total += kv.Value.N; keys++; }
        Console.WriteLine("map " + s_map.Count + " counters " + keys + " total " + total);
        s_counts.Clear();
    }
}
