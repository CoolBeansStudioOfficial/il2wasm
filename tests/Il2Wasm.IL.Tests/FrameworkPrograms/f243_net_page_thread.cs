// no-block
// HttpClient and ClientWebSocket in a module with one thread on a page's main thread (host/run.mjs --no-block: the host's event
// loop drives it, Boundary/EventLoop.cs): every completion comes through the export il2wasm_host_complete (Boundary/HostOps.cs),
// and the continuations run from the host's work callback. A GET, a POST echoed, a streamed body, a request cancelled by a
// timeout, a WebSocket echo of text and binary and its close; HttpClient's default timeout is still set when Main ends, and does
// not keep the program alive. Against tools/net-test-server.mjs (IL2WASM_TEST_SERVER). The output is .NET's.
using System;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static async Task<int> Main()
    {
        var b = Environment.GetEnvironmentVariable("IL2WASM_TEST_SERVER")!;
        using var http = new HttpClient();
        Console.WriteLine(await http.GetStringAsync(b + "/text"));
        using (var r = await http.PostAsync(b + "/echo", new StringContent("from the page")))
            Console.WriteLine((int)r.StatusCode + " " + await r.Content.ReadAsStringAsync());
        using (var s = await http.GetStreamAsync(b + "/stream"))
        using (var reader = new StreamReader(s))
            Console.WriteLine((await reader.ReadToEndAsync()).Replace("\n", ";"));
        using (var quick = new HttpClient { Timeout = TimeSpan.FromMilliseconds(100) })
        {
            try { await quick.GetStringAsync(b + "/slow"); }
            catch (TaskCanceledException e) { Console.WriteLine("timeout " + (e.InnerException?.GetType().Name ?? "none")); }
        }

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(b.Replace("http://", "ws://") + "/ws/echo"), CancellationToken.None);
        Console.WriteLine(ws.State);
        var buffer = new byte[64];
        await ws.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, CancellationToken.None);
        var got = await ws.ReceiveAsync(buffer, CancellationToken.None);
        Console.WriteLine(got.MessageType + " " + Encoding.UTF8.GetString(buffer, 0, got.Count) + " " + got.EndOfMessage);
        await ws.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        got = await ws.ReceiveAsync(buffer, CancellationToken.None);
        Console.WriteLine(got.MessageType + " " + Convert.ToHexString(buffer, 0, got.Count));
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Console.WriteLine(ws.State + " " + ws.CloseStatus + " " + ws.CloseStatusDescription);
        return 7;
    }
}
