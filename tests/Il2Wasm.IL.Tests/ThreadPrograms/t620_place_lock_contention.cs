// live: 0
// Place locks under contention (shift 3, SHIFT-3.md 2.4.4): eight threads load and store the reference in one static
// (one place, so one lock line) and in the elements of one small shared array (neighbouring places, which the hashed table
// spreads over lines) half a million times in all, more threads than cores, so a holder is preempted now and then and the
// others spin, then sleep on the lock word until its unlock wakes them. Every string is freed once; the loads always see
// a whole, live object.
using System;
using System.Threading;

static class Program
{
    static string s_one = "start";
    static readonly string[] s_row = { "a", "b", "c", "d", "e", "f", "g", "h" };
    static int s_bad;

    static void Main()
    {
        var ts = new Thread[8];
        for (int t = 0; t < ts.Length; t++)
        {
            int k = t;
            ts[t] = new Thread(() =>
            {
                for (int i = 0; i < 60000; i++)
                {
                    string mine = (i & 3) == 0 ? new string((char)('A' + k), 1 + (i & 7)) : s_row[(i + k) & 7];
                    s_one = mine;
                    string back = s_one;
                    if (back.Length == 0 || back.Length > 8) Interlocked.Increment(ref s_bad);
                    s_row[(i * 3 + k) & 7] = back;
                }
            });
        }
        foreach (var t in ts) t.Start();
        foreach (var t in ts) t.Join();
        Console.WriteLine(s_bad);
        Console.WriteLine(s_one.Length is > 0 and <= 8);
        Console.WriteLine(s_row.Length);
    }
}
