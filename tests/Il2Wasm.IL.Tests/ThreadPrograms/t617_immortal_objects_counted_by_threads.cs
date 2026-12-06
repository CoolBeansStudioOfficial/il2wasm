// live: 0
// Immortal objects (string literals, a type's RuntimeType) counted by many threads at once (shift 3 piece counts): their
// count word never reaches zero and nothing frees them, whether the count at the site is the loop-free atomic one, the
// compare-and-swap loop or the plain one. Eight threads store the same literals into shared and private slots and drop
// them a hundred thousand times each; the literals are still whole at the end.
using System;
using System.Threading;

static class Program
{
    static object?[] s_slots = new object?[8];
    static int s_bad;

    static void Work(int k)
    {
        var mine = new object?[4];
        for (int i = 0; i < 100000; i++)
        {
            string lit = (i & 1) == 0 ? "immortal literal" : "another one";
            s_slots[(i + k) & 7] = lit;
            mine[i & 3] = lit;
            object? back = s_slots[(i + k + 3) & 7];
            if (back is string s && s.Length != 16 && s.Length != 11) Interlocked.Increment(ref s_bad);
            Type t = lit.GetType();
            mine[(i + 1) & 3] = t;
            if (t != typeof(string)) Interlocked.Increment(ref s_bad);
        }
    }

    static void Main()
    {
        var ts = new Thread[8];
        for (int k = 0; k < 8; k++) { int kk = k; ts[k] = new Thread(() => Work(kk)); ts[k].Start(); }
        foreach (var t in ts) t.Join();
        Console.WriteLine(s_bad);
        Console.WriteLine("immortal literal".Length + " " + "another one".Length);
        Console.WriteLine(typeof(string).Name);
        Array.Clear(s_slots);
        Console.WriteLine("immortal literal" + "/" + "another one");
    }
}
