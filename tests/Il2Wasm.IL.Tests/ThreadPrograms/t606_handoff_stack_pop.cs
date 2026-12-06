// live: 0
// thread-class: shared Parcel
// Shift 3, piece handoff: a Stack<T> under a lock passes parcels from producers to a consumer. Stack.Pop loads the top slot
// and clears it (a take) and Push stores a fresh parcel, but Stack<T> also reaches its array's slots by address
// (MemoryMarshal.GetArrayDataReference, an address of a slot): what the proof cannot follow, so the stack's array is no
// handoff key and Parcel stays Shared (a limit of the proof this test pins; a queue's array is a key, t600). The sums do not
// depend on the interleaving.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Parcel { public int From; public int Seq; public int[] Payload; public Parcel(int from, int seq) { From = from; Seq = seq; Payload = new int[] { from, seq, from * seq }; } }

static class Program
{
    static readonly Stack<Parcel> S = new();
    static int s_done;

    static void Main()
    {
        const int PerProducer = 4000;
        var producers = new Thread[2];
        for (int p = 0; p < 2; p++)
        {
            int me = p;
            producers[p] = new Thread(() =>
            {
                for (int i = 0; i < PerProducer; i++) lock (S) { S.Push(new Parcel(me, i)); Monitor.Pulse(S); }
                Interlocked.Increment(ref s_done);
            });
        }
        foreach (var t in producers) t.Start();
        long sum = 0; int count = 0; var perFrom = new int[2];
        while (count < 2 * PerProducer)
        {
            Parcel p;
            lock (S)
            {
                while (S.Count == 0) Monitor.Wait(S, 10);
                p = S.Pop();
            }
            sum += p.Payload[0] + p.Payload[1] + p.Payload[2];
            perFrom[p.From]++;
            count++;
        }
        foreach (var t in producers) t.Join();
        Console.WriteLine("popped " + count + " from " + perFrom[0] + "/" + perFrom[1] + " sum " + sum + " done " + s_done);
    }
}
