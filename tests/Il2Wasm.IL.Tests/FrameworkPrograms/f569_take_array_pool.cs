// Takes in ArrayPool<T>.Shared (docs/design/SHIFT-2.md 2.4, piece moves): renting pops an array out of a thread-local
// slot or a partition's stack (`arr = slot; slot = null`), returning pushes it back. The arrays rented are written,
// read, kept or returned; a pool of a reference element type holds counted arrays whose elements must be released
// when the pool lets them go. IL2WASM_TAKES_BREAK=1: a take's load still takes its count, and the rented arrays leak.
using System;
using System.Buffers;
using System.Collections.Generic;

sealed class Node2 { public int V; public Node2(int v) { V = v; } }

static class Program
{
    static void Main()
    {
        long sum = 0;
        var kept = new List<int[]>();
        for (int round = 0; round < 50; round++)
        {
            var a = ArrayPool<int>.Shared.Rent(16 + round % 5);
            var b = ArrayPool<int>.Shared.Rent(100);
            for (int i = 0; i < 16; i++) { a[i] = i * round; b[i] = i + round; }
            for (int i = 0; i < 16; i++) sum += a[i] - b[i];
            ArrayPool<int>.Shared.Return(b);
            if (round % 10 == 0) kept.Add(a); else ArrayPool<int>.Shared.Return(a, clearArray: round % 2 == 0);
            var refs = ArrayPool<Node2>.Shared.Rent(8);
            for (int i = 0; i < 8; i++) refs[i] = new Node2(i + round);
            for (int i = 0; i < 8; i++) sum += refs[i].V;
            ArrayPool<Node2>.Shared.Return(refs, clearArray: true);
        }
        var own = ArrayPool<string>.Create(64, 4);
        for (int round = 0; round < 20; round++)
        {
            var s = own.Rent(10);
            s[0] = "r" + round;
            sum += s[0].Length;
            own.Return(s, true);
        }
        Console.WriteLine($"sum {sum}, kept {kept.Count}, first {kept[0].Length >= 16}");
        kept.Clear();
        Console.WriteLine("done");
    }
}
