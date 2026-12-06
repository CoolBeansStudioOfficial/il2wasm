// live: 1
// Shift 2 piece 4b, step 1: a store through the address of a field that is Inside (rings of Ring close cycles through
// Holder.Val) into an object of a subclass that is no member of any group (Box: nothing leads back to a Box). It links
// on the Box, whose type has no group: Rt.ArenaLink's answer is a plain counted store, as Rt.SlotOwner's would be, and
// as `box.Val = v` is. The ring a Box holds lives as long as the Box; a ring nothing holds is collected. The checked
// build traps a release too many or a read of freed memory.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Holder : Tracked { public object Val; }

class Ring : Holder { public string Name; }

sealed class Box : Holder { public int Id; }

static class P
{
    static Box s_kept;

    static void Set(ref object slot, object v) => slot = v;
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SetFar(ref object slot, object v) => slot = v;

    static Ring MakeRing(string name)
    {
        var a = new Ring { Name = name + ".a" };
        var b = new Ring { Name = name + ".b" };
        Set(ref a.Val, b);
        Set(ref b.Val, a);
        return a;
    }

    static int Main()
    {
        for (int i = 0; i < 3; i++)
        {
            var box = new Box { Id = i };
            ref object v = ref box.Val;
            v = MakeRing("r" + i);
            Console.WriteLine(box.Id + " " + ((Ring)box.Val).Name + " " + ((Ring)((Ring)box.Val).Val).Name);
            SetFar(ref box.Val, MakeRing("s" + i));
            Console.WriteLine(((Ring)box.Val).Name);
            if (i == 1) s_kept = box;
        }
        Console.WriteLine(((Ring)s_kept.Val).Name);
        s_kept.Val = null;
        return 0;
    }
}
