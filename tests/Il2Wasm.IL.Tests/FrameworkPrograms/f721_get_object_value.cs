// RuntimeHelpers.GetObjectValue copies a boxed value type unless it is a primitive or an enum (CoreCLR's rule; Visual
// Basic calls it on every late-bound assignment so a boxed struct is not shared). il2wasm returned the object itself
// for everything (NetWasm's RuntimeHelpersCompilerContracts corpus).
using System;
using System.Runtime.CompilerServices;

static class Program
{
    struct Mutable { public byte Prefix; public long Number; public object Reference; }
    struct Generic<T> { public T Value; public object Reference; }
    enum Small : short { First = 1, Second = 2 }

    static void Main()
    {
        object shared = new object();
        object reference = new object();
        Console.WriteLine(RuntimeHelpers.GetObjectValue(null) is null);
        Console.WriteLine(ReferenceEquals(reference, RuntimeHelpers.GetObjectValue(reference)));
        object i = 42, n = (nint)43, u = (nuint)44, d = 2.5, c = 'x', b = true;
        foreach (var o in new[] { i, n, u, d, c, b })
            Console.WriteLine(o.GetType().Name + " same " + ReferenceEquals(o, RuntimeHelpers.GetObjectValue(o)));
        object e = Small.Second;
        Console.WriteLine("enum same " + ReferenceEquals(e, RuntimeHelpers.GetObjectValue(e)));

        object original = new Mutable { Prefix = 3, Number = 17, Reference = shared };
        object copy = RuntimeHelpers.GetObjectValue(original);
        Unsafe.Unbox<Mutable>(original).Number = 29;
        var cv = (Mutable)copy;
        Console.WriteLine("struct same " + ReferenceEquals(original, copy) + " " + cv.Prefix + " " + cv.Number + " " + ReferenceEquals(cv.Reference, shared) + " " + ((Mutable)original).Number);

        object g = new Generic<int> { Value = 31, Reference = shared };
        object gc = RuntimeHelpers.GetObjectValue(g);
        Unsafe.Unbox<Generic<int>>(g).Value = 37;
        Console.WriteLine("generic same " + ReferenceEquals(g, gc) + " " + ((Generic<int>)gc).Value + " " + ReferenceEquals(((Generic<int>)gc).Reference, shared));

        object m = 123.5m, t = new DateTime(638900000000000000L);
        object mc = RuntimeHelpers.GetObjectValue(m), tc = RuntimeHelpers.GetObjectValue(t);
        Console.WriteLine("decimal same " + ReferenceEquals(m, mc) + " " + (decimal)mc);
        Console.WriteLine("datetime same " + ReferenceEquals(t, tc) + " " + ((DateTime)tc).Ticks);
        // (the copy is a box of its own: its references are counted, the original's released apart from it)
        original = null; g = null;
        Console.WriteLine(((Mutable)copy).Reference == shared);
    }
}
