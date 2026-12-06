// live: 1
// Monitor's rules as .NET has them: reentrancy to any depth, IsEntered for the owner only, SynchronizationLockException
// for an Exit, Wait or Pulse by a thread that does not hold the lock (its message too), the argument checks, TryEnter by
// another thread failing while the lock is held, at once and after a timeout, and succeeding once it is let go.
using System;
using System.Threading;

static class Program
{
    static readonly object s_gate = new object();

    static void Try(string what, Action a)
    {
        try { a(); Console.WriteLine(what + ": ok"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void OnOther(string what, Action a)
    {
        var t = new Thread(() => Try(what, a));
        t.Start(); t.Join();
    }

    static void Main()
    {
        var o = new object();
        Console.WriteLine("entered before: " + Monitor.IsEntered(o));
        Monitor.Enter(o); Monitor.Enter(o); Monitor.Enter(o);
        Console.WriteLine("entered at depth 3: " + Monitor.IsEntered(o));
        OnOther("other thread IsEntered", () => Console.WriteLine("  other sees entered: " + Monitor.IsEntered(o)));
        OnOther("other thread Exit", () => Monitor.Exit(o));
        OnOther("other thread Pulse", () => Monitor.Pulse(o));
        OnOther("other thread PulseAll", () => Monitor.PulseAll(o));
        OnOther("other thread Wait", () => Monitor.Wait(o, 10));
        OnOther("other thread TryEnter", () => Console.WriteLine("  taken: " + Monitor.TryEnter(o)));
        OnOther("other thread TryEnter 30 ms", () => Console.WriteLine("  taken: " + Monitor.TryEnter(o, 30)));
        OnOther("other thread TryEnter TimeSpan", () => Console.WriteLine("  taken: " + Monitor.TryEnter(o, TimeSpan.FromMilliseconds(20))));
        Monitor.Exit(o); Monitor.Exit(o);
        Console.WriteLine("entered at depth 1: " + Monitor.IsEntered(o));
        Monitor.Exit(o);
        Console.WriteLine("entered after: " + Monitor.IsEntered(o));
        Try("Exit once more", () => Monitor.Exit(o));
        Try("Pulse unowned", () => Monitor.Pulse(o));
        Try("Wait unowned", () => Monitor.Wait(o));
        OnOther("other thread TryEnter after", () => { bool t = Monitor.TryEnter(o); Console.WriteLine("  taken: " + t); if (t) Monitor.Exit(o); });
        Try("Enter null", () => Monitor.Enter(null!));
        Try("Exit null", () => Monitor.Exit(null!));
        Try("IsEntered null", () => Monitor.IsEntered(null!));
        Try("Wait null", () => Monitor.Wait(null!, 0));
        Try("Pulse null", () => Monitor.Pulse(null!));
        Try("Wait -2", () => { lock (o) Monitor.Wait(o, -2); });
        Try("TryEnter -2", () => Monitor.TryEnter(o, -2));
        Try("Enter lockTaken true", () => { bool t = true; Monitor.Enter(o, ref t); });
        Try("TryEnter lockTaken true", () => { bool t = true; Monitor.TryEnter(o, ref t); });
        bool taken = false;
        Monitor.Enter(o, ref taken);
        Console.WriteLine("Enter(ref) taken: " + taken);
        Monitor.Exit(o);
        taken = false;
        Monitor.TryEnter(o, 5, ref taken);
        Console.WriteLine("TryEnter(5, ref) taken: " + taken);
        Monitor.Exit(o);
        // lock statements nested on two objects, the inner one waited on with a timeout
        lock (s_gate) lock (o)
        {
            Console.WriteLine("Wait 20 without a pulse: " + Monitor.Wait(o, 20) + ", still entered: " + Monitor.IsEntered(o) + " " + Monitor.IsEntered(s_gate));
            Console.WriteLine("Wait 0: " + Monitor.Wait(o, 0));
        }
        Console.WriteLine("both let go: " + Monitor.IsEntered(o) + " " + Monitor.IsEntered(s_gate));
    }
}
