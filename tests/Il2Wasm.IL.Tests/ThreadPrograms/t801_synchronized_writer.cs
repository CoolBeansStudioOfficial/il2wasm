// live: 1
// (the lambdas' cache the statics keep: the rest is freed)
// A synchronized TextWriter (TextWriter.Synchronized, Console.Out's kind: its methods are [MethodImpl(Synchronized)]) over a StringWriter, written by
// four threads released together, 1000 lines each: every line comes out whole, once (the StringWriter itself is not thread-safe, so without the
// methods' lock the lines are torn or lost).
using System;
using System.IO;
using System.Linq;
using System.Threading;

static class Program
{
    static void Main()
    {
        var sw = new StringWriter();
        var w = TextWriter.Synchronized(sw);
        int ready = 0;
        var ts = Enumerable.Range(0, 4).Select(k => new Thread(() =>
        {
            Interlocked.Increment(ref ready);
            while (Volatile.Read(ref ready) < 4) Thread.SpinWait(1);
            for (int i = 0; i < 1000; i++) w.WriteLine("thread " + k + " line " + i);
        })).ToArray();
        foreach (var t in ts) t.Start();
        foreach (var t in ts) t.Join();
        var lines = sw.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var expected = Enumerable.Range(0, 4).SelectMany(k => Enumerable.Range(0, 1000).Select(i => "thread " + k + " line " + i)).ToHashSet();
        int whole = lines.Count(expected.Contains), distinct = lines.Distinct().Count();
        Console.WriteLine("lines " + lines.Length + ", whole " + whole + ", distinct " + distinct + ", all there " + expected.SetEquals(lines));
        // each thread's own lines in its own order
        bool ordered = Enumerable.Range(0, 4).All(k => lines.Where(l => l.StartsWith("thread " + k + " ")).Select(l => int.Parse(l[(l.LastIndexOf(' ') + 1)..])).SequenceEqual(Enumerable.Range(0, 1000)));
        Console.WriteLine("each thread's lines in order " + ordered);
    }
}
