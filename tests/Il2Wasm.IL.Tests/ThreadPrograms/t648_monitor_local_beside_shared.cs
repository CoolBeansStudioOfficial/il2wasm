// live: 1
// thread-class: local Box
// thread-class: shared Gate
// monitor-local: no Box, Gate
// Shift 3, lock elision's soundness side (Lower/MonitorElision.cs, IThreadFacts.MonitorLocal): an object only its thread reaches
// (a Box) is locked through `lock`, the same Monitor.Enter(obj, ref taken) and Exit sites that lock an object both threads reach
// (the Gate). The token solve sees one argument set at those sites, holding a Shared token, so the Box's lock must not take the
// thread's own table: a site's copies and the site itself answer alike whether or not the call is inlined, and an Exit at a shared
// site of a lock entered in the thread's own table would throw. The output is the same either way; the header pins the analysis.
using System;
using System.Threading;

sealed class Box { public int N; }
sealed class Gate { public int N; }

static class Program
{
    static readonly Gate s_gate = new();

    static void Bump(object o, int by) { lock (o) { if (o is Box b) b.N += by; else if (o is Gate g) g.N += by; } }

    static int Run(int seed)
    {
        var box = new Box();
        for (int i = 0; i < 500; i++)
        {
            Bump(box, seed);
            Bump(s_gate, 1);
            lock (box) lock (s_gate) { box.N++; s_gate.N++; }
        }
        bool held;
        lock (box) held = Monitor.IsEntered(box);
        return box.N + (held ? 1 : 0) + (Monitor.IsEntered(box) ? 100 : 0);
    }

    static void Main()
    {
        int other = 0;
        var t = new Thread(() => other = Run(3));
        t.Start();
        int mine = Run(5);
        t.Join();
        Console.WriteLine("mine " + mine + " other " + other + " gate " + s_gate.N);
    }
}
