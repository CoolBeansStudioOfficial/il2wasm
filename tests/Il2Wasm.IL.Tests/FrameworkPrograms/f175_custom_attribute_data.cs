// CustomAttributeData of attributes on a type, a method, a field and a property: the constructor's typed arguments (integers, string, Type, enum, array,
// object) and the named ones, as .NET reads them from the blob (Microsoft.Extensions.Logging reads a provider's alias so).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

enum Mode { Off, On = 5 }

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
sealed class InfoAttribute : Attribute
{
    public int Number; public string Label { get; set; }
    public InfoAttribute(string name) { }
    public InfoAttribute(int a, long b, bool c, char d, double e, float f, byte g) { }
    public InfoAttribute(Type t, Mode m, string[] names, int[] numbers) { }
    public InfoAttribute(object o, object p, object q) { }
}

[Info("provider")]
[Info(7, -9000000000L, true, 'x', 2.5, 1.5f, 200, Number = 3, Label = "lbl")]
[Info(typeof(List<int>), Mode.On, new[] { "a", "b" }, new[] { 1, 2, 3 })]
[Info("boxed", 42, Mode.On)]
class Target
{
    [Info("field")] public int F;
    [Info("prop", Number = 9)] public string P { get; set; }
    [Info("method")] public void M() { }
}

static class Program
{
    static string Show(CustomAttributeTypedArgument a)
    {
        string v = a.Value switch
        {
            null => "null",
            string s => "\"" + s + "\"",
            Type t => "typeof(" + t.Name + ")",
            System.Collections.IEnumerable e when a.Value is not string => "[" + string.Join(",", e.Cast<CustomAttributeTypedArgument>().Select(Show)) + "]",
            CustomAttributeTypedArgument n => "nested " + Show(n),
            _ => a.Value + ""
        };
        return a.ArgumentType.Name + ":" + v;
    }

    static void Dump(string title, IList<CustomAttributeData> data)
    {
        Console.WriteLine(title + " " + data.Count);
        foreach (var d in data.OrderBy(x => x.ConstructorArguments.Count).ThenBy(x => x.ConstructorArguments.Count > 0 ? Show(x.ConstructorArguments[0]) : ""))
        {
            Console.WriteLine("  " + d.AttributeType.FullName + " (" + string.Join(", ", d.ConstructorArguments.Select(Show)) + ")"
                + string.Concat(d.NamedArguments.OrderBy(n => n.MemberName).Select(n => " " + (n.IsField ? "field " : "prop ") + n.MemberName + "=" + Show(n.TypedValue))));
        }
    }

    static void Main()
    {
        Dump("type", typeof(Target).GetCustomAttributesData());
        Dump("field", CustomAttributeData.GetCustomAttributes(typeof(Target).GetField("F")!));
        Dump("prop", CustomAttributeData.GetCustomAttributes(typeof(Target).GetProperty("P")!));
        Dump("method", typeof(Target).GetMethod("M")!.GetCustomAttributesData());
    }
}
