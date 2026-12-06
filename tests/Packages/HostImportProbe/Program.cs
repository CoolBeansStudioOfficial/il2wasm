using System.Runtime.InteropServices;
using HostImportLib;

Page.SetTitle("héllo from C#");
System.Console.WriteLine("add " + Page.Add(40, 2));
Page.Fire(3);
Page.Fire(4);
System.Threading.Thread.Sleep(1); // (a blocking wait on the main thread: the build notice IL2W4001)
System.Console.WriteLine("events " + Page.Events);
try { Native.Missing(); }
catch (System.DllNotFoundException) { System.Console.WriteLine("missing: DllNotFoundException"); }

// (a page's main thread: PageRun.Run goes on after Main has returned, from the host's event loop)
if (args is ["page"]) _ = PageRun.Run();

static class Native
{
    // (a library with no WASM build: the call throws, and the build warns IL2W1001 at this program's source line)
    [DllImport("nosuchlib")]
    public static extern int Missing();
}

static class PageRun
{
    // A page's main thread (built with --no-threads, run with host/run.mjs --no-block): the host's event loop drives the program.
    // A TaskCompletionSource completed from an export the host calls from its loop; Main has returned meanwhile, and the host's
    // later calls of the export run with the runtime whole; an exception that escapes one is reported, and the host calls the
    // module no more.
    public static async System.Threading.Tasks.Task Run()
    {
        var tcs = new System.Threading.Tasks.TaskCompletionSource<int>();
        Page.Later = id => tcs.TrySetResult(id);
        Page.After(5, 20);
        System.Console.WriteLine("awaiting the host");
        System.Console.WriteLine("completed from an export: " + await tcs.Task);
        await System.Threading.Tasks.Task.Delay(10);
        Page.Later = id =>
        {
            if (id == 13) throw new System.InvalidOperationException("from an event after Main");
            System.Console.WriteLine("event after main " + id + ", events " + Page.Events);
        };
        Page.After(9, 30);
        Page.After(13, 60);
        Page.After(17, 90); // (not called: the exception before it ended the program)
        System.Console.WriteLine("last await done");
    }
}
