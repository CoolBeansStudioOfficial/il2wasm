// live: 0
// A lock lives with its object, not its address: objects locked, let go and dropped, then new ones made (the allocator
// gives the freed addresses back) find no lock state left over, on this thread and on another; the same while another
// thread holds locks on long-lived objects and waits on them with timeouts (their entries stay in use meanwhile).
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Box { public int V; public Box(int v) { V = v; } }

static class Program
{
    static readonly object s_flag = new object();
    static volatile bool s_stop;

    static void Main()
    {
        var keep = new List<Box>();
        for (int i = 0; i < 40; i++) keep.Add(new Box(i));
        var busy = new Thread(() =>
        {
            int rounds = 0;
            do
            {
                foreach (var k in keep) lock (k) { k.V++; if ((k.V & 31) == 0) Monitor.Wait(k, 0); }
                rounds++;
            } while (!s_stop);
            lock (s_flag) Console.WriteLine("busy thread ran: " + (rounds > 0));
        });
        busy.Start();
        int stale = 0, otherFailed = 0;
        for (int round = 0; round < 2000; round++)
        {
            var b = new Box(round);
            if (Monitor.IsEntered(b)) stale++;
            lock (b)
            {
                lock (b) b.V++;
                if (round % 100 == 0) Monitor.Wait(b, 0);
            }
            // a lock left behind by a dropped object would show on the next object made at its address
            var c = new Box(-round);
            if (Monitor.IsEntered(c)) stale++;
            if (round % 200 == 0)
            {
                var t = new Thread(() => { if (!Monitor.TryEnter(c)) otherFailed++; else Monitor.Exit(c); });
                t.Start(); t.Join();
            }
        }
        s_stop = true;
        busy.Join();
        int sum = 0;
        foreach (var k in keep) { if (Monitor.IsEntered(k)) stale++; sum += k.V > 0 ? 1 : 0; }
        Console.WriteLine("stale locks: " + stale + ", other thread refused: " + otherFailed + ", kept objects used: " + sum);
    }
}
