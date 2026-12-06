// A Dictionary under a lock as the meeting point of two threads: the producer inserts items (each holding a string and an
// array) under the lock, the consumer removes them under the lock in key order as they appear, sums their contents and
// lets them go. Every item is made on one thread and freed on the other, and the dictionary's entry array is reused by
// both. A third thread reads items under the lock without keeping them. The sums are exact and nothing is left.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Item { public int Key; public string Name = ""; public int[] Data = null!; }

static class P
{
    const int N = 40000;
    static readonly Dictionary<int, Item> s_map = new();
    static volatile bool s_done;

    static void Main()
    {
        long made = 0, taken = 0;
        var producer = new Thread(() =>
        {
            for (int i = 0; i < N; i++)
            {
                var d = new int[1 + (i & 15)];
                for (int k = 0; k < d.Length; k++) d[k] = i ^ k;
                var it = new Item { Key = i, Name = "item" + (i % 97), Data = d };
                long s = it.Name.Length; foreach (var v in d) s += v;
                made += s;
                lock (s_map) { s_map.Add(i, it); Monitor.PulseAll(s_map); }
                if ((i & 1023) == 0) Thread.Yield();
            }
        });
        var consumer = new Thread(() =>
        {
            for (int i = 0; i < N; i++)
            {
                Item it;
                lock (s_map) { while (!s_map.Remove(i, out it!)) Monitor.Wait(s_map); }
                long s = it.Name.Length; foreach (var v in it.Data) s += v;
                taken += s;
            }
        });
        long peeks = 0;
        var reader = new Thread(() =>
        {
            int k = 0;
            while (!s_done)
            {
                lock (s_map) { if (s_map.TryGetValue(k, out var it) && it.Key != k) peeks = -1000000; }
                k = (k + 13) % N;
                peeks++;
            }
        });
        reader.Start(); producer.Start(); consumer.Start();
        producer.Join(); consumer.Join();
        s_done = true;
        reader.Join();
        Console.WriteLine("made " + made + " taken " + taken + " left " + s_map.Count + " reader ok " + (peeks >= 0));
    }
}
