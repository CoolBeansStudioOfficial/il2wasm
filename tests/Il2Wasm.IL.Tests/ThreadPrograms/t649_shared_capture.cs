// t649 variant: the probe made in Main and captured by every thread.
// Generic dictionaries under threads: several threads run shared code over made instances at once, each instance's
// dictionary made by whichever thread asks first (the table grows while others read it), every slot answered for its
// own instance on every thread (each thread's probe object is its own).
using System;
using System.Collections.Generic;
using System.Threading;

public interface IAsk { string Query(object o); }
public sealed class Ask<T> : IAsk where T : class
{
    public string Query(object o) => typeof(T).Name + (o is T ? "+" : "-") + new List<T>().GetType().GetGenericArguments()[0].Name.Length;
}
public class C0 { } public class C1 { } public class C2 { } public class C3 { } public class C4 { } public class C5 { }
public class C6 { } public class C7 { } public class C8 { } public class C9 { } public class C10 { } public class C11 { }
public class C12 { } public class C13 { } public class C14 { } public class C15 { } public class C16 { } public class C17 { }

static class Program
{
    static void Main()
    {
        var types = new Type[] { typeof(C0), typeof(C1), typeof(C2), typeof(C3), typeof(C4), typeof(C5), typeof(C6), typeof(C7), typeof(C8),
            typeof(C9), typeof(C10), typeof(C11), typeof(C12), typeof(C13), typeof(C14), typeof(C15), typeof(C16), typeof(C17) };
        var asks = new IAsk[types.Length];
        for (int i = 0; i < types.Length; i++) asks[i] = (IAsk)Activator.CreateInstance(typeof(Ask<>).MakeGenericType(Type.GetType(types[i].Name)!))!;
        object probe = new C5();
        var results = new string[4];
        var threads = new Thread[4];
        for (int t = 0; t < 4; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                int plus = 0, len = 0;
                for (int r = 0; r < 200; r++)
                    for (int i = 0; i < asks.Length; i++)
                    {
                        var s = asks[(i * (me + 1) + r) % asks.Length].Query(probe);
                        if (s.Contains('+')) plus++;
                        len += s.Length;
                    }
                results[me] = plus + " " + len;
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();
        foreach (var r in results) Console.WriteLine(r);
        object last = new C5();
        Console.WriteLine(asks[5].Query(last) + " " + asks[17].Query(last));
    }
}
