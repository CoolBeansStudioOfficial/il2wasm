// S3 piece tokens (docs/design/SHIFT-3.md 2.2, clone tokens at fresh-result calls): Make returns a new array of new Items,
// a fresh result. The worker's own call keeps its Items to itself; the main thread's call hands its array to the worker
// through a static. Each call of Make gets tokens of its own for the array and the Items stored in it, so only the handed
// call's Items may be shared: of the Item's three tokens (Make's allocation, one clone per call) one is shared.
// (IL2WASM_NO_CLONE_TOKENS=1: the analysis says 1/1, the output is the same.)
// escape: shared Item
// tokens: Item 1/3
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

    static Item[] Make(int n, int b)
    {
        var a = new Item[n];
        for (int i = 0; i < n; i++) a[i] = new Item(b + i);
        return a;
    }

    static void Main()
    {
        s_handed = Make(8, 100);
        long seen = 0, own = 0;
        var t = new Thread(() =>
        {
            var mine = Make(16, 1);
            for (int r = 0; r < 1000; r++) foreach (var x in mine) own += x.V;
            foreach (var x in s_handed) seen += x.V;
        });
        t.Start();
        t.Join();
        Console.WriteLine(seen + " " + own);
    }
}
