// The release of a range of references of an exact element type (Lower/ReleaseRanges.cs): Array.Clear, List's
// RemoveRange, Clear and RemoveAt, an array's own destruction, for a sealed class (its destruction written in the
// range's loop) and string (a leaf), beside a class that is not sealed (the generic range). Each element dies when its
// last reference goes, and not before: an element also held elsewhere lives on (count above one), literals and
// interned strings are never freed, an element's own fields are let go (a field whose object is held elsewhere stays,
// one only it holds goes), nested lists of exact elements go with their holder, the same object in several slots dies
// with its last slot, and nulls are skipped. Weak references tell which objects are gone after a collection.
// IL2WASM_NO_EXACT_RANGES=1: the generic range.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Leaf { public int V; }
sealed class Part { public string Tag = ""; public Leaf? L; public int V; public List<Part>? Kids; public object? Any; }
class Open { public string Tag = ""; public Leaf? L; }
sealed class Closed : Open { public Leaf? M; }

static class Program
{
    static readonly List<WeakReference> s_weak = new();
    static readonly List<string> s_names = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static T Track<T>(T o, string name) where T : class { s_weak.Add(new WeakReference(o)); s_names.Add(name); return o; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Part MakePart(int i, Leaf? shared)
    {
        var p = Track(new Part { V = i, Tag = (i % 3) switch { 0 => "lit", 1 => ("t" + i), _ => string.Intern("in" + (i % 2)) } }, "part" + i);
        p.L = shared ?? Track(new Leaf { V = i }, "leaf" + i);
        if (i % 4 == 0) p.Kids = new List<Part> { Track(new Part { V = 100 + i }, "kid" + i) };
        if (i % 5 == 0) p.Any = Track(new Leaf { V = -i }, "any" + i);
        return p;
    }

    static Part? s_keep;
    static Leaf? s_keepLeaf;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Lists()
    {
        var shared = Track(new Leaf { V = 7 }, "shared");
        s_keepLeaf = Track(new Leaf { V = 8 }, "kept-leaf");
        var list = new List<Part>();
        for (int i = 0; i < 24; i++) list.Add(MakePart(i, i % 6 == 1 ? shared : i % 6 == 2 ? s_keepLeaf : null));
        list.Add(null!);
        list.Add(list[3]); // (the same object twice)
        s_keep = list[5];
        long sum = 0;
        foreach (var p in list) if (p != null) sum += p.V + p.Tag.Length + (p.L?.V ?? 0);
        list.RemoveRange(10, 8);
        sum += list.Count;
        list.RemoveAt(0);
        Array.Clear(new Part[0]);
        var arr = list.ToArray();
        Array.Clear(arr, 2, 3);
        list.Clear();
        sum += arr.Length;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Strings()
    {
        var words = "a bb ccc dddd".Split(' ');
        var many = new string[40];
        for (int i = 0; i < many.Length; i++) many[i] = i % 4 == 0 ? "literal" : i % 4 == 1 ? words[i % 4] : (i * 3).ToString();
        int n = 0;
        foreach (var s in many) n += s.Length;
        Array.Clear(many, 0, 20);
        var l = new List<string>(many);
        l.RemoveRange(20, 10);
        n += l.Count + words.Length;
        return n;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Opens()
    {
        var a = new Open[] { Track(new Open { Tag = "o" }, "open"), Track(new Closed { M = Track(new Leaf(), "closed-m") }, "closed"), null! };
        var c = new Closed[] { Track(new Closed { L = Track(new Leaf(), "c-l") }, "c0"), Track(new Closed(), "c1") };
        int n = a.Length + c.Length;
        Array.Clear(a);
        return n;
    }

    static void Main()
    {
        Console.WriteLine(Lists());
        Console.WriteLine(Strings());
        Console.WriteLine(Opens());
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        for (int i = 0; i < s_weak.Count; i++) Console.WriteLine(s_names[i] + " " + s_weak[i].IsAlive);
        Console.WriteLine(s_keep!.V + " " + s_keep.Tag + " " + s_keep.L!.V + " " + s_keepLeaf!.V);
    }
}
