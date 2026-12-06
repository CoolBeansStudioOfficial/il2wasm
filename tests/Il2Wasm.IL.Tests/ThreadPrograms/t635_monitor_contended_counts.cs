// live: 0
// Four threads bump counters under locks 200,000 times each: a lock entered twice over (reentrant), two locks nested in
// one order, TryEnter with and without a timeout falling back to Enter; no update is lost and nobody is ever inside a
// lock with another thread.
using System;
using System.Threading;

static class Program
{
    static readonly object s_a = new object(), s_b = new object();
    static long s_x, s_y;
    static int s_inA, s_bad, s_tries;

    static void Work(int id)
    {
        for (int i = 0; i < 200000; i++)
        {
            switch ((i + id) & 3)
            {
                case 0:
                    lock (s_a) lock (s_a) { if (++s_inA != 1) s_bad++; s_x++; s_inA--; }
                    break;
                case 1:
                    lock (s_a) { if (++s_inA != 1) s_bad++; lock (s_b) s_y++; s_inA--; }
                    break;
                case 2:
                    if (!Monitor.TryEnter(s_a)) { Interlocked.Increment(ref s_tries); Monitor.Enter(s_a); }
                    try { if (++s_inA != 1) s_bad++; s_x++; s_inA--; } finally { Monitor.Exit(s_a); }
                    break;
                default:
                    bool t = false;
                    try { Monitor.TryEnter(s_b, 1, ref t); if (!t) Monitor.Enter(s_b, ref t); s_y++; } finally { if (t) Monitor.Exit(s_b); }
                    break;
            }
        }
    }

    static void Main()
    {
        var ts = new Thread[4];
        for (int i = 0; i < 4; i++) { int id = i; ts[i] = new Thread(() => Work(id)); ts[i].Start(); }
        foreach (var t in ts) t.Join();
        Console.WriteLine("x " + s_x + " y " + s_y + " two inside " + s_bad + " held after: " + (Monitor.IsEntered(s_a) || Monitor.IsEntered(s_b)));
    }
}
