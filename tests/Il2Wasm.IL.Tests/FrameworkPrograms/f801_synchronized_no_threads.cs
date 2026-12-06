// no-threads
// [MethodImpl(MethodImplOptions.Synchronized)] in a build with one thread: the lock is taken and released as with threads (Monitor.IsEntered, an
// escaping exception, reentry, a static method's RuntimeType), and a synchronized TextWriter (Console.Out's kind) writes whole lines.
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

class Gate
{
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool In() => Monitor.IsEntered(this);
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Again(int n) => n == 0 ? (In() ? 1 : 0) : Again(n - 1);
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Fail() => throw new TimeoutException("held " + Monitor.IsEntered(this));
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static bool Type() => Monitor.IsEntered(typeof(Gate));
}

static class Program
{
    static void Main()
    {
        var g = new Gate();
        Console.WriteLine("in " + g.In() + " after " + Monitor.IsEntered(g));
        Console.WriteLine("again " + g.Again(3));
        try { g.Fail(); } catch (TimeoutException e) { Console.WriteLine(e.Message + ", after " + Monitor.IsEntered(g)); }
        Console.WriteLine("static " + Gate.Type() + " after " + Monitor.IsEntered(typeof(Gate)));
        var sw = new StringWriter();
        var w = TextWriter.Synchronized(sw);
        w.WriteLine("one"); w.Write("two"); w.WriteLine(3);
        Console.Write(sw.ToString());
        Console.WriteLine("console out is " + Console.Out.GetType().Name + ", held after " + Monitor.IsEntered(Console.Out));
    }
}
