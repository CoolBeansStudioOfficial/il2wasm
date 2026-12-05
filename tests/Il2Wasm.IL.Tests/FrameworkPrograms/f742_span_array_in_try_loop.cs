// A span local read before an array is made and copied into, in a try inside a loop (AsymmetricAlgorithm.ExportArray and
// RSA.TryExportSubjectPublicKeyInfo: `while (true) { byte[] buf = Rent(n); try { if (exporter(buf, out w)) return
// new ReadOnlySpan<byte>(buf, 0, w).ToArray(); } finally { Return(buf); } n *= 2; }`). ToArray inlined tests the span's
// length before `new T[n]` and the CopyTo into it; the plan released the new array at that test, which ran after the array
// was made: the method returned null (NetWasm's Cryptography ExportSubjectPublicKeyInfo and Text.Json property names).
using System;
using System.Buffers;

delegate bool Filler(Span<byte> destination, out int written);

static class Program
{
    static int s_calls;

    static bool Fill(Span<byte> d, out int w)
    {
        s_calls++;
        int need = 3 + s_calls % 4;
        if (d.Length < need) { w = 0; return false; }
        for (int i = 0; i < need; i++) d[i] = (byte)(i * 7 + 1);
        w = need;
        return true;
    }

    static bool Small(Span<byte> d, out int w)
    {
        // asks for a bigger buffer twice before it fits
        if (d.Length < 200) { w = 0; return false; }
        d[0] = 0xAB; d[1] = 0xCD; w = 2; return true;
    }

    static bool Nothing(Span<byte> d, out int w) { w = 0; return true; }

    static byte[] Pooled(Filler f, int size)
    {
        while (true)
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(size);
            int written = 0;
            try
            {
                if (f(buf, out written)) return new ReadOnlySpan<byte>(buf, 0, written).ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
            size = checked(size * 2);
        }
    }

    static unsafe byte[] Pinned(Filler f, int size)
    {
        while (true)
        {
            byte[] buf = new byte[size];
            int written = 0;
            fixed (byte* p = buf)
            {
                try
                {
                    if (f(buf, out written))
                    {
                        ReadOnlySpan<byte> span = new ReadOnlySpan<byte>(buf, 0, written);
                        return span.ToArray();
                    }
                }
                finally { buf[0] ^= 0xFF; }
                size = checked(size * 2);
            }
        }
    }

    static int[] Ints(int n)
    {
        int round = 0;
        while (true)
        {
            int[] scratch = new int[n + round];
            try
            {
                for (int i = 0; i < scratch.Length; i++) scratch[i] = i * i;
                if (++round == 3) return new ReadOnlySpan<int>(scratch, 1, n).ToArray();
            }
            finally { scratch[0] = -1; }
        }
    }

    static string Show(byte[] a) => a is null ? "null" : a.Length + ":" + Convert.ToHexString(a);

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine("pooled " + Show(Pooled(Fill, 16)));
        Console.WriteLine("pooled grow " + Show(Pooled(Small, 16)));
        Console.WriteLine("pooled empty " + Show(Pooled(Nothing, 16)) + " " + ReferenceEquals(Pooled(Nothing, 8), Array.Empty<byte>()));
        for (int i = 0; i < 3; i++) Console.WriteLine("pinned " + Show(Pinned(Fill, 4)));
        Console.WriteLine("pinned grow " + Show(Pinned(Small, 50)));
        Console.WriteLine("ints " + string.Join(",", Ints(5)));
        Console.WriteLine("calls " + s_calls);
    }
}
