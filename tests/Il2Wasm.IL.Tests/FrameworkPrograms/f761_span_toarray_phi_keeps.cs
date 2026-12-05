// Span<T>.ToArray inlined in a loop: the span local's length is read, the array is made and the span copied into it
// through the local's address (a call on a byref-like local's address counts as a write to it, so the array becomes a
// base of every read of the local), and the array leaves through a phi with Array.Empty. The read of the length comes
// before the array is made in the same block: the array must not be released right after the copy (SimdCodecs' WebP
// encoder, Vp8LEncoder.ClusterTiles: Enumerable.Sum over a freed array).
using System;
using System.Linq;

sealed class Histogram { public uint[] Green = new uint[8]; }

static class Program
{
    static double Cost(Histogram[] hs, int n)
    {
        double total = 0;
        for (int i = 0; i < n; i++)
        {
            var h = hs[i];
            Span<uint> s = h.Green;
            double sum = s.ToArray().Sum(x => (double)x);
            total += sum == 0 ? 1 : sum;
        }
        return total;
    }

    static void Main()
    {
        var hs = new Histogram[3];
        for (int i = 0; i < hs.Length; i++) { hs[i] = new Histogram(); for (int j = 0; j < 8; j++) hs[i].Green[j] = (uint)(i * j); }
        Console.WriteLine(Cost(hs, hs.Length));
    }
}
