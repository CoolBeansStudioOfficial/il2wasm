// S3 piece tokens (docs/design/SHIFT-3.md 2.2): two workers each call Make and keep what it returns to themselves. By type
// the Items of both are of one class reached by two threads; by clone token each call's Items are its own thread's, and
// Make's own allocation reaches no thread but through a call's clone: no Item token is shared.
// (IL2WASM_NO_CLONE_TOKENS=1: the analysis says 1/1, the output is the same.)
// escape: local Item
// tokens: Item 0/3
using System;
using System.Threading;

sealed class Item
{
    public int V;
    public Item(int v) { V = v; }
}

static class Program
{
    static Item[] Make(int n, int b)
    {
        var a = new Item[n];
        for (int i = 0; i < n; i++) a[i] = new Item(b + i);
        return a;
    }

    static void Main()
    {
        long one = 0, two = 0;
        var t1 = new Thread(() => { var m = Make(10, 1); for (int r = 0; r < 100; r++) foreach (var x in m) one += x.V; });
        var t2 = new Thread(() => { var m = Make(20, 7); for (int r = 0; r < 100; r++) foreach (var x in m) two += x.V; });
        t1.Start(); t2.Start();
        t1.Join(); t2.Join();
        Console.WriteLine(one + " " + two);
    }
}
