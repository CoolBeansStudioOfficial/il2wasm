// live: 0
// Loop-free atomic counts (shift 3 piece counts, SHIFT-3.md 2.4.2): strings and arrays of ints are never a cycle group's
// member or a part, so their shared counts are one atomic add or sub. Four threads take and drop references to the same
// shared strings and arrays a hundred thousand times each, through a shared array of slots (loads and stores under the
// place locks) and through locals; every object is freed exactly once at the end (the leak and heap checks; checked
// mode poisons freed memory, so a lost or doubled count shows).
using System;
using System.Threading;

static class Program
{
    static string[] s_strings = new string[16];
    static int[][] s_arrays = new int[16][];
    static long s_sum;

    static void Work(int seed)
    {
        long sum = 0;
        var rnd = new Random(seed);
        for (int i = 0; i < 100000; i++)
        {
            int a = rnd.Next(16), b = rnd.Next(16);
            string s = s_strings[a];
            int[] arr = s_arrays[b];
            if ((i & 7) == 0) s_strings[b] = s;             // a shared slot over-stored with a shared value
            if ((i & 15) == 0) s_arrays[a] = arr;
            if ((i & 1023) == 0) s_strings[a] = new string((char)('a' + a), 3 + (i & 3));
            sum += s.Length + arr.Length;
        }
        Interlocked.Add(ref s_sum, sum);
    }

    static void Main()
    {
        for (int i = 0; i < 16; i++) { s_strings[i] = new string((char)('a' + i), 4); s_arrays[i] = new int[i + 1]; }
        var ts = new Thread[4];
        for (int t = 0; t < 4; t++) { int seed = t; ts[t] = new Thread(() => Work(seed)); ts[t].Start(); }
        foreach (var t in ts) t.Join();
        Console.WriteLine(s_sum > 0);
        int total = 0;
        foreach (var s in s_strings) total += s.Length > 0 ? 1 : 0;
        foreach (var a in s_arrays) total += a.Length > 0 ? 1 : 0;
        Console.WriteLine(total);
        s_strings = null!; s_arrays = null!;
        Console.WriteLine("done");
    }
}
