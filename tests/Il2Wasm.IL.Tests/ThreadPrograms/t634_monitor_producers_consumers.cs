// live: 0
// A bounded queue under a lock with Wait and PulseAll, four producers and four consumers, 200,000 items: every item is
// taken once (the sum and count say so), nobody waits forever, and the queue never holds more than its bound.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Item { public int Value; public string Tag = ""; }

sealed class Bounded
{
    readonly Queue<Item> _q = new();
    readonly int _cap;
    public int Max;
    public Bounded(int cap) { _cap = cap; }
    public void Put(Item x)
    {
        lock (_q)
        {
            while (_q.Count == _cap) Monitor.Wait(_q);
            _q.Enqueue(x);
            if (_q.Count > Max) Max = _q.Count;
            Monitor.PulseAll(_q);
        }
    }
    public Item Take()
    {
        lock (_q)
        {
            while (_q.Count == 0) Monitor.Wait(_q);
            var x = _q.Dequeue();
            Monitor.PulseAll(_q);
            return x;
        }
    }
}

static class Program
{
    const int Producers = 4, Consumers = 4, PerProducer = 50000;

    static void Main()
    {
        var q = new Bounded(16);
        long[] sums = new long[Consumers];
        int[] counts = new int[Consumers];
        var threads = new List<Thread>();
        for (int p = 0; p < Producers; p++)
        {
            int pid = p;
            threads.Add(new Thread(() => { for (int i = 0; i < PerProducer; i++) q.Put(new Item { Value = pid * PerProducer + i, Tag = (i & 7) == 0 ? "t" + i : "" }); }));
        }
        for (int c = 0; c < Consumers; c++)
        {
            int cid = c;
            threads.Add(new Thread(() =>
            {
                for (int i = 0; i < Producers * PerProducer / Consumers; i++) { var x = q.Take(); sums[cid] += x.Value + x.Tag.Length; counts[cid]++; }
            }));
        }
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        long sum = 0; int count = 0;
        for (int c = 0; c < Consumers; c++) { sum += sums[c]; count += counts[c]; }
        long expect = 0;
        for (int p = 0; p < Producers; p++) for (int i = 0; i < PerProducer; i++) expect += p * PerProducer + i + ((i & 7) == 0 ? ("t" + i).Length : 0);
        Console.WriteLine("items " + count + " sum ok " + (sum == expect) + " bound kept " + (q.Max <= 16));
    }
}
