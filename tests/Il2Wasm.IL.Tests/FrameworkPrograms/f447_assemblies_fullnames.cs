// Ported from tests/Conformance/054_assemblies_fullnames.cs (the old suite): the same program, its entry a plain Main; the program's own assembly name is printed as <self> (the test runner names it, differently for the .NET oracle and il2wasm).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
class X<T> { public class In { } }
static class Program {
  static readonly string Self = typeof(Program).Assembly.GetName().Name!;
  static void P(string s) => Console.WriteLine(s.Replace(Self, "<self>"));
  static void Main() {
    P(typeof(List<int>).FullName);
    P(typeof(X<string>).FullName);
    P(typeof(Dictionary<string, X<int>>).FullName);
    P(typeof(X<int>).AssemblyQualifiedName);
    P(typeof(X<int>.In).FullName);
    P(typeof(List<int>).ToString() + " " + typeof(List<>).FullName);
    P(typeof(int[]).FullName + " " + typeof(List<int>[]).FullName);
    P(typeof(int).MakeByRefType().FullName + " " + typeof(int).AssemblyQualifiedName);
    ReadOnlySpan<char> sp = "1.23"; Range r = 2..4; Console.WriteLine(sp[r].ToString());
    var a = typeof(Program).Assembly;
    P(a.FullName + " | " + a.GetName().Name + " " + a.GetName().Version + " | " + a);
    P((a == Assembly.GetExecutingAssembly()) + " " + (Assembly.GetEntryAssembly() != null) + " " + (typeof(int).Assembly == typeof(string).Assembly) + " " + (a == typeof(int).Assembly));
    P(typeof(object).Assembly.GetName().Name + " " + typeof(Enumerable).Assembly.GetName().Name + " " + typeof(int[]).Assembly.GetName().Name + " " + typeof(X<int>).Assembly.GetName().Name);
  }
}
