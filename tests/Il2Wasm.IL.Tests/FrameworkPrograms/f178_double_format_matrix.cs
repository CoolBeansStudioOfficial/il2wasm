// Every double formatted with every standard and custom format and the invariant culture, printed one by one (a hash of them differed between the
// checked and the shipped build in NetWasm's NumberFormattingCorpusTests).
using System;
using System.Globalization;

static class Program
{
    static readonly string[] Formats =
    {
        "", "G", "G3", "G17", "R", "F0", "F2", "F7", "E", "e3", "N", "N0", "N3",
        "P", "P1", "C", "C0", "C3", "X", "x4", "0.00", "#,##0.###", "0.0e+00", "00.0;(00.0);zero", "%0", "0.###E-000",
    };

    static readonly double[] Doubles =
    {
        0, -0.0, 1234.5, -1234.5, 0.000123, 1e21, 1.5e-310, double.MaxValue, double.Epsilon,
        0.125, 2.5, 3.5, 1.0 / 3, double.NaN, double.PositiveInfinity, double.NegativeInfinity,
    };

    static string Try(Func<string> f)
    {
        try { return f(); } catch (Exception e) { return e.GetType().Name; }
    }

    static void Main()
    {
        var ci = CultureInfo.InvariantCulture;
        foreach (var v in Doubles)
            foreach (var f in Formats)
                Console.WriteLine(v.ToString("R", ci) + " [" + f + "] " + Try(() => v.ToString(f, ci)));
    }
}
