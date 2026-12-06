// live: 0
// Sendable objects counted hard on both sides of a handoff (shift 3, SHIFT-3.md 2.4, piece counts): a job and its parts are
// made on the main thread, handed to a worker through a locked queue, and on the worker every part is taken into locals,
// stored into the job's fields and dropped again thousands of times (each a retain and a release of a part); the job then
// comes back the same way and the main thread churns it again before it drops it. No two threads ever hold a job or a part
// at once, so their counts may be plain (IL2WASM_SENDABLE_PLAIN=1); a count raced by two threads would leak or free early
// (the leak check; checked mode poisons freed memory).
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Part { public int V; public Part? Next; }
sealed class Job { public int Id; public Part[] Parts = null!; public Part? Last; public Part? Best; public long Sum; }

sealed class Box<T> where T : class
{
    readonly Queue<T> _q = new Queue<T>();
    bool _closed;
    public void Put(T x) { lock (_q) { _q.Enqueue(x); Monitor.Pulse(_q); } }
    public void Close() { lock (_q) { _closed = true; Monitor.PulseAll(_q); } }
    public T? Take() { lock (_q) { while (_q.Count == 0 && !_closed) Monitor.Wait(_q); return _q.Count > 0 ? _q.Dequeue() : null; } }
}

static class Program
{
    static void Churn(Job j, int rounds)
    {
        for (int r = 0; r < rounds; r++)
            for (int i = 0; i < j.Parts.Length; i++)
            {
                var p = j.Parts[i];
                j.Last = p;
                if (j.Best == null || p.V > j.Best.V) j.Best = p;
                var q = p.Next ?? p;
                j.Sum += q.V;
            }
        j.Last = null;
    }

    static void Main()
    {
        var work = new Box<Job>();
        var back = new Box<Job>();
        var workers = new Thread[3];
        for (int w = 0; w < workers.Length; w++)
        {
            workers[w] = new Thread(() => { Job? j; while ((j = work.Take()) != null) { Churn(j, 20); back.Put(j); } });
            workers[w].Start();
        }
        const int N = 400;
        long expect = 0;
        for (int i = 0; i < N; i++)
        {
            var parts = new Part[i % 9 + 2];
            for (int k = 0; k < parts.Length; k++) parts[k] = new Part { V = i + k };
            for (int k = 0; k + 1 < parts.Length; k++) parts[k].Next = parts[k + 1];
            long one = 0;
            foreach (var p in parts) one += (p.Next ?? p).V;
            expect += one * 30;
            work.Put(new Job { Id = i, Parts = parts });
        }
        long got = 0; int bestOk = 0;
        for (int i = 0; i < N; i++)
        {
            var j = back.Take()!;
            Churn(j, 10);
            got += j.Sum;
            if (j.Best == j.Parts[^1]) bestOk++;
        }
        work.Close();
        foreach (var t in workers) t.Join();
        Console.WriteLine(got == expect);
        Console.WriteLine(bestOk);
    }
}
