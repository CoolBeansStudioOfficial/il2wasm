// A reference read through a field of the struct a ref argument names (`this` of a struct method: _owner._items in an
// enumerator's MoveNext) is a strict borrow, held only while nothing between its load and its last use can write. A store of
// a number or of a struct of numbers there (`_index++`, `_current = new KeyValuePair<int, int>(...)`) overwrites no reference,
// so the borrow holds (Memory/Borrows.cs UncountedStore, IL2WASM_NO_STRICT_NUMBER_STORES). A store of a reference into the
// path (the owner's array replaced, the struct's owner replaced) still breaks it: the old array is freed only after its last
// read. Dictionary's own enumerator, with a change during the walk (InvalidOperationException, .NET's message).
using System;
using System.Collections.Generic;

sealed class Owner
{
    public int[] Items;
    public string[] Names;
    public int Version;
    public Owner(int n) { Items = new int[n]; Names = new string[n]; for (int i = 0; i < n; i++) { Items[i] = i * 3; Names[i] = "n" + i; } }
}

struct Pair { public int A; public long B; }

struct Walker
{
    Owner _owner;
    int _index;
    Pair _last;
    public int Seen;
    public Walker(Owner o) { _owner = o; _index = 0; _last = default; Seen = 0; }

    public bool Next(out int value)
    {
        ref int slot = ref _owner.Items[0];
        while ((uint)_index < (uint)_owner.Items.Length)
        {
            ref int item = ref _owner.Items[_index++];
            Seen++;
            _last = new Pair { A = item, B = (long)item * 2 };
            if ((item & 1) == 0) { value = item + _last.A + slot; return true; }
        }
        value = -1;
        return false;
    }

    // (a reference stored into the path between the load and the last use: the old array stays alive to its last read)
    public int Replace()
    {
        var names = _owner.Names;
        _index = names.Length;
        _owner.Names = new string[] { "fresh" };
        _owner.Version++;
        return names[0].Length + names[names.Length - 1].Length + _owner.Names[0].Length;
    }

    public string Swap(Owner other)
    {
        string first = _owner.Names[0];
        _owner = other;
        _index = 1;
        return first + "/" + _owner.Names[0];
    }
}

static class Program
{
    static void Main()
    {
        var w = new Walker(new Owner(9));
        long sum = 0;
        while (w.Next(out int v)) sum += v;
        Console.WriteLine(sum + " " + w.Seen);
        Console.WriteLine(w.Replace());
        Console.WriteLine(w.Swap(new Owner(2)));

        var d = new Dictionary<int, int>();
        for (int i = 0; i < 50; i++) d[i * 7 % 31] = i;
        for (int i = 0; i < 31; i += 3) d.Remove(i);
        long s = 0;
        foreach (var kv in d) s += kv.Key * 100 + kv.Value;
        Console.WriteLine(s + " " + d.Count);
        var names = new Dictionary<string, string> { ["a"] = "x", ["b"] = "y" };
        foreach (var kv in names) Console.Write(kv.Key + "=" + kv.Value + " ");
        Console.WriteLine();
        try
        {
            foreach (var kv in d) if (kv.Key > 10) d[kv.Key + 100] = 1;
        }
        catch (InvalidOperationException e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }
    }
}
