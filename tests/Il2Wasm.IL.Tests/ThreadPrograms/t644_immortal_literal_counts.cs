// live: 1
// Shift 3, the immortal-literal count rule (Memory/Threads.cs, ThreadEscape.ImmortalToken): a string literal is one object
// every thread reaches (count -1, immortal), so its counts may be plain: the plain paths leave a word <= -1 alone. Four
// threads churn it through a counted loop, and through the same variables a string built at run time that all of them reach
// (s_built, kept atomic: its token is shared and not a literal) and one interned with string.Intern (the literal's object
// in .NET, its text being a literal's; il2wasm's Intern gives its argument, reported to the lead). And a shared object's string
// fields written by every thread: Name with literals and built strings mixed (the old value's release stays atomic: the slot
// holds built strings), Tag with literals alone (a held immortal value: its release may be plain; the slot is still shared).
// Each thread reads back under the lock what it wrote. The sums do not depend on the interleaving.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Holder { public string Name = ""; public string Tag = ""; }

static class Program
{
    static readonly Holder s_holder = new();

    static long Write(int seed)
    {
        long sum = 0;
        for (int i = 0; i < 4000; i++)
        {
            string name = (i & 1) == 0 ? "name-literal" : string.Concat("built-", (seed * 4000 + i).ToString());
            string tag = (i & 2) == 0 ? "tag-one" : "tag-two-literal";
            lock (s_holder)
            {
                s_holder.Name = name;
                s_holder.Tag = tag;
                sum += s_holder.Name.Length + s_holder.Tag.Length;
            }
        }
        return sum;
    }

    static string s_built = "";
    static string s_interned = "";

    static string Pick(int i) => (i & 3) switch { 0 => "alpha-literal", 1 => s_built, 2 => s_interned, _ => "beta-literal" };

    static long Churn(int seed)
    {
        long sum = 0;
        var keep = new List<string>();
        string only = "gamma-literal";
        for (int i = 0; i < 20000; i++)
        {
            string s = Pick(i + seed);
            keep.Add(s);
            if (keep.Count > 16) keep.RemoveAt(0);
            string t = (i & 1) == 0 ? only : "delta-literal";
            sum += s.Length + t.Length + keep[keep.Count / 2].Length;
        }
        return sum + keep.Count;
    }

    static void Main()
    {
        s_built = string.Concat("built-", Environment.ProcessorCount > 0 ? "at-run" : "never", "-time");
        s_interned = string.Intern(string.Concat("alpha-", "literal"));
        var results = new long[4];
        var threads = new Thread[4];
        for (int w = 0; w < threads.Length; w++)
        {
            int me = w;
            threads[w] = new Thread(() => results[me] = Churn(me) + Write(me));
            threads[w].Start();
        }
        foreach (var t in threads) t.Join();
        Console.WriteLine("interned " + s_interned + " built " + s_built);
        Console.WriteLine("sums " + string.Join(" ", results));
        lock (s_holder) { s_holder.Name = "done"; s_holder.Tag = "done-tag"; }
        Console.WriteLine("holder " + s_holder.Name + " " + s_holder.Tag);
    }
}
