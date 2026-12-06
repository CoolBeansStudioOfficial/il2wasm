// Takes (docs/design/SHIFT-2.md 2.4, piece moves): a load of a slot that is overwritten before anything can read the
// slot again moves the slot's count into the loaded value (MethodPlan.Loads[load] = Take) and the overwrite releases
// nothing (Stores[store] = InitAfterTake). Push-front on a static (frames bigdrop's `new Item { Next = s_world };
// s_world = it`, with calls and throwing operations between the load and the overwrite) and on a field, then a drop of
// the whole list; a throw from between the load and the overwrite must leave the list intact.
// IL2WASM_TAKES_BREAK=1 skips the overwrite's sinking and the window check: the list is freed while still held (a
// checked trap, or a leak report at exit).
using System;

sealed class Item { public Item? Next; public int[] Data = null!; public string? Label; public long V; }
sealed class Holder { public Item? Head; public int Count; }

static class Program
{
    static Item? s_world;
    static int s_count;
    static ulong s_seed = 12345;
    static readonly string[] s_words = ["alpha", "beta", "gamma", "delta"];

    static long Next() { s_seed = s_seed * 6364136223846793005UL + 1442695040888963407UL; return (long)(s_seed >> 33); }

    static void PushStatic(int i)
    {
        var it = new Item { Next = s_world, Data = new int[4 + (int)(Next() & 7)], Label = (i & 3) == 0 ? s_words[i & 3] : null, V = Next() };
        it.Data[0] = i;
        s_world = it;
        s_count++;
    }

    static void PushField(Holder h, int i)
    {
        var it = new Item { Next = h.Head, Data = new int[1 + (i & 3)] };
        it.Data[0] = i;
        h.Head = it;
        h.Count++;
    }

    // a throw between the load of the slot and its overwrite: the slot keeps its list
    static void PushOrThrow(int i, int size)
    {
        var it = new Item { Next = s_world, Data = new int[size] };
        it.Data[0] = i;
        s_world = it;
        s_count++;
    }

    static long Sum(Item? it)
    {
        long sum = 0;
        for (; it != null; it = it.Next) sum += it.Data[0] + it.Data.Length + (it.Label?.Length ?? 0);
        return sum;
    }

    static void Main()
    {
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 200; i++) PushStatic(i);
            Console.WriteLine($"static: {s_count} items, sum {Sum(s_world)}");
            try { PushOrThrow(7, -1); } catch (OverflowException) { Console.WriteLine("overflow: the list is kept"); }
            Console.WriteLine($"static after the throw: {s_count} items, sum {Sum(s_world)}");
            PushOrThrow(9, 2);
            Console.WriteLine($"static after a push: {s_count} items, sum {Sum(s_world)}");
            s_world = null; s_count = 0;
        }
        var h = new Holder();
        for (int i = 0; i < 100; i++) PushField(h, i);
        Console.WriteLine($"field: {h.Count} items, sum {Sum(h.Head)}");
        h.Head = h.Head!.Next!.Next;
        Console.WriteLine($"field after dropping two: sum {Sum(h.Head)}");
        h.Head = null;
        Console.WriteLine("done");
    }
}
