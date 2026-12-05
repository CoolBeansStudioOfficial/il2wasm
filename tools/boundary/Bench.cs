// The boundary micro-benchmark (tools/boundary.mjs): the cost of crossing between the module and its JavaScript host,
// per kind of crossing, in nanoseconds per operation. The same program is compiled by il2wasm (BoundaryBench) and by
// NativeAOT-LLVM (naot), and both run in Node with the same host functions (BoundaryLib/boundary.imports.mjs).
using System;
using System.Diagnostics;
using BoundaryLib;

public static unsafe class BoundaryBench
{
    const int Reps = 5;
    static int s_check;

    static void Report(string name, double ns, long check) =>
        Console.WriteLine("boundary " + name + " ns=" + ns.ToString("F2") + " check=" + check);

    static double Ns(Stopwatch sw, int n) => sw.ElapsedTicks * 1e9 / Stopwatch.Frequency / n;

    delegate long Body(int n);

    static void Run(string name, int n, Body body)
    {
        double best = double.MaxValue; long check = 0;
        for (int r = 0; r < Reps; r++)
        {
            var sw = Stopwatch.StartNew();
            check = body(n);
            sw.Stop();
            best = Math.Min(best, Ns(sw, n));
        }
        Report(name, best, check);
    }

    static long Loop(int n) { long s = 0; for (int i = 0; i < n; i++) s += i ^ s_check; return s; }
    static long Noop(int n) { for (int i = 0; i < n; i++) Host.Noop(); return n; }
    static long AddI(int n) { int s = 0; for (int i = 0; i < n; i++) s = Host.AddI(s, i); return s; }
    static long AddD(int n) { double s = 0; for (int i = 0; i < n; i++) s = Host.AddD(s, 0.5); return (long)s; }
    static long Mix(int n) { int s = 0; for (int i = 0; i < n; i++) s = Host.Mix(s, 0.5, i, 1.5); return s; }

    static string s_short = "abcdefgh", s_long = new string('x', 100);
    static string S(bool longer) => longer ? s_long : s_short;

    static long Utf8Take(int n, bool l) { string s = S(l); int c = 0; for (int i = 0; i < n; i++) c += Host.Utf8Take(s); return c; }
    static long Utf16Take(int n, bool l) { string s = S(l); int c = 0; for (int i = 0; i < n; i++) c += Host.Utf16Take(s); return c; }
    static long Utf8Decode(int n, bool l) { string s = S(l); int c = 0; for (int i = 0; i < n; i++) c += Host.Utf8Decode(s); return c; }
    static long Utf16Decode(int n, bool l) { string s = S(l); int c = 0; for (int i = 0; i < n; i++) c += Host.Utf16Decode(s); return c; }
    static long CharsDecode(int n, bool l)
    {
        string s = S(l); int c = 0;
        for (int i = 0; i < n; i++) fixed (char* p = s) c += Host.CharsDecode(p, s.Length);
        return c;
    }

    static long Utf8Fast(int n, bool l) { string s = S(l); int c = 0; for (int i = 0; i < n; i++) c += Host.Utf8Fast(s); return c; }
    static long CharsFast(int n, bool l)
    {
        string s = S(l); int c = 0;
        for (int i = 0; i < n; i++) fixed (char* p = s) c += Host.CharsFast(p, s.Length);
        return c;
    }

    static byte[] s_bytes = new byte[64];
    static long Span(int n)
    {
        Span<byte> span = s_bytes; int c = 0;
        for (int i = 0; i < n; i++) fixed (byte* p = span) c += Host.Bytes(p, span.Length);
        return c;
    }
    static long Array(int n) { var a = s_bytes; int c = 0; for (int i = 0; i < n; i++) c += Host.BytesArray(a, a.Length); return c; }

    static long Dispose(int n)
    {
        long c = 0;
        for (int i = 0; i < n; i++) { using var h = new HostHandle(); c += h.Id & 1; }
        return c + Host.HandlesLive();
    }
    static long Finalize(int n)
    {
        long c = 0;
        for (int i = 0; i < n; i++) c += Make() & 1;
        // (NativeAOT's finalizers run after a collection; il2wasm's ran inline: the handles are all free by now)
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return c + 1000000L * Host.HandlesLive();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int Make() => new HostHandle().Id;

    public static void Main()
    {
        const int N = 2_000_000;
        Run("loop", N, Loop);
        Run("noop", N, Noop);
        Run("add_i", N, AddI);
        Run("add_d", N, AddD);
        Run("mix_4", N, Mix);
        Run("utf8_take_8", N, n => Utf8Take(n, false));
        Run("utf8_take_100", N, n => Utf8Take(n, true));
        Run("utf16_take_8", N, n => Utf16Take(n, false));
        Run("utf16_take_100", N, n => Utf16Take(n, true));
        Run("utf8_decode_8", N, n => Utf8Decode(n, false));
        Run("utf8_decode_100", N, n => Utf8Decode(n, true));
        Run("utf16_decode_8", N, n => Utf16Decode(n, false));
        Run("utf16_decode_100", N, n => Utf16Decode(n, true));
        Run("chars_decode_8", N, n => CharsDecode(n, false));
        Run("chars_decode_100", N, n => CharsDecode(n, true));
        Run("utf8_fast_8", N, n => Utf8Fast(n, false));
        Run("utf8_fast_100", N, n => Utf8Fast(n, true));
        Run("chars_fast_8", N, n => CharsFast(n, false));
        Run("chars_fast_100", N, n => CharsFast(n, true));
        Run("span_64", N, Span);
        Run("array_64", N, Array);
        Run("export", N, n => (long)(Host.ExportLoop(n) * 0) + n);
        // (the export's own time, from the host's clock)
        double best = double.MaxValue;
        for (int r = 0; r < Reps; r++) best = Math.Min(best, Host.ExportLoop(N) / N);
        Report("export_js", best, 0);
        Run("dispose", N / 4, Dispose);
        Run("finalize", N / 4, Finalize);
    }
}
