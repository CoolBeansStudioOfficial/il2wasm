// A primitive whose address is taken only as the this of its own methods (Ir/CopyThis.cs): the variable stays a value
// and each call gets a copy. The calls see the variable's value at the call (ToString, with a format, a provider, both,
// Equals, CompareTo, GetHashCode, TryFormat, the constrained calls of a generic's object methods), in loops whose
// running value is printed with `+` (the case that kept it in memory), in arguments (ldarga), beside variables whose
// address does escape (ref, out, a pointer: they stay in the frame and a callee's writes are seen), written in a try,
// read in a finally, with the call's other arguments read from the same variable.
// IL2WASM_NO_COPY_THIS=1: every such variable in the frame.
using System;
using System.Globalization;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Inc(ref long x) => x += 10;
    [MethodImpl(MethodImplOptions.NoInlining)] static void Set(out int x) => x = 42;
    [MethodImpl(MethodImplOptions.NoInlining)] static string Arg(int a, double d) { a += 3; d *= 2; return a.ToString() + "|" + d.ToString("F2", CultureInfo.InvariantCulture) + "|" + a.CompareTo(7) + "|" + d.Equals(3.0); }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Obj<T>(T v) => v!.ToString() + ":" + v.GetHashCode() + ":" + v.Equals(v);

    static unsafe void Main()
    {
        long sum = 0;
        for (int i = 0; i < 1000; i++) { sum += i * 3; if (i % 250 == 0) Console.WriteLine("at " + i + " sum " + sum); }
        Console.WriteLine("sum " + sum + " hex " + sum.ToString("X") + " inv " + sum.ToString(CultureInfo.InvariantCulture) + " both " + sum.ToString("N0", CultureInfo.InvariantCulture));
        int a = 5, b = 9;
        Console.WriteLine(a.Equals(b) + " " + a.CompareTo(b) + " " + b.CompareTo(a) + " " + a.CompareTo(a) + " " + (a.GetHashCode() == 5));
        double d = 2.5, e = double.NaN;
        Console.WriteLine(d.CompareTo(e) + " " + e.Equals(e) + " " + e.Equals(double.NaN) + " " + d.ToString("R", CultureInfo.InvariantCulture) + " " + d.Equals((object)2.5));
        char c = 'x';
        Console.WriteLine(c.ToString() + c.CompareTo('a') + c.Equals('x'));
        Span<char> buf = stackalloc char[16];
        int n = 12345;
        Console.WriteLine(n.TryFormat(buf, out int w) + " " + new string(buf.Slice(0, w)));
        Console.WriteLine(Arg(4, 1.5) + " " + Obj(77) + " " + Obj(1.25f) + " " + Obj('q'));
        // (escapes: in the frame, the callee's writes seen by the calls after)
        long r = 1;
        Inc(ref r);
        Console.WriteLine(r.ToString() + " " + r.CompareTo(11L));
        Set(out int o);
        Console.WriteLine(o.ToString());
        int p = 3;
        int* pp = &p;
        *pp = 8;
        Console.WriteLine(p.ToString());
        // (written in a try, read in a finally)
        int t = 0;
        try { for (int i = 0; i < 5; i++) t += i; if (t > 100) throw new InvalidOperationException(); }
        finally { Console.WriteLine("finally " + t.ToString()); }
        // (the call's argument reads the same variable)
        int s = 6;
        Console.WriteLine(s.CompareTo(s) + " " + s.Equals(s) + " " + s.ToString(s > 5 ? "D3" : "D1"));
        uint u = uint.MaxValue; byte by = 200; short sh = -3; ulong ul = 1UL << 63; nint ni = -7; bool bo = true; float f = 0.1f;
        Console.WriteLine(u.ToString() + " " + by.ToString() + " " + sh.ToString() + " " + ul.ToString() + " " + ni.ToString() + " " + bo.ToString() + " " + f.ToString(CultureInfo.InvariantCulture));
    }
}
