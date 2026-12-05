// A callvirt whose receiver may be null, of a callee whose first effect is not a read of `this` (a static store, an
// argument's arithmetic, a call), inlined behind an explicit null test (Ir/Inline.cs, IL2WASM_NO_NULL_SPLIT): .NET throws
// NullReferenceException at the call, before the callee runs, so none of the callee's effects happen. Also in a loop, in a
// try with a finally, on a static field that may be null (TryGetValue on a static dictionary), and with a value returned.
using System;
using System.Collections.Generic;

sealed class Counter
{
    public static int s_calls;
    public int Value = 7;
    public int Bump(int x) { s_calls++; return x + Value; }
    public int Twice(int x) => x * 2;
    public void Log(string s) { Console.WriteLine("log " + s); Value++; }
}

static class Program
{
    static Dictionary<string, int> s_map;
    static Counter s_counter;

    static string Try(Func<int> f)
    {
        try { return f().ToString(); }
        catch (NullReferenceException e) { return e.GetType().Name + "(" + e.Message + ")"; }
    }

    static int Loop(Counter c, int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++) sum += c.Twice(i);
        return sum;
    }

    static int Lookup(string k) => s_map.TryGetValue(k, out var v) ? v : -1;

    static int WithFinally(Counter c)
    {
        int r = 0;
        try { r = c.Bump(1); }
        finally { Console.WriteLine("finally " + Counter.s_calls); }
        return r;
    }

    static void Main()
    {
        var c = new Counter();
        Counter none = null;
        Console.WriteLine(Try(() => c.Bump(1)) + " " + Counter.s_calls);
        Console.WriteLine(Try(() => none.Bump(1)) + " " + Counter.s_calls);
        Console.WriteLine(Try(() => c.Twice(21)) + " " + Try(() => none.Twice(21)));
        Console.WriteLine(Try(() => Loop(c, 10)) + " " + Try(() => Loop(none, 10)) + " " + Try(() => Loop(none, 0)));
        Console.WriteLine(Try(() => { none.Log("x"); return 0; }) + " " + Try(() => { c.Log("y"); return c.Value; }));
        Console.WriteLine(Try(() => Lookup("a")));
        s_map = new Dictionary<string, int> { ["a"] = 1 };
        Console.WriteLine(Try(() => Lookup("a")) + " " + Try(() => Lookup("b")));
        Console.WriteLine(Try(() => WithFinally(s_counter)) + " " + Counter.s_calls);
        s_counter = c;
        Console.WriteLine(Try(() => WithFinally(s_counter)) + " " + Counter.s_calls);
    }
}
