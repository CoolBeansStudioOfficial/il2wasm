// live: 0
// The lock-heavy shape: a Dictionary shared by four threads under one lock, each adding, reading and removing its own
// keys 50,000 times, while a fifth thread waits on the same object with a timeout and is pulsed now and then: the
// dictionary ends with exactly the keys that were kept, and the waiter saw both pulses and timeouts end its waits.
using System;
using System.Collections.Generic;
using System.Threading;

static class Program
{
    static readonly Dictionary<int, string> s_map = new();
    static volatile bool s_stop;

    static void Main()
    {
        var ts = new List<Thread>();
        long[] found = new long[4];
        for (int t = 0; t < 4; t++)
        {
            int id = t;
            ts.Add(new Thread(() =>
            {
                for (int i = 0; i < 50000; i++)
                {
                    int key = id * 1000000 + i;
                    lock (s_map) s_map[key] = "v" + (i & 255);
                    lock (s_map) if (s_map.TryGetValue(key - 1, out var v)) found[id] += v.Length;
                    if ((i & 1) == 1) lock (s_map) s_map.Remove(key - 1);
                    if ((i & 1023) == 0) lock (s_map) Monitor.Pulse(s_map);
                }
            }));
        }
        int woken = 0, timedOut = 0;
        var waiter = new Thread(() =>
        {
            lock (s_map)
                while (!s_stop) { if (Monitor.Wait(s_map, 2)) woken++; else timedOut++; }
        });
        waiter.Start();
        foreach (var t in ts) t.Start();
        foreach (var t in ts) t.Join();
        // (now only timeouts can end its waits; let it see a few, then a last pulse)
        Thread.Sleep(30);
        lock (s_map) { s_stop = true; Monitor.Pulse(s_map); }
        waiter.Join();
        long f = 0; foreach (var x in found) f += x;
        Console.WriteLine("keys " + s_map.Count + " found " + (f > 0) + " waiter pulsed " + (woken > 0) + " timed out " + (timedOut > 0));
    }
}
