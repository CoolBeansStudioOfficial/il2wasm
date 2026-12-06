// no-block
// expect: main returns\nwork item\ncontinuation 1\ntimer 1\ntimer 2\ntimer 3\nlast timer, IsMultithreadingSupported False\n
// On a page's main thread (host/run.mjs --no-block) a synchronous Main returns to the host and the program lives on, as on .NET's
// single-threaded browser build: the work queued and the timers set before Main returned run afterwards, from the host's work
// and timer callbacks, with the runtime whole (allocation, strings, statics, the console), and the host ends the program when
// nothing is left to run (host/README.md). Under .NET's console host the process would end with Main, so the output is given.
using System;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static Timer? s_periodic, s_last;
    static int s_ticks;

    static void Main()
    {
        ThreadPool.QueueUserWorkItem(_ => Console.WriteLine("work item"));
        Task.Delay(10).ContinueWith(_ => Console.WriteLine("continuation " + 1));
        s_periodic = new Timer(_ =>
        {
            Console.WriteLine("timer " + ++s_ticks);
            if (s_ticks == 3)
            {
                s_periodic!.Dispose();
                s_last = new Timer(_ => { Console.WriteLine("last timer, IsMultithreadingSupported " + System.Runtime.CompilerServices.RuntimeFeature.IsMultithreadingSupported); s_last!.Dispose(); }, null, 20, Timeout.Infinite);
            }
        }, null, 30, 10);
        Console.WriteLine("main returns");
    }
}
