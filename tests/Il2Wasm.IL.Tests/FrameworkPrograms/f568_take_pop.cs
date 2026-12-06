// Takes in the collections (docs/design/SHIFT-2.md 2.4, piece moves): Stack<T>.Pop, Queue<T>.Dequeue and a hand-written
// pop read the element and clear its slot (`T item = array[size]; array[size] = default;`): the element's count moves
// out of the array into the popped value, and the clearing store releases nothing. Each popped object is checked, kept
// in another collection or dropped; the collections are drained, refilled and dropped.
// IL2WASM_TAKES_BREAK=1: a take keeps the load's retain as well, so every popped object leaks (the live-object check
// fails).
using System;
using System.Collections.Generic;

sealed class Box { public int V; public Box? Inner; public Box(int v) { V = v; if (v % 3 == 0) Inner = new Box(v + 1000); } }

sealed class MyStack
{
    Box?[] _items = new Box?[4];
    int _size;
    public void Push(Box b)
    {
        if (_size == _items.Length) Array.Resize(ref _items, _size * 2);
        _items[_size++] = b;
    }
    public Box? Pop()
    {
        if (_size == 0) return null;
        var b = _items[--_size];
        _items[_size] = null;
        return b;
    }
    public int Count => _size;
}

static class Program
{
    static long Check(Box? b) => b == null ? 0 : b.V + (b.Inner?.V ?? 0);

    static void Main()
    {
        var stack = new Stack<Box>();
        var queue = new Queue<Box>();
        var mine = new MyStack();
        var kept = new List<Box>();
        long sum = 0;
        for (int round = 0; round < 4; round++)
        {
            for (int i = 0; i < 300; i++) { stack.Push(new Box(i)); queue.Enqueue(new Box(i * 2)); mine.Push(new Box(i * 3)); }
            while (stack.Count > 100) { var b = stack.Pop(); sum += Check(b); if (b.V % 50 == 0) kept.Add(b); }
            while (queue.Count > 100) { var b = queue.Dequeue(); sum += Check(b); if (b.V % 70 == 0) kept.Add(b); }
            while (mine.Count > 100) { var b = mine.Pop(); sum += Check(b); if (b!.V % 90 == 0) kept.Add(b); }
            if (stack.TryPop(out var t)) sum += Check(t);
            if (queue.TryDequeue(out var q)) sum += Check(q);
            Console.WriteLine($"round {round}: sum {sum}, kept {kept.Count}, left {stack.Count}/{queue.Count}/{mine.Count}");
        }
        while (stack.Count > 0) sum += Check(stack.Pop());
        while (queue.Count > 0) sum += Check(queue.Dequeue());
        while (mine.Count > 0) sum += Check(mine.Pop());
        long ks = 0;
        foreach (var b in kept) ks += Check(b);
        Console.WriteLine($"drained: sum {sum}, kept sum {ks}");
        kept.Clear();
        Console.WriteLine("done");
    }
}
