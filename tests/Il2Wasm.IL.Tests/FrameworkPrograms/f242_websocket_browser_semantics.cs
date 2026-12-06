// ClientWebSocket where .NET's browser build differs from its desktop one (BrowserWebSocket against ManagedWebSocket), so the
// expected output is the browser build's, from upstream BrowserWebSocket.cs and web-socket.ts: a cancelled receive throws
// OperationCanceledException (not TaskCanceledException) and leaves the socket Aborted; a send then throws InvalidOperationException;
// a close with an application status (4001) received is a WebSocketException NativeError carrying the description
// (its ErrorCode 0, as desktop .NET gives for that constructor); a refused
// upgrade is a Faulted WebSocketException ("Unable to connect to the remote server"); a send after the close was sent is
// rejected by the host's socket and reported as a NativeError WebSocketException. Against tools/net-test-server.mjs (IL2WASM_TEST_SERVER).
// expect: OperationCanceledException Aborted\n
// expect: InvalidOperationException: The WebSocket is not connected.\n
// expect: WebSocketException NativeError 0 custom\n
// expect: CloseReceived 4001 custom\n
// expect: WebSocketException Faulted Closed Unable to connect to the remote server\n
// expect: WebSocketException NativeError\n
// expect: done\n
using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static async Task Main()
    {
        var url = Environment.GetEnvironmentVariable("IL2WASM_TEST_SERVER")!.Replace("http://", "ws://");
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        using (var cts = new CancellationTokenSource(200))
        {
            try { await ws.ReceiveAsync(new byte[10], cts.Token); }
            catch (Exception e) { Console.WriteLine(e.GetType().Name + " " + ws.State); }
        }
        try { await ws.SendAsync(new byte[1], WebSocketMessageType.Binary, true, default); }
        catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }

        using var ws2 = new ClientWebSocket();
        await ws2.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        await ws2.SendAsync(Encoding.UTF8.GetBytes("close4001"), WebSocketMessageType.Text, true, CancellationToken.None);
        try { await ws2.ReceiveAsync(new byte[10], default); }
        catch (WebSocketException e) { Console.WriteLine(e.GetType().Name + " " + e.WebSocketErrorCode + " " + e.ErrorCode + " " + e.Message); }
        Console.WriteLine(ws2.State + " " + (int)ws2.CloseStatus! + " " + ws2.CloseStatusDescription);

        using var ws3 = new ClientWebSocket();
        try { await ws3.ConnectAsync(new Uri(url + "/ws/refuse"), CancellationToken.None); }
        catch (WebSocketException e) { Console.WriteLine(e.GetType().Name + " " + e.WebSocketErrorCode + " " + ws3.State + " " + e.Message); }

        using var ws4 = new ClientWebSocket();
        await ws4.ConnectAsync(new Uri(url + "/ws/echo"), CancellationToken.None);
        await ws4.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
        try { await ws4.SendAsync(new byte[1], WebSocketMessageType.Binary, true, default); }
        catch (WebSocketException e) { Console.WriteLine(e.GetType().Name + " " + e.WebSocketErrorCode); }
        Console.WriteLine("done");
    }
}
