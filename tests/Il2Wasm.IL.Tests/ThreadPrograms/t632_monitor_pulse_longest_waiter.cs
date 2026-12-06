// live: 1
// A pulse wakes the thread that has waited longest: eight threads enter Wait one after another (each only once the one
// before it is waiting), then single pulses wake them in that order, each pulse once the woken thread has run; PulseAll
// wakes every thread of a second round; a thread that pulses and then waits does not take its own pulse.
using System;
using System.Collections.Generic;
using System.Threading;

static class Program
{
    static readonly object s_o = new object();
    static int s_waiting;
    static readonly List<int> s_order = new();

    static void Waiter(int id)
    {
        lock (s_o)
        {
            s_waiting++;
            Monitor.Wait(s_o);
            s_order.Add(id);
        }
    }

    /// <summary>Polls a condition under the lock, sleeping outside it (so the main thread never waits on the monitor).</summary>
    static void Until(Func<bool> cond)
    {
        while (true)
        {
            lock (s_o) if (cond()) return;
            Thread.Sleep(1);
        }
    }

    static void Main()
    {
        var ts = new List<Thread>();
        for (int i = 0; i < 8; i++)
        {
            int id = i;
            var t = new Thread(() => Waiter(id));
            t.Start();
            ts.Add(t);
            Until(() => s_waiting == id + 1);
        }
        for (int i = 0; i < 8; i++)
        {
            lock (s_o) Monitor.Pulse(s_o);
            int n = i + 1;
            Until(() => s_order.Count == n);
        }
        foreach (var t in ts) t.Join();
        Console.WriteLine("woken: " + string.Join(" ", s_order));

        s_order.Clear(); s_waiting = 0; ts.Clear();
        for (int i = 0; i < 6; i++) { int id = i; var t = new Thread(() => Waiter(id)); t.Start(); ts.Add(t); }
        Until(() => s_waiting == 6);
        lock (s_o) Monitor.PulseAll(s_o);
        foreach (var t in ts) t.Join();
        s_order.Sort();
        Console.WriteLine("all woken: " + string.Join(" ", s_order));

        bool otherWoke = false;
        int ready = 0;
        var other = new Thread(() => { lock (s_o) { ready = 1; Monitor.Wait(s_o); otherWoke = true; Monitor.Pulse(s_o); } });
        other.Start();
        Until(() => ready == 1);
        lock (s_o)
        {
            Monitor.Pulse(s_o);
            bool mine = Monitor.Wait(s_o, 5000);
            Console.WriteLine("pulser's own wait woken by the other: " + mine + ", other woke: " + otherWoke);
        }
        other.Join();
    }
}
