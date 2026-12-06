// live: 0
// Shift 2 piece 4b, step 1: a store through the address of a field declared on a class that is never a cycle group's
// member itself (an abstract base) but is Inside for its subclasses: the field's answer (Inside for every cycle-capable
// type that has it) makes it link on the object in hand, whose dynamic type is a member's. The cycles closed through
// such stores (a ref local, a ref parameter inlined and not) are collected. IL2WASM_ROOT_LINKS_BREAK=1 (the root's
// static type decides) takes them for plain stores: they leak, the negative twin.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

abstract class Base : Tracked
{
    public Base Next;
    public object Tag;
    public abstract string Name { get; }
}

class Item : Base
{
    public string N;
    public override string Name => N;
}

static class P
{
    static void Link(ref Base slot, Base v) => slot = v;
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LinkFar(ref object slot, object v) => slot = v;

    static void Round(int i) => Wire(new Item { N = "x" + i }, new Item { N = "y" + i });

    // (not inlined: the roots of the stores below are parameters whose static type is the abstract base)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Wire(Base x, Base y)
    {
        ref Base s = ref x.Next;
        s = y;
        Link(ref y.Next, x);
        LinkFar(ref y.Tag, y);
        ref object t = ref x.Tag;
        t = x;
        Console.WriteLine(x.Next.Name + " " + y.Next.Name + " " + ((Base)y.Tag).Name + " " + ((Base)x.Tag).Name);
        s = null;
        Console.WriteLine(x.Next == null);
    }

    static int Main()
    {
        for (int i = 0; i < 3; i++) Round(i);
        return 0;
    }
}
