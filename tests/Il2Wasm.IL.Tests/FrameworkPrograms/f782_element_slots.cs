// Stores into the elements of arrays of structs (Memory/StoreKinds.cs InPlainElement): `arr[i].F = x` (ldelema, stfld),
// `arr[i].Inner.F = x` (through a struct field), `arr[i] = s` (a whole struct through its address and as stelem),
// `arr[i] = default` (initobj), `ref var e = ref arr[i]` then a store, in a program that has cycle groups. An array of
// structs that no cycle can pass through (Slot[], Holder[]: what they hold never holds them) is plain: its stores are
// the plain ones. One that a cycle can pass through (Link[], held by Node, which a Link holds) keeps the linked stores,
// and its cycles are collected. SharedArrayPool's thread-local buckets (an array of structs, every interpolated
// string's rent and return) are the case that asked the run time each time. Each object is let go when .NET lets it go:
// the finalizers' counts are printed after each part.
// IL2WASM_NO_ELEMENT_SLOTS=1: the run time asks for every such store, as before.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Thing
{
    public static int Live;
    public readonly string Name;
    public Thing(string n) { Name = n; Live++; }
    ~Thing() { Live--; }
    public override string ToString() => Name;
}

struct Inner { public Thing? T; public int N; }
struct Slot { public string? S; public object? O; public Inner In; }
struct Holder { public Slot A; public Slot B; }

struct Link { public Node? To; public int W; }
sealed class Node
{
    public static int Live;
    public Link[] Out = new Link[3];
    public Node() { Live++; }
    ~Node() { Live--; }
}

static class Program
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Plain(int n)
    {
        var slots = new Slot[n];
        for (int i = 0; i < n; i++)
        {
            slots[i].S = "s" + i;
            slots[i].O = new Thing("o" + i);
            slots[i].In.T = new Thing("t" + i);
            slots[i].In.N = i;
        }
        slots[1] = new Slot { S = "whole", O = slots[2].O, In = new Inner { T = new Thing("w"), N = 7 } };   // the old Things go
        slots[3] = default;                                                                                  // initobj
        ref var e = ref slots[4];
        e.O = "a string now";
        e.In = slots[0].In;                                                                                  // a struct field through an address
        var copy = slots[5];
        slots[6] = copy;                                                                                     // stelem of a struct
        slots[5].In.T = null;
        string r = "";
        foreach (var s in slots) r += (s.S ?? "-") + ":" + (s.O?.ToString() ?? "-") + ":" + (s.In.T?.ToString() ?? "-") + ":" + s.In.N + " ";
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Nested()
    {
        var hs = new Holder[3];
        hs[0].A.In.T = new Thing("x");
        hs[0].B = hs[0].A;
        hs[1].A = new Slot { O = new Thing("y"), S = "y" };
        hs[2] = hs[1];
        hs[1].A.O = hs[0].A.In.T;
        hs[0].A = default;
        return $"{hs[0].B.In.T} {hs[1].A.O} {hs[2].A.O} {hs[2].A.S}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Cycles()
    {
        // (Link[] is on a cycle: Node -> Link[] -> Node; its element stores stay linked and the groups are collected)
        var a = new Node(); var b = new Node(); var c = new Node();
        a.Out[0].To = b; b.Out[1] = new Link { To = c, W = 3 }; c.Out[2].To = a;
        ref var l = ref a.Out[1];
        l.To = a; l.W = 9;
        b.Out[0] = a.Out[1];
        c.Out[0] = default;
        return a.Out[0].To!.Out[1].W + a.Out[1].W;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Pool()
    {
        int sum = 0;
        for (int i = 0; i < 200; i++)
        {
            string line = $"item {i} of {200} ({i * 3}%) {new Thing("p" + i)}";
            sum += line.Length;
        }
        var arr = ArrayPool<char>.Shared.Rent(100);
        ArrayPool<char>.Shared.Return(arr);
        var again = ArrayPool<char>.Shared.Rent(100);
        Console.WriteLine("same array again " + ReferenceEquals(arr, again));
        ArrayPool<char>.Shared.Return(again);
        return sum;
    }

    static void Main()
    {
        Console.WriteLine(Plain(8));
        Collect();
        Console.WriteLine("after plain: things " + Thing.Live);
        Console.WriteLine(Nested());
        Collect();
        Console.WriteLine("after nested: things " + Thing.Live);
        Console.WriteLine("cycles " + Cycles());
        Collect();
        Console.WriteLine("after cycles: nodes " + Node.Live);
        Console.WriteLine("pool " + Pool());
        Collect();
        Console.WriteLine("after pool: things " + Thing.Live);
    }
}
