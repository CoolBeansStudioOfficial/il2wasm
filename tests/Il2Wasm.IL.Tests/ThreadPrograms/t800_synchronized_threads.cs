// live: 1
// (the lambdas' cache the statics keep: the rest is freed)
// [MethodImpl(MethodImplOptions.Synchronized)] with threads: four threads released together call an instance method on one object, a static
// method, and a generic type's static method; inside each no other thread is (a count of threads inside, and Monitor.IsEntered), and the
// plain increments inside lose nothing. A method that throws releases its lock: another thread then takes it with Monitor.TryEnter. Different
// instances and different instantiations do not share a lock.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

class Shared
{
    int _inside, _count, _overlaps;
    public int Count => _count;
    public int Overlaps => _overlaps;
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Step()
    {
        if (++_inside != 1 || !Monitor.IsEntered(this)) _overlaps++;
        int c = _count;
        Thread.SpinWait(20);
        _count = c + 1;
        _inside--;
    }
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Fail() => throw new InvalidOperationException("held " + Monitor.IsEntered(this));
}

static class Statics
{
    static int s_inside;
    public static int Count, Overlaps;
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Step()
    {
        if (++s_inside != 1 || !Monitor.IsEntered(typeof(Statics))) Overlaps++;
        int c = Count;
        Thread.SpinWait(20);
        Count = c + 1;
        s_inside--;
    }
}

static class Generic<T>
{
    static int s_inside;
    public static int Count, Overlaps;
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Step()
    {
        if (++s_inside != 1 || !Monitor.IsEntered(typeof(Generic<T>))) Overlaps++;
        int c = Count;
        Thread.SpinWait(20);
        Count = c + 1;
        s_inside--;
    }
}

static class Program
{
    const int Threads = 4, Steps = 5000;

    static void Run(Action body)
    {
        int ready = 0;
        var ts = new Thread[Threads];
        for (int k = 0; k < Threads; k++)
            ts[k] = new Thread(() => { Interlocked.Increment(ref ready); while (Volatile.Read(ref ready) < Threads) Thread.SpinWait(1); for (int i = 0; i < Steps; i++) body(); });
        foreach (var t in ts) t.Start();
        foreach (var t in ts) t.Join();
    }

    static void Main()
    {
        var s = new Shared();
        Run(s.Step);
        Console.WriteLine("instance: " + s.Count + " overlaps " + s.Overlaps);
        Run(Statics.Step);
        Console.WriteLine("static: " + Statics.Count + " overlaps " + Statics.Overlaps);
        Run(() => { Generic<int>.Step(); Generic<string>.Step(); });
        Console.WriteLine("generic: " + Generic<int>.Count + " " + Generic<string>.Count + " overlaps " + (Generic<int>.Overlaps + Generic<string>.Overlaps));

        string message = null;
        var thrower = new Thread(() => { try { s.Fail(); } catch (InvalidOperationException e) { message = e.Message; } });
        thrower.Start(); thrower.Join();
        bool taken = false;
        var taker = new Thread(() => { taken = Monitor.TryEnter(s, 5000); if (taken) Monitor.Exit(s); });
        taker.Start(); taker.Join();
        Console.WriteLine("after a throw: " + message + ", another thread takes it " + taken);

        // two instances: one thread holds the first's lock (inside Step's caller's lock), the other instance's method still runs
        var a = new Shared();
        var b = new Shared();
        bool other = false;
        lock (a)
        {
            var t = new Thread(() => { b.Step(); other = b.Count == 1; });
            t.Start(); t.Join();
        }
        Console.WriteLine("another instance's lock is its own: " + other);
    }
}
