// System.IO.Compression.Brotli over libbrotli as a WebAssembly side module (native/libc, tools/native.mjs; the framework directory's libSystem.IO.Compression.Native.wasm): one-shot, streaming and span encoders round trip, and the compressed bytes are .NET's.
using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;

static class Program
{
    static uint Sum(byte[] b, int n) { uint h = 2166136261; for (int i = 0; i < n; i++) h = (h ^ b[i]) * 16777619; return h; }

    static byte[] Text(int n)
    {
        var sb = new StringBuilder();
        var rng = new Random(42);
        string[] words = { "the", "quick", "brown", "fox", "jumps", "over", "lazy", "dog", "il2wasm", "brotli", "wasm", "side", "module" };
        while (sb.Length < n) sb.Append(words[rng.Next(words.Length)]).Append(rng.Next(10) == 0 ? ".\n" : " ");
        return Encoding.UTF8.GetBytes(sb.ToString(0, n));
    }

    static void Main()
    {
        var data = Text(100000);
        foreach (int quality in new[] { 0, 1, 4, 6, 9, 11 })
        {
            var buf = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
            bool ok = BrotliEncoder.TryCompress(data, buf, out int written, quality, 22);
            var back = new byte[data.Length];
            bool ok2 = BrotliDecoder.TryDecompress(buf.AsSpan(0, written), back, out int read);
            Console.WriteLine($"quality {quality}: {ok} {written} {Sum(buf, written):x8} -> {ok2} {read} {back.AsSpan().SequenceEqual(data)}");
        }
        foreach (var level in new[] { CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.SmallestSize, CompressionLevel.NoCompression })
        {
            var ms = new MemoryStream();
            using (var z = new BrotliStream(ms, level, leaveOpen: true)) { z.Write(data, 0, 40000); z.Write(data, 40000, 60000); }
            var packed = ms.ToArray();
            ms.Position = 0;
            var outp = new MemoryStream();
            using (var z = new BrotliStream(ms, CompressionMode.Decompress)) z.CopyTo(outp);
            Console.WriteLine($"stream {level}: {packed.Length} {Sum(packed, packed.Length):x8} -> {outp.Length} {outp.ToArray().AsSpan().SequenceEqual(data)}");
        }
        // (the incremental encoder: small output buffers, the state kept between calls)
        using (var enc = new BrotliEncoder(5, 20))
        {
            var res = new MemoryStream();
            var small = new byte[256];
            var input = data.AsSpan();
            while (!input.IsEmpty)
            {
                var s = enc.Compress(input, small, out int consumed, out int w, false);
                res.Write(small, 0, w);
                input = input.Slice(consumed);
                if (s == OperationStatus.InvalidData) break;
            }
            OperationStatus f;
            do { f = enc.Flush(small, out int w); res.Write(small, 0, w); } while (f == OperationStatus.DestinationTooSmall);
            do { f = enc.Compress(ReadOnlySpan<byte>.Empty, small, out _, out int w, true); res.Write(small, 0, w); } while (f == OperationStatus.DestinationTooSmall);
            var packed = res.ToArray();
            using var dec = new BrotliDecoder();
            var back = new byte[data.Length];
            var d = dec.Decompress(packed, back, out int c2, out int w2);
            Console.WriteLine($"incremental: {packed.Length} {Sum(packed, packed.Length):x8} -> {d} {c2 == packed.Length} {w2} {back.AsSpan().SequenceEqual(data)}");
        }
        // (corrupt input is invalid data, a short output buffer needs more room)
        var good = new byte[BrotliEncoder.GetMaxCompressedLength(1000)];
        BrotliEncoder.TryCompress(data.AsSpan(0, 1000), good, out int gw);
        var bad = good.AsSpan(0, gw).ToArray();
        bad[gw / 2] ^= 0xFF; bad[1] ^= 0x55;
        using (var dec = new BrotliDecoder())
        {
            var r = dec.Decompress(bad, new byte[2000], out _, out _);
            Console.WriteLine($"corrupt: {r}");
        }
        using (var dec = new BrotliDecoder())
        {
            var r = dec.Decompress(good.AsSpan(0, gw), new byte[10], out int cons, out int wr);
            Console.WriteLine($"short: {r} {wr}");
        }
        Console.WriteLine("empty: " + BrotliEncoder.TryCompress(ReadOnlySpan<byte>.Empty, new byte[16], out int ew) + " " + ew);
    }
}
