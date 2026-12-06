// Loads that are not takes (docs/design/SHIFT-2.md 2.4, piece moves): the slot overwritten on one path only (the other
// path keeps the object in the slot and in the loaded value: two counts), the slot read again before its overwrite,
// the loaded value stored back, an element overwritten at another index, a call between the load and the overwrite.
// Each must keep both counts. IL2WASM_TAKES_BREAK=1 makes them takes (the line through a branch, the window rule
// off, the load's count kept): a double free or a leak.
using System;

sealed class Cell { public Cell? Next; public int V; public Cell(int v) { V = v; } }

static class Program
{
    static Cell? s_head;
    static Cell?[] s_slots = new Cell?[8];
    static int s_calls;

    static void Fill(int n) { s_head = null; for (int i = 0; i < n; i++) s_head = new Cell(i) { Next = s_head }; }
    static int Len(Cell? c) { int n = 0; for (; c != null; c = c.Next) n++; return n; }
    static void Touch() => s_calls++;

    // overwritten when `drop`, kept otherwise
    static int OnePathThen(bool drop)
    {
        var x = s_head;
        if (drop) s_head = null;
        return Len(x) * 10 + Len(s_head);
    }

    static int OnePathElse(bool keep)
    {
        var x = s_head;
        if (keep) s_calls++; else s_head = null;
        return Len(x) * 10 + Len(s_head);
    }

    // the slot read between the load and the overwrite
    static int ReadBetween()
    {
        var x = s_head;
        var y = s_head;
        s_head = y!.Next;
        return Len(x) + Len(y);
    }

    // the loaded value stored back
    static int StoreBack()
    {
        var x = s_head;
        s_head = x;
        return Len(x);
    }

    // another element overwritten
    static int OtherIndex(int i)
    {
        var x = s_slots[i];
        s_slots[i + 1] = null;
        return x?.V ?? -1;
    }

    // a call between
    static int CallBetween()
    {
        var x = s_head;
        Touch();
        s_head = new Cell(99);
        return Len(x);
    }

    static void Main()
    {
        Fill(5); Console.WriteLine($"then drop: {OnePathThen(true)}");
        Fill(5); Console.WriteLine($"then keep: {OnePathThen(false)}");
        Fill(4); Console.WriteLine($"else keep: {OnePathElse(true)}");
        Fill(4); Console.WriteLine($"else drop: {OnePathElse(false)}");
        Fill(6); Console.WriteLine($"read between: {ReadBetween()}, left {Len(s_head)}");
        Fill(3); Console.WriteLine($"store back: {StoreBack()}, left {Len(s_head)}");
        for (int i = 0; i < 8; i++) s_slots[i] = new Cell(i * 7);
        Console.WriteLine($"other index: {OtherIndex(2)} {OtherIndex(3)} {s_slots[3]?.V ?? -1} {s_slots[4]?.V ?? -1}");
        Fill(2); Console.WriteLine($"call between: {CallBetween()}, {s_head!.V}, calls {s_calls}");
        s_head = null; Array.Clear(s_slots);
        Console.WriteLine("done");
    }
}
