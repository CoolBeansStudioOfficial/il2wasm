// live: 0
// Handoff slots (shift 3, SHIFT-3.md 2.3; lowering by piece counts): items made on one thread are handed to workers
// through a Queue<T> under a lock (every load of its array's elements is a take, every store a put of a fresh item, and
// SetCapacity's Array.Copy a move), and their results come back the same way. The queue starts small, so it grows
// while items are in it. Every item and result is freed exactly once (the leak check; checked mode poisons freed memory).
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Item { public int Id; public int[] Data = null!; public string Tag = ""; }
sealed class Result { public int Id; public long Sum; }

sealed class Channel<T> where T : class
{
    readonly Queue<T> _q = new Queue<T>(2);
    bool _closed;
    public void Put(T item) { lock (_q) { _q.Enqueue(item); Monitor.Pulse(_q); } }
    public void Close() { lock (_q) { _closed = true; Monitor.PulseAll(_q); } }
    public T? Take()
    {
        lock (_q)
        {
            while (_q.Count == 0 && !_closed) Monitor.Wait(_q);
            return _q.Count > 0 ? _q.Dequeue() : null;
        }
    }
}

static class Program
{
    static void Main()
    {
        var work = new Channel<Item>();
        var results = new Channel<Result>();
        var workers = new Thread[3];
        for (int w = 0; w < workers.Length; w++)
        {
            workers[w] = new Thread(() =>
            {
                Item? it;
                while ((it = work.Take()) != null)
                {
                    long s = it.Tag.Length;
                    foreach (int x in it.Data) s += x;
                    results.Put(new Result { Id = it.Id, Sum = s });
                }
            });
            workers[w].Start();
        }
        const int N = 3000;
        long expect = 0;
        for (int i = 0; i < N; i++)
        {
            var data = new int[i % 17 + 1];
            for (int k = 0; k < data.Length; k++) data[k] = i + k;
            foreach (int x in data) expect += x;
            var tag = "item" + (i % 10);
            expect += tag.Length;
            work.Put(new Item { Id = i, Data = data, Tag = tag });
        }
        long got = 0; int count = 0;
        for (int i = 0; i < N; i++) { var r = results.Take()!; got += r.Sum; count++; }
        work.Close();
        foreach (var t in workers) t.Join();
        Console.WriteLine(count);
        Console.WriteLine(got == expect);
    }
}
