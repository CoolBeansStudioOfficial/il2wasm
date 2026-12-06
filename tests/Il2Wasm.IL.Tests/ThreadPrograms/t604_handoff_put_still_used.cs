// live: 3
// thread-class: shared Note, Task2
// Shift 3, piece handoff: two ways a queue's items stay Shared.
// - The putter keeps using what it put (reads a field after the put): two threads may hold the Note at once, it is no unique
//   value at the put.
// - A reader looks at the head of a queue without taking it (Queue.Peek: a load that is no take): that queue's array is no
//   handoff key, and its items (Task2) stay Shared (the peeker and the taker both hold the head).
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Note { public int Id; public int Seen; }
sealed class Task2 { public int Id; public string Tag = ""; }

sealed class Channel<T> where T : class
{
    readonly Queue<T> _items = new();
    public void Put(T item) { lock (_items) { _items.Enqueue(item); Monitor.Pulse(_items); } }
    public T Take() { lock (_items) { while (_items.Count == 0) Monitor.Wait(_items); return _items.Dequeue(); } }
}

static class Program
{
    static readonly Channel<Note> In = new();
    static readonly Channel<Note> Back = new();
    static readonly Queue<Task2> Q = new();

    static void Notes()
    {
        var worker = new Thread(() =>
        {
            while (true)
            {
                var n = In.Take();
                if (n.Id < 0) break;
                Interlocked.Increment(ref n.Seen);
                Back.Put(new Note { Id = n.Id * 2 });
            }
        });
        worker.Start();
        long sum = 0;
        for (int i = 0; i < 2000; i++)
        {
            var n = new Note { Id = i };
            In.Put(n);
            sum += n.Id;              // (still used after the put)
            sum += Back.Take().Id;
            sum += Volatile.Read(ref n.Seen) * 0;
        }
        In.Put(new Note { Id = -1 });
        worker.Join();
        Console.WriteLine("sum " + sum);
    }

    static void Peeks()
    {
        long peeked = 0, taken = 0;
        var taker = new Thread(() =>
        {
            int got = 0;
            while (got < 3000)
            {
                Task2? t = null;
                lock (Q) { if (Q.Count > 0) t = Q.Dequeue(); }
                if (t != null) { taken += t.Id + t.Tag.Length; got++; } else Thread.Yield();
            }
        });
        taker.Start();
        for (int i = 0; i < 3000; i++)
        {
            lock (Q)
            {
                Q.Enqueue(new Task2 { Id = i, Tag = "t" + (i % 10) });
                if (Q.Count > 0) peeked += Q.Peek().Id >= 0 ? 1 : 0;
            }
        }
        taker.Join();
        Console.WriteLine("taken " + taken + " peeked " + peeked);
    }

    static void Main() { Notes(); Peeks(); }
}
