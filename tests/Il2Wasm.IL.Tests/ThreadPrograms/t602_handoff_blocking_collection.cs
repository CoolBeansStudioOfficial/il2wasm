// live: 0
// Shift 3, piece handoff: a producer and two consumers meet at a BlockingCollection (a ConcurrentQueue under semaphores),
// and the consumers hand results back through a second one. Behaviour unchanged; every item consumed once.
using System;
using System.Collections.Concurrent;
using System.Threading;

sealed class Order { public int Id; public string Name; public Order(int id) { Id = id; Name = "order-" + id; } }
sealed class Receipt { public int Id; public int Len; }

static class Program
{
    static void Main()
    {
        using var orders = new BlockingCollection<Order>(boundedCapacity: 32);
        using var receipts = new BlockingCollection<Receipt>();
        var consumers = new Thread[2];
        for (int c = 0; c < 2; c++)
        {
            consumers[c] = new Thread(() =>
            {
                foreach (var o in orders.GetConsumingEnumerable()) receipts.Add(new Receipt { Id = o.Id, Len = o.Name.Length });
            });
            consumers[c].Start();
        }
        const int N = 3000;
        var producer = new Thread(() => { for (int i = 0; i < N; i++) orders.Add(new Order(i)); orders.CompleteAdding(); });
        producer.Start();
        long ids = 0, lens = 0;
        for (int i = 0; i < N; i++) { var r = receipts.Take(); ids += r.Id; lens += r.Len; }
        producer.Join();
        foreach (var t in consumers) t.Join();
        Console.WriteLine("receipts " + N + " ids " + ids + " lens " + lens);
    }
}
