// live: 8
// Loop-free counts and shared generic code (shift 3 piece counts, SHIFT-3.md 2.4.2): a value of shared canonical code
// (__Canon) can have an empty exact type set, which is no evidence that its objects count without a loop: the objects it
// holds at run time can be cycle groups' members, whose counts go through the group protocol (count words below -1).
// Here IQueryable queries over an array are compiled from expression trees on several threads at once: the rewriter makes
// Enumerable methods generic with MakeGenericMethod and the compiled lambdas run through DelegateHelpers.FuncThunk<T>
// (shared code over the closure). Taken as loop-free, that thunk's counts skipped the members' and the iterator read a
// freed source (f199's NullReferenceException). The 8 objects live at the end are the program's own, the same with every
// count a loop (IL2WASM_NO_LOOPFREE_COUNTS=1): the four people and the closures the expression trees keep.
using System;
using System.Linq;
using System.Threading;

sealed record Person(string Name, int Age, string City);

static class Program
{
    static void Main()
    {
        var people = new[] { new Person("Ann", 31, "Oslo"), new Person("Bob", 25, "Rome"), new Person("Cy", 42, "Oslo"), new Person("Di", 25, "Kyiv") };
        var results = new string[3];
        var threads = new Thread[results.Length];
        for (int t = 0; t < threads.Length; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                string s = "";
                for (int r = 0; r < 3; r++)
                {
                    var q = people.AsQueryable();
                    s = string.Join(",", q.Where(p => p.Age > 26 + me).Select(p => p.Name)) + ";" + q.Count(p => p.City == "Oslo");
                }
                results[me] = s;
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();
        foreach (var r in results) Console.WriteLine(r);
        Console.WriteLine(string.Join(",", people.AsQueryable().OrderBy(p => p.Name).Select(p => p.Name + p.Age)));
    }
}
