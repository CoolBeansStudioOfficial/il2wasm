// live: 0
// string.Intern from several threads at once (Boundary/InternPool.cs, the pool under its lock): every thread's copy of one
// text interns to one object, the first that joined the pool, and a literal's text to the literal on every thread.
using System;
using System.Threading;

static class Program
{
    static void Main()
    {
        const int n = 4;
        var got = new string[n][];
        var threads = new Thread[n];
        for (int t = 0; t < n; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                var mine = new string[50];
                for (int i = 0; i < mine.Length; i++) mine[i] = string.Intern(string.Concat("pooled-", (i % 10).ToString()));
                got[me] = mine;
            });
        }
        foreach (var th in threads) th.Start();
        foreach (var th in threads) th.Join();
        bool one = true;
        for (int k = 0; k < 10; k++)
        {
            var first = got[0][k];
            for (int t = 0; t < n; t++) for (int i = k; i < 50; i += 10) one &= ReferenceEquals(got[t][i], first);
        }
        Console.WriteLine("one object per text: " + one);
        string lit = "pooled-literal";
        var seen = new bool[n];
        for (int t = 0; t < n; t++) { int me = t; threads[t] = new Thread(() => seen[me] = ReferenceEquals(string.Intern(string.Concat("pooled-", "literal")), lit)); threads[t].Start(); }
        foreach (var th in threads) th.Join();
        Console.WriteLine("the literal on every thread: " + string.Join(",", seen));
    }
}
