// live: 0
// Shift 2 piece 4b, step 1: stores through an element address of an array in hand (ldelema then stind, a ref
// parameter's store inlined into its caller, and ldelema of a struct element then stfld of its reference) link on that
// array, as a store through it does, instead of asking the run time for the slot's object (Rt.SlotOwner). Each round
// closes two cycles through such stores; both must be collected when the round's locals go. A store through ldelema on
// a covariant array (a Derived[] seen as Node[]) fails its exact-type check as in .NET, and leaks nothing.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

struct Pair { public Node A; public int K; }

class Node : Tracked
{
    public string Name;
    public Node[] Kids = new Node[2];
    public Pair[] Pairs = new Pair[2];
}

class Derived : Node { }

static class P
{
    static void Put(ref Node slot, Node v) => slot = v;
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void PutFar(ref Node slot, Node v) => slot = v;

    static void Round(int i)
    {
        var a = new Node { Name = "a" + i };
        var b = new Node { Name = "b" + i };
        ref Node r = ref a.Kids[0];
        r = b;
        Put(ref b.Kids[1], a);
        b.Pairs[0].A = a;
        b.Pairs[0].K = i;
        a.Pairs[1].A = b;
        var c = new Node { Name = "c" + i };
        PutFar(ref c.Kids[0], c);
        Console.WriteLine(a.Kids[0].Name + " " + b.Kids[1].Name + " " + b.Pairs[0].A.Name + " " + a.Pairs[1].A.Name + " " + c.Kids[0].Name + " " + b.Pairs[0].K);
        // (overwritten: the old values let go through the same stores)
        r = null;
        b.Pairs[0].A = b;
        Console.WriteLine((a.Kids[0] == null) + " " + b.Pairs[0].A.Name);
    }

    static int Main()
    {
        for (int i = 0; i < 3; i++) Round(i);
        Node[] arr = new Derived[1];
        try
        {
            ref Node e = ref arr[0];
            e = new Node { Name = "x" };
            Console.WriteLine("stored");
        }
        catch (ArrayTypeMismatchException) { Console.WriteLine("mismatch"); }
        var d = (Derived[])arr;
        ref Derived f = ref d[0];
        f = new Derived { Name = "y" };
        Console.WriteLine(d[0].Name);
        f = null;
        return 0;
    }
}
