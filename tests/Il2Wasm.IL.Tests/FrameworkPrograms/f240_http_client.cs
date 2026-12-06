// HttpClient over the host's fetch (System.Net.Http's browser handler, Upstream/System.Net.Http/Boundary): GET, POST and PUT with
// bodies and headers, status codes and EnsureSuccessStatusCode, a streamed response, cancellation and the client's timeout, a
// refused connection; against tools/net-test-server.mjs (the test runner starts it: IL2WASM_TEST_SERVER). What the program prints
// is what .NET's browser build and its desktop build agree on.
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
static class Program
{
    static async Task Main()
    {
        var b = Environment.GetEnvironmentVariable("IL2WASM_TEST_SERVER");
        using var client = new HttpClient();
        var r = await client.GetAsync(b + "/text");
        Console.WriteLine((int)r.StatusCode + " " + r.IsSuccessStatusCode + " " + r.Content.Headers.ContentType + " " + string.Join(",", r.Headers.GetValues("X-Test")));
        Console.WriteLine(await r.Content.ReadAsStringAsync());
        var post = await client.PostAsync(b + "/echo", new StringContent("payload ü", Encoding.UTF8, "text/plain"));
        Console.WriteLine((int)post.StatusCode + " " + post.Content.Headers.ContentType + " " + await post.Content.ReadAsStringAsync() + " " + post.Headers.GetValues("X-Method").First());
        var req = new HttpRequestMessage(HttpMethod.Put, b + "/echo") { Content = new ByteArrayContent(new byte[] { 1, 2, 3, 250 }) };
        req.Headers.Add("X-Probe", "probe-value");
        var put = await client.SendAsync(req);
        Console.WriteLine(Convert.ToHexString(await put.Content.ReadAsByteArrayAsync()) + " " + put.Headers.GetValues("X-Header").First() + " " + put.Headers.GetValues("X-Method").First());
        var nf = await client.GetAsync(b + "/status/404");
        Console.WriteLine((int)nf.StatusCode + " " + nf.IsSuccessStatusCode);
        try { nf.EnsureSuccessStatusCode(); } catch (HttpRequestException e) { Console.WriteLine(e.GetType().Name + " " + e.StatusCode + " " + e.Message); }
        try { await client.GetStringAsync(b + "/status/500"); } catch (HttpRequestException e) { Console.WriteLine(e.StatusCode + " " + e.Message); }
        using (var s = await client.GetStreamAsync(b + "/stream"))
        {
            var buf = new byte[100]; int n; var sb = new StringBuilder();
            while ((n = await s.ReadAsync(buf)) > 0) sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            Console.WriteLine(sb);
        }
        using (var cts = new CancellationTokenSource(300))
        {
            try { await client.GetAsync(b + "/slow", cts.Token); }
            catch (Exception e) { Console.WriteLine(e.GetType().Name + " " + cts.IsCancellationRequested); }
        }
        using var client3 = new HttpClient { Timeout = TimeSpan.FromMilliseconds(300) };
        try { await client3.GetAsync(b + "/slow"); }
        catch (Exception e) { Console.WriteLine(e.GetType().Name + " " + (e.InnerException?.GetType().Name)); }
        using var c2 = new HttpClient();
        try { await c2.GetAsync("http://127.0.0.1:1/x"); }
        catch (HttpRequestException e) { Console.WriteLine("refused " + e.GetType().Name); }
        Console.WriteLine(await c2.GetStringAsync(b + "/json"));
    }
}
