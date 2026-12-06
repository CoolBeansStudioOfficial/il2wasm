// A span local written again on every pass of a loop: `encoded.AsSpan(0, n).ToArray()` with ToArray inlined is
// `var s = new Span(encoded, 0, n); var d = new byte[s.Length]; s.CopyTo(d)`, and CopyTo takes the local's address and a
// span over d, so the plan counts d among what the local may hold (a callee with a ref span `this` could store its
// span argument there). The read of the local at the top of the next pass took d as its base again, though the store
// at the top of the pass had replaced it: d was live round the loop, past its own definition, released before the
// phi of ToArray's result read it, and the array the caller got was freed (a NullReferenceException at its Length;
// NetWasm's BinaryPrimitives, SpanMemory and GenericCharacterValueModels corpora). A whole store of the local ends
// what earlier writes put in it.
using System;
using System.Buffers.Text;

static class Program
{
    static int Bytes(byte[] bytes)
    {
        var hash = bytes.Length;
        foreach (var value in bytes) hash = unchecked(hash * 31 + value);
        return hash;
    }

    static int Slices(int[] lengths)
    {
        var hash = 19;
        foreach (var length in lengths)
        {
            var encoded = new byte[8];
            for (int i = 0; i < encoded.Length; i++) encoded[i] = (byte)(i * 7 + length);
            hash = unchecked(hash * 31 + Bytes(encoded.AsSpan(0, length).ToArray()));
        }
        return hash;
    }

    static int Encoded(int[] lengths)
    {
        var hash = 19;
        foreach (var length in lengths)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)(i * 37 + 22);
            var encoded = new byte[Base64.GetMaxEncodedToUtf8Length(length)];
            var status = Base64.EncodeToUtf8(data, encoded, out var consumed, out var written);
            hash = unchecked(hash * 31 + (int)status * 1000 + consumed * 10 + written);
            hash = unchecked(hash * 31 + Bytes(encoded.AsSpan(0, written).ToArray()));
            var decoded = new byte[Base64.GetMaxDecodedFromUtf8Length(written)];
            status = Base64.DecodeFromUtf8(encoded.AsSpan(0, written), decoded, out consumed, out var decodedLength);
            hash = unchecked(hash * 31 + (int)status * 1000 + consumed * 10 + decodedLength);
        }
        return hash;
    }

    static void Run(string name, Func<int> f)
    {
        try { Console.WriteLine(name + " " + f()); }
        catch (Exception e) { Console.WriteLine(name + " " + e.GetType().Name); }
    }

    static void Main()
    {
        Run("slices 1 2", () => Slices(new[] { 1, 2 }));
        Run("slices 0 1", () => Slices(new[] { 0, 1 }));
        Run("slices 0 0", () => Slices(new[] { 0, 0 }));
        Run("slices 3 0 5 8", () => Slices(new[] { 3, 0, 5, 8 }));
        Run("encoded", () => Encoded(new[] { 0, 1, 2, 3, 4, 5, 11, 16, 33, 100 }));
    }
}
