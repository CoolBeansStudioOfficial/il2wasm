// live: 1
// Monitor.Wait gives up the lock at every depth and takes it back at the depth it had: the waiter entered three times
// lets another thread in while it waits, and after the wait three exits let it go and a fourth throws. A Wait that times
// out takes the lock back only once its holder lets go (its result is still false); a pulse that comes before the
// timeout makes it true, and the timeout then counts no more (the waiter waits for the lock as long as it is held).
using System;
using System.Diagnostics;
using System.Threading;

static class Program
{
    static readonly object s_o = new object();
    static volatile int s_phase;

    static void Main()
    {
        // 1. depth kept across a wait that another thread pulses
        var t = new Thread(() =>
        {
            while (s_phase == 0) Thread.Sleep(1);
            lock (s_o) { Console.WriteLine("other thread got in while the waiter waited"); s_phase = 2; Monitor.Pulse(s_o); }
        });
        t.Start();
        Monitor.Enter(s_o); Monitor.Enter(s_o); Monitor.Enter(s_o);
        s_phase = 1;
        bool got = false;
        while (s_phase != 2) got = Monitor.Wait(s_o, 5000);
        Console.WriteLine("pulsed: " + got + ", entered: " + Monitor.IsEntered(s_o));
        Monitor.Exit(s_o); Monitor.Exit(s_o);
        Console.WriteLine("after two exits entered: " + Monitor.IsEntered(s_o));
        Monitor.Exit(s_o);
        try { Monitor.Exit(s_o); } catch (SynchronizationLockException) { Console.WriteLine("fourth exit threw"); }
        t.Join();

        // 2. a timeout while another thread holds the lock: the wait returns false, after the holder lets go
        s_phase = 0;
        var holder = new Thread(() =>
        {
            lock (s_o) { s_phase = 1; Thread.Sleep(150); s_phase = 3; }
        });
        lock (s_o)
        {
            holder.Start();
            var sw = Stopwatch.StartNew();
            bool r = Monitor.Wait(s_o, 30);
            Console.WriteLine("timed out: " + !r + ", the holder had let go: " + (s_phase == 3) + ", waited at least 100 ms: " + (sw.ElapsedMilliseconds >= 100));
        }
        holder.Join();

        // 3. a pulse before the timeout, then the pulser keeps the lock past the timeout: true
        s_phase = 0;
        var pulser = new Thread(() =>
        {
            while (s_phase == 0) Thread.Sleep(1);
            lock (s_o) { Monitor.Pulse(s_o); Thread.Sleep(100); s_phase = 4; }
        });
        pulser.Start();
        lock (s_o)
        {
            s_phase = 1;
            bool r = Monitor.Wait(s_o, 40);
            Console.WriteLine("pulsed before the timeout: " + r + ", came back after the pulser let go: " + (s_phase == 4));
        }
        pulser.Join();

        // 4. many short timeouts in a row, nobody pulsing
        int f = 0;
        lock (s_o) for (int i = 0; i < 50; i++) if (!Monitor.Wait(s_o, 1)) f++;
        Console.WriteLine("short timeouts: " + f);
    }
}
