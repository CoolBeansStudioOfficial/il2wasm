// Arm counts (docs/design/SHIFT-2.md 2.4, piece moves): a borrowed phi with a null arm whose one use is a store that
// takes a count, `Label = c ? words[i] : null` (frames bigdrop's Item), is Owned instead: the borrowed arm is counted on
// its edge and the null arm counts nothing, where the store counted on every pass. The words are made at run time (not
// literals), the items outlive the array they were read from, and are read after it is dropped. A literal arm and a
// phi stored into a static and an element take the same path; a phi used twice keeps its borrow.
// IL2WASM_TAKES_BREAK=1: the borrowed arm is not counted either; the items' words are freed with the array (fails).
using System;
using System.Text;

sealed class Item { public Item? Next; public string? Label; public long V; }

static class Program
{
    static string?[] s_words = new string?[16];
    static Item? s_world;
    static string? s_last;
    static string?[] s_slots = new string?[8];

    static string Word(int i) => new StringBuilder().Append("w").Append(i * 7).Append('-').Append(i).ToString();

    static void Build(int n)
    {
        for (int i = 0; i < n; i++)
        {
            var it = new Item { Next = s_world, Label = (i & 3) == 0 ? s_words[i & 15] : null, V = i };
            s_world = it;
            s_last = (i & 1) == 0 ? s_words[(i + 1) & 15] : null;
            s_slots[i & 7] = i % 3 == 0 ? null : s_words[(i + 2) & 15];
        }
    }

    static int Twice(int i)
    {
        string? w = (i & 1) == 0 ? s_words[i & 15] : null;
        var a = new Item { Label = w };
        var b = new Item { Label = w, Next = a };
        return (b.Label?.Length ?? 0) + (b.Next!.Label?.Length ?? 0);
    }

    static string Lit(int i) => new Item { Label = (i & 1) == 0 ? "even" : null }.Label ?? "odd";

    static void Main()
    {
        for (int i = 0; i < 16; i++) s_words[i] = Word(i);
        Build(40);
        int twice = 0;
        for (int i = 0; i < 10; i++) twice += Twice(i);
        // (the array goes; only the items, s_last and s_slots hold the words now)
        for (int i = 0; i < 16; i++) s_words[i] = null;
        s_words = new string?[16];
        for (int i = 0; i < 16; i++) s_words[i] = Word(100 + i);
        var sb = new StringBuilder();
        int count = 0;
        for (var it = s_world; it != null; it = it.Next) { if (it.Label != null) sb.Append(it.Label).Append(' '); count++; }
        Console.WriteLine(count + ": " + sb.ToString());
        Console.WriteLine("last " + (s_last ?? "null"));
        Console.WriteLine("slots " + string.Join(",", Array.ConvertAll(s_slots, s => s ?? "null")));
        Console.WriteLine("twice " + twice + " " + Lit(2) + " " + Lit(3));
        s_world = null;
        Build(8);
        int len = 0;
        for (var it = s_world; it != null; it = it.Next) len += it.Label?.Length ?? 0;
        Console.WriteLine("again " + len);
    }
}
