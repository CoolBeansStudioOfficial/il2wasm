// S3 piece tokens (docs/design/SHIFT-3.md 2.2): the worker's array from Make is also written through a span (an address in
// its elements, which the token solve reads and writes by type): the clone of that call is turned off, so its Items are
// the type's and may be anything stored through the span. Behaviour is the same; the analysis is the type's.
// escape: shared Item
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
        s_handed = Make(6, 10);
        long seen = 0, own = 0;
        var t = new Thread(() =>
        {
            var mine = Make(6, 1);
            Span<Item> s = mine;
            s[2] = s_handed[3];
            foreach (var x in mine) own += x.V;
            foreach (var x in s_handed) seen += x.V;
        });
        t.Start();
        t.Join();
        Console.WriteLine(seen + " " + own + " " + ReferenceEquals(s_handed[3], s_handed[3]));
    }
}
