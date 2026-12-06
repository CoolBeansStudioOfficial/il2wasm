// live: 0
// string.Intern from several threads at once (Boundary/InternPool.cs, the pool under its lock): workers released together
// intern equal fresh strings, each its own copy of one text: every copy interns to one object, the first that joined the pool,
// and a literal's text to the literal on every thread. The pooled objects are then held and dropped by every worker at once,
// many times (their counts are touched by all the workers: they are no worker's own).
using System;
using System.Threading;

static class Program
{
    const int N = 4, Texts = 10, Rounds = 2000;

    static void Main()
    {
        var got = new string[N][];
        var threads = new Thread[N];
        int ready = 0;
        for (int t = 0; t < N; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                Interlocked.Increment(ref ready);
                while (Volatile.Read(ref ready) < N) Thread.SpinWait(1);
                var mine = new string[Texts];
                var held = new string[Texts];
                for (int r = 0; r < Rounds; r++)
                    for (int i = 0; i < Texts; i++)
                    {
                        string copy = string.Concat("pooled-", i.ToString());
                        string pooled = string.Intern(copy);
                        if (r == 0) mine[i] = pooled;
                        else if (!ReferenceEquals(pooled, mine[i]) || !ReferenceEquals(string.IsInterned(copy), pooled)) mine[i] = null;
                        held[(i + r) % Texts] = pooled;
                    }
                got[me] = mine;
            });
        }
        foreach (var th in threads) th.Start();
        foreach (var th in threads) th.Join();
        bool one = true;
        for (int k = 0; k < Texts; k++)
            for (int t = 0; t < N; t++) one &= got[t][k] != null && ReferenceEquals(got[t][k], got[0][k]);
        Console.WriteLine("one object per text: " + one);
        Console.WriteLine("the main thread's copy interns to it: " + ReferenceEquals(string.Intern(string.Concat("pooled-", "3")), got[0][3]));
        string lit = "pooled-literal";
        var seen = new bool[N];
        for (int t = 0; t < N; t++) { int me = t; threads[t] = new Thread(() => seen[me] = ReferenceEquals(string.Intern(string.Concat("pooled-", "literal")), lit)); threads[t].Start(); }
        foreach (var th in threads) th.Join();
        Console.WriteLine("the literal on every thread: " + string.Join(",", seen));
    }
}
