// live: 0
// thread-class: sendable Item
// Shift 3, piece handoff, a racy program (SPEC 4.5: memory-safe whatever the races): the main thread fills an array with
// items, then two threads race over every slot taking what is there (a load, then a store of null: a take) with no lock.
// .NET lets both threads see an item (the load of one between the other's load and store); il2wasm's take is one atomic
// exchange, one of the interleavings .NET allows, so exactly one does. Either way every item is seen by someone, and every
// item is freed exactly once (checked mode's heap check; tools/stress.mjs runs it many times at once).
using System;
using System.Threading;

sealed class Item { public int Id; public int[] Bits; public Item(int id) { Id = id; Bits = new int[4]; Bits[id & 3] = id; } }

sealed class Board { public Item?[] Slots = new Item?[0]; }

static class Program
{
    static int Take(Board b, int i, bool[] seen)
    {
        var it = b.Slots[i];
        b.Slots[i] = null;
        if (it == null) return 0;
        seen[it.Id] = true;
        return it.Bits[it.Id & 3] == it.Id ? 1 : 1000000;
    }

    static void Main()
    {
        const int N = 50000;
        var board = new Board { Slots = new Item?[N] };
        for (int i = 0; i < N; i++) board.Slots[i] = new Item(i);
        var seen = new bool[2][];
        var bad = new int[2];
        var threads = new Thread[2];
        for (int t = 0; t < 2; t++)
        {
            int me = t;
            seen[me] = new bool[N];
            threads[t] = new Thread(() =>
            {
                int got = 0;
                if (me == 0) for (int i = 0; i < N; i++) got += Take(board, i, seen[me]);
                else for (int i = N - 1; i >= 0; i--) got += Take(board, i, seen[me]);
                bad[me] = got >= 1000000 ? 1 : 0;
            });
        }
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        int all = 0;
        for (int i = 0; i < N; i++) if (seen[0][i] || seen[1][i]) all++;
        int left = 0;
        var again = new bool[N];
        for (int i = 0; i < N; i++) left += Take(board, i, again);
        Console.WriteLine("seen " + all + " of " + N + ", torn " + (bad[0] + bad[1]) + ", left " + left);
    }
}
