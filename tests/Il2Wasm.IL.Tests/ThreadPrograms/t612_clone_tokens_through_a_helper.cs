// S3 piece tokens (docs/design/SHIFT-3.md 2.2): Wrap returns what Make returns, and Make an array Inner made and Make
// filled: a chain of fresh-result calls, each with a clone of its own, carries the caller's tokens down to the stores.
// The worker's call keeps its Items; the main thread's hands them over: of the Item's four tokens (Make's allocation,
// Make's clone in Wrap, one clone per call of Wrap) one is shared.
// (IL2WASM_NO_CLONE_TOKENS=1: every Item token is shared, the output is the same.)
// escape: shared Item
// tokens: Item 1/4
using System;
using System.Threading;

sealed class Item
{
    public int V;
    public Item(int v) { V = v; }
}

static class Program
{
    static Item[] s_handed = Array.Empty<Item>();

    static Item[] Inner(int n) => new Item[n];

    static Item[] Make(int n, int b)
    {
        var a = Inner(n);
        for (int i = 0; i < a.Length; i++) a[i] = new Item(b + i);
        return a;
    }

    static Item[] Wrap(int n, int b) => Make(n, b);

    static void Main()
    {
        s_handed = Wrap(4, 50);
        long seen = 0, own = 0;
        var t = new Thread(() =>
        {
            var mine = Wrap(12, 3);
            for (int r = 0; r < 500; r++) foreach (var x in mine) own += x.V;
            foreach (var x in s_handed) seen += x.V;
        });
        t.Start();
        t.Join();
        Console.WriteLine(seen + " " + own);
    }
}
