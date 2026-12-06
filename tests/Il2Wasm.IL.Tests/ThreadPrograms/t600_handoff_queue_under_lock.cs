// live: 3
// thread-class: sendable Job, JobResult
// Shift 3, piece handoff (docs/design/SHIFT-3.md 2.3): work handed to a worker through a queue under a lock, the
// threads benchmark's Channel. The Jobs (and the int[] each carries, made before the put and stored nowhere else) and the
// results the worker makes are each held by one thread at a time: they move only through the queues' arrays, every load
// of which is Queue.Dequeue's take and every store Enqueue's put of a value no one else holds. So they are Sendable:
// their counts and fields are plain (piece counts' lowering). The sums do not depend on the interleaving.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

sealed class Job { public int Id; public int[] Data = null!; public string Label = ""; }
sealed class JobResult { public int Id; public long Sum; public string Text = ""; }

sealed class Channel<T> where T : class
{
    readonly Queue<T> _items = new();
    public void Put(T item) { lock (_items) { _items.Enqueue(item); Monitor.Pulse(_items); } }
    public T Take() { lock (_items) { while (_items.Count == 0) Monitor.Wait(_items); return _items.Dequeue(); } }
}

static class Program
{
    static readonly string[] s_labels = "ore wood stone iron gold gem fish meat".Split(' ');
    static readonly Channel<Job> In = new();
    static readonly Channel<JobResult> Out = new();

    static JobResult Process(Job j)
    {
        long sum = 0;
        var copy = new List<int>(j.Data.Length);
        foreach (var v in j.Data) { sum += v; if ((v & 3) != 0) copy.Add(v); }
        copy.Sort();
        var sb = new StringBuilder(j.Label);
        for (int i = 0; i < copy.Count; i += 8) sb.Append(':').Append(copy[i]);
        return new JobResult { Id = j.Id, Sum = sum + copy.Count, Text = sb.ToString() };
    }

    static void Main()
    {
        var workers = new Thread[2];
        for (int w = 0; w < workers.Length; w++)
        {
            workers[w] = new Thread(() =>
            {
                while (true)
                {
                    var j = In.Take();
                    if (j.Id < 0) break;
                    Out.Put(Process(j));
                }
            });
            workers[w].Start();
        }
        uint seed = 777;
        long check = 0;
        for (int f = 0; f < 40; f++)
        {
            for (int i = 0; i < 64; i++)
            {
                seed = seed * 1664525u + 1013904223u;
                var d = new int[48 + (int)(seed >> 8 & 15)];
                for (int k = 0; k < d.Length; k++) { seed = seed * 1664525u + 1013904223u; d[k] = (int)(seed >> 8 & 1023); }
                In.Put(new Job { Id = f * 64 + i, Data = d, Label = s_labels[(int)(seed >> 12) & 7] });
            }
            for (int i = 0; i < 64; i++) { var r = Out.Take(); check += r.Sum + r.Text.Length + (r.Id & 7); }
        }
        for (int w = 0; w < workers.Length; w++) In.Put(new Job { Id = -1 });
        foreach (var t in workers) t.Join();
        Console.WriteLine("check " + check);
    }
}
