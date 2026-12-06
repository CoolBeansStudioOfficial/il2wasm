// Ported from tests/Conformance/001_hello.cs (the old suite): the same program, its entry a plain Main.
using System;

static class Program
{
    static void Main()
    {
        Console.WriteLine("Hello from il2wasm");
        int x = 6 * 7;
        Console.WriteLine(x);
        Console.WriteLine("sum: " + (x + 8));
        for (int i = 0; i < 3; i++) Console.Write(i);
        Console.WriteLine();
    }
}
