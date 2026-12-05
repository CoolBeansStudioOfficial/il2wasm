// A type named by an attribute's argument keeps what the attribute's parameter is annotated for, as ILLink and NativeAOT keep it:
// TypeConverterAttribute(Type) and TypeConverterAttribute(string) are [DynamicallyAccessedMembers(PublicConstructors)], and
// TypeDescriptor.GetConverter makes the converter with GetConstructor(new[] { typeof(Type) }), else Activator.CreateInstance.
// A converter whose only constructor takes the Type (ComponentConverter, for a Component) was "not found": il2wasm threw
// MissingMethodException where .NET made it (NetWasm's System.ComponentModel TypeDescriptor case).
using System;
using System.ComponentModel;
using System.Globalization;

sealed class NamedConverter : TypeConverter
{
    public NamedConverter(Type type) { Seen = type.Name; }
    public string Seen;
}

// (framework converters whose only constructor takes the Type: a type of the program's own assembly named by typeof is not
// found by Type.GetType under the test oracle, which loads the program into an AssemblyLoadContext of its own)
[TypeConverter(typeof(ReferenceConverter))]
sealed class Gauge { public override string ToString() => "gauge"; }

[TypeConverter("NamedConverter")]
sealed class Dial { }

sealed class Part : Component { }
sealed class Holder : MarshalByValueComponent { }

static class Program
{
    static void Main()
    {
        var c = TypeDescriptor.GetConverter(typeof(Gauge));
        Console.WriteLine(c.GetType().Name + " " + c.ConvertToString(new Gauge()) + " " + c.GetStandardValuesSupported());
        Console.WriteLine(TypeDescriptor.GetConverter(typeof(Holder)).GetType().Name);
        var n = TypeDescriptor.GetConverter(typeof(Dial));
        Console.WriteLine(n.GetType().Name + " " + (n as NamedConverter)?.Seen);
        var p = TypeDescriptor.GetConverter(typeof(Part));
        Console.WriteLine(p.GetType().Name + " " + p.GetPropertiesSupported());
        using var part = new Part();
        Console.WriteLine(TypeDescriptor.GetConverter(part).GetType().Name);
        using var plain = new Component();
        Console.WriteLine(TypeDescriptor.GetConverter(plain).GetType().Name + " " + TypeDescriptor.GetConverter(plain).CanConvertTo(typeof(string)));
    }
}
