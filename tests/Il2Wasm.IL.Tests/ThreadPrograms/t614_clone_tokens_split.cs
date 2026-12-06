// S3 piece tokens (docs/design/SHIFT-3.md 2.2, the pchurn1 case): a worker splits a string of its own once and reads the
// words in a loop (the words reach no other thread: their counts are plain); the main thread splits another and hands
// the array to the worker. The words are the same and so is the output whichever counts they get.
using System;
using System.Text;
using System.Threading;

sealed class Worker
{
    readonly string[] _words = "ore wood stone iron gold gem fish meat".Split(' ');
    public static string[] Handed = Array.Empty<string>();
    public long Sum;

    public void Run()
    {
        for (int r = 0; r < 2000; r++) Sum += _words[r & 7].Length;
        foreach (var w in Handed) Sum += w.Length * 1000;
    }
}

static class Program
{
    static void Main()
    {
        Worker.Handed = "alpha,beta,gamma".Split(',');
        var w = new Worker();
        var t = new Thread(w.Run);
        t.Start();
        t.Join();
        var sb = new StringBuilder();
        foreach (var s in Worker.Handed) sb.Append(s).Append('|');
        Console.WriteLine(w.Sum + " " + sb);
    }
}
