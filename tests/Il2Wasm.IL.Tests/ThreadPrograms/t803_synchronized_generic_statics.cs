// live: 1
// (the lambdas' cache the statics keep: the rest is freed)
// [MethodImpl(Synchronized)] on a generic type's static methods locks that instantiation's own RuntimeType: while one worker
// holds Gen<int>'s lock (inside Gen<int>.Hold), another worker runs Gen<string>.Signal at once (the two do not serialize), cannot
// take typeof(Gen<int>) but can take typeof(Gen<string>). A static synchronized method that throws, caught by its caller on a
// worker, releases its lock on the exception path: another thread then takes the type's lock, and calls the method again.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

static class Gen<T>
{
    static readonly ManualResetEventSlim s_signal = new ManualResetEventSlim(false);
    static readonly ManualResetEventSlim s_inside = new ManualResetEventSlim(false);
    public static bool Signalled, HeldInside;

    public static void WaitInside() => Gen<T>.s_inside.Wait();

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Hold<U>()
    {
        HeldInside = Monitor.IsEntered(typeof(Gen<T>)) && !Monitor.IsEntered(typeof(Gen<U>));
        s_inside.Set();
        // the other instantiation's Signal must run while this lock is held
        Signalled = Gen<U>.s_signal.Wait(10000);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Signal() => s_signal.Set();

    static int s_calls;
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static int Throw(bool fail)
    {
        s_calls++;
        if (fail) throw new InvalidOperationException(typeof(T).Name + " held " + Monitor.IsEntered(typeof(Gen<T>)));
        return s_calls;
    }
}

static class Program
{
    static void Main()
    {
        bool tookInt = true, tookString = false;
        var holder = new Thread(() => Gen<int>.Hold<string>());
        holder.Start();
        Gen<int>.WaitInside();
        var other = new Thread(() =>
        {
            tookInt = Monitor.TryEnter(typeof(Gen<int>));
            if (tookInt) Monitor.Exit(typeof(Gen<int>));
            tookString = Monitor.TryEnter(typeof(Gen<string>));
            if (tookString) Monitor.Exit(typeof(Gen<string>));
            Gen<string>.Signal();
        });
        other.Start();
        other.Join();
        holder.Join();
        Console.WriteLine("held its own type's lock only: " + Gen<int>.HeldInside);
        Console.WriteLine("the other instantiation ran meanwhile: " + Gen<int>.Signalled);
        Console.WriteLine("typeof(Gen<int>) taken by another thread while held: " + tookInt + ", typeof(Gen<string>): " + tookString);

        string message = null;
        var thrower = new Thread(() => { try { Gen<long>.Throw(true); } catch (InvalidOperationException e) { message = e.Message; } });
        thrower.Start(); thrower.Join();
        bool taken = false;
        int again = 0;
        var taker = new Thread(() =>
        {
            taken = Monitor.TryEnter(typeof(Gen<long>), 5000);
            if (taken) Monitor.Exit(typeof(Gen<long>));
            again = Gen<long>.Throw(false);
        });
        taker.Start(); taker.Join();
        Console.WriteLine("after a throw: " + message + "; another thread takes the lock " + taken + " and calls again: " + again);
        Console.WriteLine("released by the caller's thread: " + !Monitor.IsEntered(typeof(Gen<long>)));
    }
}
