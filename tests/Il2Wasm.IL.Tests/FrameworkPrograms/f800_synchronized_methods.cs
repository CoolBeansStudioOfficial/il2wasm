// [MethodImpl(MethodImplOptions.Synchronized)] (ECMA-335 II.23.1.11) on one thread: an instance method holds `this`'s lock and a static one its
// type's RuntimeType object (a generic type's own instantiation), on every path out: a return from several places, a value returned, a switch, a
// try/catch/finally of its own, a filter, a loop of short branches, an exception that escapes; reentry (recursion, one synchronized method calling
// another); a lambda and a virtual override; the lock released after each, so Monitor.TryEnter from the caller succeeds.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

class Counter
{
    public int Count;
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Add(int n) { Count += n; return Monitor.IsEntered(this) ? Count : -1; }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string Pick(int k)
    {
        if (k < 0) return "negative " + Monitor.IsEntered(this);
        switch (k)
        {
            case 0: return "zero";
            case 1: return "one";
            case 2: break;
            default: return "many " + Monitor.IsEntered(this);
        }
        int s = 0;
        for (int i = 0; i < 10; i++) if ((i & 1) == 0) s += i;
        return "two " + s;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Throw(string why) { Count++; throw new InvalidOperationException(why + " " + Monitor.IsEntered(this)); }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string Guarded(int k)
    {
        try
        {
            if (k == 1) throw new ArgumentException("one");
            if (k == 2) throw new FormatException("two");
            return "none";
        }
        catch (ArgumentException e) when (e.Message == "one") { return "filtered " + Monitor.IsEntered(this); }
        catch (FormatException) { return "caught " + Monitor.IsEntered(this); }
        finally { Count += 100; }
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Depth(int n) => n == 0 ? (Monitor.IsEntered(this) ? 0 : -1000) : 1 + Depth(n - 1);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Outer() => Add(1) + (Monitor.IsEntered(this) ? 1000 : 0);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public ref int Slot() => ref Count;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Each(Action<int> f) { for (int i = 0; i < 3; i++) f(i); }
}

class Base { public virtual string Who() => "base"; }
class Derived : Base
{
    [MethodImpl(MethodImplOptions.Synchronized)]
    public override string Who() => "derived " + Monitor.IsEntered(this) + " " + base.Who();
}

static class Statics
{
    public static int Hits;
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static bool Hit() { Hits++; return Monitor.IsEntered(typeof(Statics)); }
}

class Box<T>
{
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Held() => typeof(T).Name + " " + Monitor.IsEntered(typeof(Box<T>)) + " " + Monitor.IsEntered(typeof(Box<string>)) + " " + Monitor.IsEntered(typeof(Box<int>));

    [MethodImpl(MethodImplOptions.Synchronized)]
    public T Same(T x) => Monitor.IsEntered(this) ? x : default!;
}

static class Program
{
    static bool Free(object o)
    {
        if (!Monitor.TryEnter(o)) return false;
        Monitor.Exit(o);
        return !Monitor.IsEntered(o);
    }

    static void Main()
    {
        var c = new Counter();
        Console.WriteLine("add: " + c.Add(2) + " " + c.Add(3) + " free " + Free(c));
        foreach (int k in new[] { -1, 0, 1, 2, 3 }) Console.WriteLine("pick " + k + ": " + c.Pick(k));
        try { c.Throw("why"); } catch (InvalidOperationException e) { Console.WriteLine("threw: " + e.Message + ", free " + Free(c) + ", held " + Monitor.IsEntered(c)); }
        for (int k = 0; k < 3; k++) Console.WriteLine("guarded " + k + ": " + c.Guarded(k) + " free " + Free(c));
        Console.WriteLine("depth: " + c.Depth(5) + " outer: " + c.Outer() + " free " + Free(c));
        c.Slot() = 7;
        Console.WriteLine("slot: " + c.Count + " free " + Free(c));
        c.Each(i => Console.WriteLine("each " + i + " held " + Monitor.IsEntered(c)));
        Base b = new Derived();
        Console.WriteLine("virtual: " + b.Who() + " free " + Free(b));
        Console.WriteLine("static: " + Statics.Hit() + " " + Statics.Hit() + " hits " + Statics.Hits + " free " + Free(typeof(Statics)));
        Console.WriteLine("generic: " + Box<int>.Held() + " / " + Box<string>.Held() + " free " + Free(typeof(Box<int>)) + " " + Free(typeof(Box<string>)));
        var bs = new Box<string>();
        Console.WriteLine("generic instance: " + bs.Same("x") + " " + new Box<int>().Same(4) + " free " + Free(bs));
        // a lock someone else holds is the method's lock too: held here, the method still enters (reentry on the same thread)
        lock (c) Console.WriteLine("inside lock: " + c.Add(1));
        Console.WriteLine("count: " + c.Count);
    }
}
