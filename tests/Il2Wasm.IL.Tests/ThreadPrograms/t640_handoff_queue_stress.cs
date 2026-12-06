// The handoff scene of tools/frames-threads (handoffN) at volume: work items made on the main thread pass to three workers
// through a ConcurrentQueue with no lock, each worker processes them into results it hands back through a second
// ConcurrentQueue, and the main thread, while it waits for a round's results, takes and processes items itself. Every
// item and result is made on one thread and freed on another (or on the same one, when the main thread helps). The sums
// do not depend on which thread did which item; an item lost, processed twice or freed while in use shows in them, and
// the program holds nothing at the end.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;

sealed class Job { public int Id; public int[] Data = null!; public string Label = ""; }
sealed class JobResult { public int Id; public long Sum; public string Text = ""; }

static class P
{
    static readonly string[] s_labels = "ore wood stone iron gold gem fish meat herb cloth rope nail plank brick glass coal".Split(' ');
    static readonly ConcurrentQueue<Job> s_in = new();
    static readonly ConcurrentQueue<JobResult> s_out = new();
    static uint s_seed = 777;
    static uint Next() { s_seed = s_seed * 1664525u + 1013904223u; return s_seed >> 8; }
    static int s_byWorkers;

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

    static bool Work(out bool stop)
    {
        stop = false;
        if (!s_in.TryDequeue(out var j)) return false;
        if (j.Id < 0) { stop = true; return false; }
        s_out.Enqueue(Process(j));
        return true;
    }

    static void Main()
    {
        const int Workers = 3, Rounds = 400, PerRound = 64;
        var threads = new Thread[Workers];
        for (int i = 0; i < Workers; i++)
        {
            threads[i] = new Thread(() =>
            {
                int mine = 0;
                while (true)
                {
                    if (Work(out bool stop)) { mine++; continue; }
                    if (stop) break;
                    Thread.Yield();
                }
                Interlocked.Add(ref s_byWorkers, mine);
            });
            threads[i].Start();
        }
        long sum = 0, ids = 0, text = 0;
        for (int r = 0; r < Rounds; r++)
        {
            for (int i = 0; i < PerRound; i++)
            {
                var d = new int[48 + (int)(Next() & 15)];
                for (int k = 0; k < d.Length; k++) d[k] = (int)(Next() & 1023);
                s_in.Enqueue(new Job { Id = r * PerRound + i, Data = d, Label = s_labels[Next() & 15] });
            }
            for (int i = 0; i < PerRound; i++)
            {
                JobResult? res;
                while (!s_out.TryDequeue(out res)) if (!Work(out _)) Thread.Yield();
                sum += res.Sum; ids += res.Id; text += res.Text.Length;
            }
        }
        for (int i = 0; i < Workers; i++) s_in.Enqueue(new Job { Id = -1 });
        for (int i = 0; i < Workers; i++) threads[i].Join();
        Console.WriteLine("sum " + sum + " ids " + ids + " text " + text);
        Console.WriteLine("left " + s_in.Count + " " + s_out.Count + " workers did at most all: " + (s_byWorkers <= Rounds * PerRound));
    }
}
