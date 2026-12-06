// live: 0
// Sixteen threads wait on one object, some with timeouts that run out while pulses come: every wait ends (by a pulse or
// its timeout), each waiter comes back holding the lock alone, and a final PulseAll wakes whoever is still waiting.
using System;
using System.Threading;

static class Program
{
    static readonly object s_o = new object();
    static int s_generation, s_inside, s_bad, s_done;

    static void Main()
    {
        var ts = new Thread[16];
        for (int i = 0; i < ts.Length; i++)
        {
            int id = i;
            ts[i] = new Thread(() =>
            {
                for (int round = 0; round < 300; round++)
                {
                    lock (s_o)
                    {
                        int g = s_generation;
                        while (s_generation == g)
                            if (!Monitor.Wait(s_o, (id & 1) == 0 ? -1 : 1 + (round & 3))) break;
                        if (++s_inside != 1) s_bad++;
                        s_inside--;
                    }
                }
                Interlocked.Increment(ref s_done);
            });
            ts[i].Start();
        }
        while (Volatile.Read(ref s_done) < ts.Length)
        {
            lock (s_o)
            {
                s_generation++;
                if ((s_generation & 1) == 0) Monitor.PulseAll(s_o); else for (int k = 0; k < 4; k++) Monitor.Pulse(s_o);
            }
            Thread.Yield();
            // waiters woken by single pulses only: the rest are woken by the next PulseAll
        }
        foreach (var t in ts) t.Join();
        Console.WriteLine("done " + s_done + " two inside " + s_bad);
    }
}
