// live: 1
// Racy takes (shift 3, piece counts' take and put lowering): a shared array of slots that two threads take from with no
// lock (each load of a slot followed by a store of null, the take shape) while a third puts fresh boxes into the slots it
// finds empty, also with no lock. .NET lets two takers see the same box (both load before either clears) or a put land
// between a load and its clear; with the exchange lowering only one taker gets a box. Either way il2wasm must stay
// memory-safe (SPEC 4.5): no box is freed twice, used after it is freed (checked mode poisons freed memory) or leaked.
// The output is only what every interleaving shares. (The one live object at the end is the lambdas' cached closure class.)
using System;
using System.Threading;

sealed class Box { public int V; public string S = ""; }

static class Program
{
    static readonly Box?[] s_slots = new Box?[8];
    static volatile bool s_done;
    static long s_seen;

    static void Taker(int k)
    {
        long seen = 0;
        for (int round = 0; !s_done || round < 4; round++)
        {
            for (int i = 0; i < s_slots.Length; i++)
            {
                Box? b = s_slots[(i + k) & 7];
                s_slots[(i + k) & 7] = null;
                if (b != null) seen += b.V + b.S.Length;
            }
            if (s_done) round++;
        }
        Interlocked.Add(ref s_seen, seen);
    }

    static void Main()
    {
        var a = new Thread(() => Taker(0)); var b = new Thread(() => Taker(3));
        a.Start(); b.Start();
        var p = new Thread(() =>
        {
            for (int i = 0; i < 40000; i++)
            {
                int at = i & 7;
                if (s_slots[at] == null) s_slots[at] = new Box { V = 1, S = "x" };
                if ((i & 255) == 0) Thread.Yield();
            }
        });
        p.Start(); p.Join();
        s_done = true;
        a.Join(); b.Join();
        Array.Clear(s_slots);
        Console.WriteLine(s_seen > 0);
        Console.WriteLine("done");
    }
}
