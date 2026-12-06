// live: 2
// thread-class: shared Job
// Shift 3, piece handoff (the trust boundary's contract, docs/TRUST-BOUNDARY.md): a worker makes each job, keeps a weak handle
// to it and hands the job over a queue; the main thread takes the job and then reads the worker's weak handle back. The queue
// alone would make Job Sendable, but the weak handle lets a second thread count the job while its taker holds it, so the
// handle's store (the boundary's own store of the job's address) makes the job no unique value: Job stays Shared.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Job { public int Id; public int[] Data; public Job(int id) { Id = id; Data = new int[] { id, id * 2 }; } }

sealed class Channel<T> where T : class
{
    readonly Queue<T> _items = new();
    public void Put(T item) { lock (_items) { _items.Enqueue(item); Monitor.Pulse(_items); } }
    public T Take() { lock (_items) { while (_items.Count == 0) Monitor.Wait(_items); return _items.Dequeue(); } }
}

static class Program
{
    static readonly Channel<Job> Jobs = new();
    static readonly WeakReference<Job>?[] Handles = new WeakReference<Job>?[1000];

    static void Main()
    {
        var worker = new Thread(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                var j = new Job(i);
                Volatile.Write(ref Handles[i], new WeakReference<Job>(j));
                Jobs.Put(j);
            }
        });
        worker.Start();
        int same = 0; long sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            var j = Jobs.Take();
            sum += j.Data[0] + j.Data[1];
            if (Volatile.Read(ref Handles[i])!.TryGetTarget(out var t) && ReferenceEquals(t, j)) same++;
        }
        worker.Join();
        Console.WriteLine("same " + same + " sum " + sum);
    }
}
