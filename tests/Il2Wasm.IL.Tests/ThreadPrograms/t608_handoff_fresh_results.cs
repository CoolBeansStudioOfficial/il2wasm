// live: 3
// thread-class: sendable Request, Response
// Shift 3, piece handoff: requests go one way and responses come back on a second queue. Each response is the fresh
// result of a method (built from the request's data, never stored elsewhere before the put), so both queues' arrays are
// handoff keys, and requests and responses are Sendable. The queues grow (Array.Copy moves) while in use.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

sealed class Request { public int Id; public string Name; public Request(int id, string name) { Id = id; Name = name; } }
sealed class Response { public int Id; public string Text; public int[] Digits; public Response(int id, string text, int[] digits) { Id = id; Text = text; Digits = digits; } }

sealed class Channel<T> where T : class
{
    readonly Queue<T?> _items = new();
    public void Put(T? item) { lock (_items) { _items.Enqueue(item); Monitor.Pulse(_items); } }
    public T? Take() { lock (_items) { while (_items.Count == 0) Monitor.Wait(_items); return _items.Dequeue(); } }
}

static class Program
{
    static readonly Channel<Request> Requests = new();
    static readonly Channel<Response> Responses = new();

    static Response Serve(Request r)
    {
        var sb = new StringBuilder();
        sb.Append(r.Name).Append('#').Append(r.Id);
        var s = r.Id.ToString();
        var digits = new int[s.Length];
        for (int i = 0; i < s.Length; i++) digits[i] = s[i] - '0';
        return new Response(r.Id, sb.ToString(), digits);
    }

    static void Main()
    {
        var workers = new Thread[2];
        for (int w = 0; w < 2; w++)
        {
            workers[w] = new Thread(() =>
            {
                while (Requests.Take() is { } r) Responses.Put(Serve(r));
            });
            workers[w].Start();
        }
        const int N = 5000;
        for (int i = 0; i < N; i++) Requests.Put(new Request(i, "req" + (i % 13)));
        long ids = 0, chars = 0, digitSum = 0;
        for (int i = 0; i < N; i++)
        {
            var r = Responses.Take()!;
            ids += r.Id; chars += r.Text.Length;
            foreach (var d in r.Digits) digitSum += d;
        }
        for (int w = 0; w < 2; w++) Requests.Put(null);
        foreach (var t in workers) t.Join();
        Console.WriteLine("responses " + N + " ids " + ids + " chars " + chars + " digits " + digitSum);
    }
}
