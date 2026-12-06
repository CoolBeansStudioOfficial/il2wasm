// ClientWebSocket over the host's WebSocket (System.Net.WebSockets.Client's browser WebSocket, Upstream/System.Net.WebSockets.Client/
// Boundary): connect with a subprotocol, text and binary messages received in parts, a message sent in parts, server-initiated and
// client-initiated closes with their status, a 100000-byte message, Abort; against tools/net-test-server.mjs (IL2WASM_TEST_SERVER).
// What the program prints is what .NET's browser build and its desktop build agree on (f241 has where they differ).
using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
static class Program
{
    static async Task<string> Recv(ClientWebSocket ws)
    {
        var buf = new byte[8];
        var sb = new StringBuilder();
        int parts = 0;
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, CancellationToken.None);
            parts++;
            if (r.MessageType == WebSocketMessageType.Close) return $"close {r.CloseStatus} {r.CloseStatusDescription} state={ws.State}";
            sb.Append(r.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(buf, 0, r.Count) : Convert.ToHexString(buf, 0, r.Count));
            if (r.EndOfMessage) return $"{r.MessageType} {sb} parts={parts}";
        }
    }
    static async Task Main()
    {
        var url = Environment.GetEnvironmentVariable("IL2WASM_TEST_SERVER")!.Replace("http://", "ws://");
        using var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("chat");
        Console.WriteLine(ws.State);
        await ws.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        Console.WriteLine(ws.State + " " + ws.SubProtocol);
        await ws.SendAsync(Encoding.UTF8.GetBytes("hello websocket"), WebSocketMessageType.Text, true, CancellationToken.None);
        Console.WriteLine(await Recv(ws));
        await ws.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, false, CancellationToken.None);
        await ws.SendAsync(new byte[] { 4, 5 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        Console.WriteLine(await Recv(ws));
        using var ws3 = new ClientWebSocket();
        await ws3.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        await ws3.SendAsync(Encoding.UTF8.GetBytes("close"), WebSocketMessageType.Text, true, CancellationToken.None);
        Console.WriteLine(await Recv(ws3));
        await ws3.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", default);
        Console.WriteLine(ws3.State + " " + ws3.CloseStatus + " " + ws3.CloseStatusDescription);

        using var ws4 = new ClientWebSocket();
        await ws4.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        await ws4.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", default);
        Console.WriteLine(ws4.State + " " + ws4.CloseStatus + " " + ws4.CloseStatusDescription);

        using var ws6 = new ClientWebSocket();
        await ws6.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        await ws6.SendAsync(Encoding.UTF8.GetBytes("big"), WebSocketMessageType.Text, true, CancellationToken.None);
        var big = new byte[200000]; int total = 0; WebSocketReceiveResult rr;
        do { rr = await ws6.ReceiveAsync(new ArraySegment<byte>(big, total, big.Length - total), default); total += rr.Count; } while (!rr.EndOfMessage);
        Console.WriteLine("big " + total + " " + big[99999]);
        ws6.Abort();
        Console.WriteLine(ws6.State);
    }
}
