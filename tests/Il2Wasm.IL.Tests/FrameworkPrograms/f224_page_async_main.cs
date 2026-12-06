// no-block
// A module with one thread on a page's main thread (host/run.mjs --no-block: the host's event loop drives it, Boundary/EventLoop.cs):
// the async Main returns to the host at its first await and goes on from the host's timer and work callbacks. Task.Delay, a Timer
// that completes a TaskCompletionSource, a periodic Timer, Task.Run, ContinueWith, WhenAll/WhenAny over delays, an exception caught
// across an await, AsyncLocal flowing, the exit code from main_finished. The output is .NET's.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static readonly AsyncLocal<string> s_flow = new();

    static async Task<int> Main()
    {
        Console.WriteLine("main starts");
        await Task.Delay(30);
        Console.WriteLine("after delay");

        var tcs = new TaskCompletionSource<int>();
        using (var once = new Timer(_ => tcs.SetResult(7), null, 20, Timeout.Infinite))
            Console.WriteLine("timer result " + await tcs.Task);

        int ticks = 0;
        var ticked = new TaskCompletionSource();
        using (var periodic = new Timer(_ => { if (++ticks == 3) ticked.TrySetResult(); }, null, 10, 15))
            await ticked.Task;
        Console.WriteLine("periodic ticks " + ticks);

        Console.WriteLine("run " + await Task.Run(() => 40 + 2));
        Console.WriteLine("continued " + await Task.Delay(10).ContinueWith(_ => "yes"));

        var order = new List<int>();
        await Task.WhenAll(Task.Delay(50).ContinueWith(_ => order.Add(2)), Task.Delay(10).ContinueWith(_ => order.Add(1)));
        Console.WriteLine("when all " + string.Join(",", order));
        var first = await Task.WhenAny(Task.Delay(200).ContinueWith(_ => "slow"), Task.Delay(5).ContinueWith(_ => "fast"));
        Console.WriteLine("when any " + await first);

        try { await Thrower(); }
        catch (InvalidOperationException e) { Console.WriteLine("caught " + e.Message); }

        s_flow.Value = "flowed";
        await Task.Delay(5);
        Console.WriteLine("async local " + s_flow.Value);

        Console.WriteLine("main ends");
        return 5;
    }

    static async Task Thrower()
    {
        await Task.Yield();
        throw new InvalidOperationException("from an async method");
    }
}
