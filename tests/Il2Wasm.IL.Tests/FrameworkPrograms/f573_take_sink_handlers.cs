// The re-load-and-sink rewrite of takes (docs/design/SHIFT-2.md 2.4, piece moves; design-lead-2's conditions): a
// push-front `it = new Item { Next = s_head }; ...; s_head = it` whose store into the new item is moved to just before
// the overwrite must not be seen by a handler of a try around the window: the handler here reads the item's Next after
// a throw between the two places, and must see the old head (.NET stored it first). Also: a push-front whose window holds
// a read of the item's own Next (not moved), a finally around the window, and pushes in a loop, then the lists are
// walked and dropped.
// No push here is a take (each window holds a store of the item into a local or a throwing operation): a refusal test.
// IL2WASM_TAKES_BREAK=1: the window rule is off, so they become takes, which keep their load's retain as well (f568):
// the pushed items leak (fails).
using System;

sealed class Item { public Item? Next; public int V; public string? Tag; }

static class Program
{
    static Item? s_head;
    static Item? s_other;
    static int s_seed = 7;

    static int Compute(int i)
    {
        s_seed = s_seed * 31 + i;
        if (i % 5 == 4) throw new InvalidOperationException("compute " + i);
        return s_seed & 1023;
    }

    static void PushCaught(int i)
    {
        Item? it = null;
        try
        {
            it = new Item { Next = s_head };
            it.V = Compute(i);
            s_head = it;
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine(e.Message + ": next " + (it?.Next == null ? "null" : "v" + it.Next.V));
        }
    }

    static void PushReading(int i)
    {
        var it = new Item { Next = s_other, Tag = "t" + i };
        it.V = it.Next == null ? -1 : it.Next.V + 1;
        s_other = it;
    }

    static int s_finallies;
    static void PushFinally(int i)
    {
        try
        {
            var it = new Item { Next = s_head, V = 1000 + i };
            it.Tag = Compute(i * 2 + 1).ToString();
            s_head = it;
        }
        catch (InvalidOperationException) { s_finallies += 100; }
        finally { s_finallies++; }
    }

    static int Walk(Item? h) { int n = 0; for (var x = h; x != null; x = x.Next) n++; return n; }

    static void Main()
    {
        for (int i = 0; i < 12; i++) PushCaught(i);
        for (int i = 0; i < 6; i++) PushReading(i);
        for (int i = 0; i < 6; i++) PushFinally(i);
        Console.WriteLine("head " + Walk(s_head) + " other " + Walk(s_other) + " last " + s_other!.V + " finallies " + s_finallies);
        s_head = null;
        s_other = null;
        for (int i = 0; i < 3; i++) PushCaught(i);
        Console.WriteLine("again " + Walk(s_head));
    }
}
