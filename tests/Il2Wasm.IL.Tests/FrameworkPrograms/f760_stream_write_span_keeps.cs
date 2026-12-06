// Stream.Write(ReadOnlySpan<byte>)'s base implementation rents an array, calls the virtual Write(byte[], int, int) with
// it and returns it to the pool in a finally. A subclass that keeps the array it was given (ImageSharp's deflater keeps
// its input) must not take the caller's local away: the finally still returns the same array.
using System;
using System.IO;

sealed class Keeping : Stream
{
    byte[] kept;
    long total;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => total;
    public override long Position { get => total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count)
    {
        kept = buffer;
        for (int i = offset; i < offset + count; i++) total += buffer[i];
    }
    public int KeptLength => kept == null ? -1 : kept.Length >= 0 ? 1 : 0;
}

static class Program
{
    static void Main()
    {
        var s = new Keeping();
        Span<byte> data = stackalloc byte[100];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)i;
        s.Write(data);
        s.Write(data.Slice(10, 20));
        Stream b = s;
        b.Write(data.Slice(3));
        Console.WriteLine(s.Length + " " + s.KeptLength);
    }
}
