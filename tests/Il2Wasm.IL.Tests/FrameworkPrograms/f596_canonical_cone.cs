// f596: the cone of a canonical form (shift 2, Solver.ConeOf): shared code over many instantiations made by reflection runs as
// Ask<__Canon>, where `o is T` is IsInst __Canon and `new List<T>()` makes a List<__Canon>. No constructed type is
// canonical, so the solve's cast filter gave those values an empty set of types (the shift-3 token solve lost the
// shared body's answers, t649). A canonical form admits every type, as object does; this program covers the shared body.
using System;
using System.Collections.Generic;

public interface IAsk { string Query(object o); int Count(object[] all); }
public sealed class Ask<T> : IAsk where T : class
{
    public string Query(object o) => typeof(T).Name + (o is T ? "+" : "-") + new List<T>().GetType().GetGenericArguments()[0].Name.Length;
    public int Count(object[] all)
    {
        var mine = new List<T>();
        foreach (var o in all) if (o is T t) mine.Add(t);
        T[] arr = mine.ToArray();
        return arr.Length * 10 + (arr.Length > 0 && arr[0] is Base b ? b.Weight() : 0);
    }
}
public abstract class Base { public abstract int Weight(); }
public class C0 : Base { public override int Weight() => 1; } public class C1 : Base { public override int Weight() => 2; }
public class C2 { } public class C3 { } public class C4 { } public class C5 : Base { public override int Weight() => 6; }
public class C6 { } public class C7 { } public class C8 { } public class C9 { } public class C10 { } public class C11 { }
public class C12 { } public class C13 { } public class C14 { } public class C15 { } public class C16 { } public class C17 { }

static class Program
{
    static void Main()
    {
        var types = new Type[] { typeof(C0), typeof(C1), typeof(C2), typeof(C3), typeof(C4), typeof(C5), typeof(C6), typeof(C7), typeof(C8),
            typeof(C9), typeof(C10), typeof(C11), typeof(C12), typeof(C13), typeof(C14), typeof(C15), typeof(C16), typeof(C17), typeof(Base) };
        var asks = new IAsk[types.Length];
        for (int i = 0; i < types.Length; i++) asks[i] = (IAsk)Activator.CreateInstance(typeof(Ask<>).MakeGenericType(Type.GetType(types[i].Name)!))!;
        object probe = new C5();
        int plus = 0, len = 0;
        for (int r = 0; r < 50; r++)
            for (int i = 0; i < asks.Length; i++)
            {
                var s = asks[(i * 7 + r) % asks.Length].Query(probe);
                if (s.Contains('+')) plus++;
                len += s.Length;
            }
        Console.WriteLine(plus + " " + len);
        Console.WriteLine(asks[5].Query(probe) + " " + asks[17].Query(probe) + " " + asks[18].Query(probe));
        var all = new object[] { new C5(), new C1(), "s", new C5(), new C0(), new C17() };
        foreach (var a in asks) Console.Write(a.Count(all) + " ");
        Console.WriteLine();
    }
}
