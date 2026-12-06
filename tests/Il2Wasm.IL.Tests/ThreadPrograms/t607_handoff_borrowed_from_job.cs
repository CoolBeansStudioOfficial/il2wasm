// live: 1
// thread-class: sendable Order
// thread-class: shared Catalog
// Shift 3, piece handoff: each order is handed to a worker, but every order points at one Catalog the main thread keeps
// using. The orders are Sendable (only the queue moves them); the catalog is reached from a Sendable order's field and
// stored more than once, so it is no unique value at any store and stays Shared.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Catalog { public int[] Prices = { 3, 5, 7, 11 }; }
sealed class Order { public int Item; public int Qty; public Catalog Cat; public Order(int item, int qty, Catalog cat) { Item = item; Qty = qty; Cat = cat; } }

sealed class Channel<T> where T : class
{
    readonly Queue<T?> _items = new();
    public void Put(T? item) { lock (_items) { _items.Enqueue(item); Monitor.Pulse(_items); } }
    public T? Take() { lock (_items) { while (_items.Count == 0) Monitor.Wait(_items); return _items.Dequeue(); } }
}

static class Program
{
    static readonly Channel<Order> Orders = new();

    static void Main()
    {
        var cat = new Catalog();
        long total = 0;
        var worker = new Thread(() =>
        {
            long t = 0;
            while (Orders.Take() is { } o) t += o.Cat.Prices[o.Item] * o.Qty;
            total = t;
        });
        worker.Start();
        long expected = 0;
        for (int i = 0; i < 6000; i++)
        {
            Orders.Put(new Order(i & 3, i % 7, cat));
            expected += cat.Prices[i & 3] * (i % 7);
        }
        Orders.Put(null);
        worker.Join();
        Console.WriteLine("total " + total + " expected " + expected);
    }
}
