// GC.SuppressFinalize and GC.ReRegisterForFinalize as the object's header bit (Rt.SetFinalized, as CoreCLR's
// BIT_SBLK_FINALIZER_RUN): a suppressed object's weak references are cleared and its finalizer does not run; suppress,
// re-register and suppress again; re-register after a finalizer brought its object back; a cycle with one member
// suppressed; the Dispose pattern; suppressing inside the finalizer; a null argument; an object no count frees (a
// string literal, a static's object); the identity hash kept. Each object dies alone (between collections in .NET).
using System;
using System.Runtime.CompilerServices;

class Res : IDisposable
{
    public static Res Saved;
    public static bool Resurrect, SuppressSelf;
    public readonly string Name;
    public Res Other;
    public Res(string name) { Name = name; }
    ~Res()
    {
        Console.WriteLine("finalizer " + Name);
        if (SuppressSelf) GC.SuppressFinalize(this);
        if (Resurrect) { Saved = this; Resurrect = false; }
    }
    public void Dispose() { Console.WriteLine("dispose " + Name); GC.SuppressFinalize(this); }
}

static class Program
{
    static readonly Res s_kept = new Res("static");
    static WeakReference s_short, s_long;

    static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Suppressed(string name)
    {
        var r = new Res(name);
        s_short = new WeakReference(r);
        s_long = new WeakReference(r, trackResurrection: true);
        int h = r.GetHashCode();
        GC.SuppressFinalize(r);
        GC.SuppressFinalize(r);
        Console.WriteLine("hash kept " + (h == r.GetHashCode()));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Toggled()
    {
        var a = new Res("re-registered");
        GC.SuppressFinalize(a);
        GC.ReRegisterForFinalize(a);
        var b = new Res("suppressed again");
        GC.SuppressFinalize(b);
        GC.ReRegisterForFinalize(b);
        GC.SuppressFinalize(b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Cycle()
    {
        var a = new Res("cycle a");
        var b = new Res("cycle b");
        a.Other = b; b.Other = a;
        GC.SuppressFinalize(a);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Disposed()
    {
        using (var r = new Res("disposed")) Console.WriteLine("using " + r.Name);
        var leaked = new Res("not disposed");
        GC.KeepAlive(leaked);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Brought() { Res.Resurrect = true; GC.KeepAlive(new Res("brought back")); }

    static void Main()
    {
        Suppressed("first");
        Collect();
        Console.WriteLine($"after suppressed: short {(s_short.Target == null ? "empty" : "set")}, long {(s_long.Target == null ? "empty" : "set")}");

        Toggled();
        Collect();
        Console.WriteLine("after toggled");

        Cycle();
        Collect();
        Console.WriteLine("after cycle");

        Disposed();
        Collect();
        Console.WriteLine("after disposed");

        Res.SuppressSelf = true;
        GC.KeepAlive(new Res("suppresses itself"));
        Collect();
        Res.SuppressSelf = false;
        Console.WriteLine("after suppresses itself");

        Brought();
        Collect();
        Console.WriteLine("saved " + Res.Saved?.Name);
        // (brought back: not finalized again unless re-registered)
        GC.ReRegisterForFinalize(Res.Saved);
        Res.Saved = null;
        Collect();
        Console.WriteLine("after re-registered brought back");

        try { GC.SuppressFinalize(null); }
        catch (ArgumentNullException e) { Console.WriteLine("null: " + e.GetType().Name + " " + e.ParamName); }
        GC.SuppressFinalize("a literal");
        GC.SuppressFinalize(s_kept);
        GC.ReRegisterForFinalize("a literal");
        Console.WriteLine("kept " + s_kept.Name + " " + "a literal".Length);
    }
}
