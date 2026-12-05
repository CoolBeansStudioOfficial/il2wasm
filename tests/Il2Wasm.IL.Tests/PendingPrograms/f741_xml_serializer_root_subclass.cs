// PENDING: these are bugs of XmlSerializer's reflection-only mode, the one it takes without dynamic code (NativeAOT too).
// .NET forced to SerializationMode.ReflectionOnly prints the same as il2wasm ("read null" for <int>, ArgumentNullException
// 'type' for the subclass): ReflectionXmlSerializationReader.CreateUnknownNodeException(object) makes the exception and
// drops it, and ShouldUseReflectionBasedSerialization ignores a subclass made by the protected constructor. System.Private.Xml
// is stock IL, so a fix would patch one library's methods: needs the owner's ruling. (NetWasm library:System.Xml.Tests.)
// XmlSerializer as .NET runs it (its generated serializers), not as its reflection-only mode does: an element other than
// the mapped root is rejected, not read as null; and a subclass made by the protected constructor writes and reads through
// its own CreateWriter/CreateReader instead of failing with ArgumentNullException ('type'). (NetWasm's System.Xml case.)
using System;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Serialization;

public readonly record struct Point(int X, int Y);

sealed class PointSerializer : XmlSerializer
{
    protected override XmlSerializationWriter CreateWriter() => new PointWriter();
    protected override void Serialize(object? o, XmlSerializationWriter writer) => ((PointWriter)writer).Write((Point)o!);
    protected override XmlSerializationReader CreateReader() => new PointReader();
    protected override object Deserialize(XmlSerializationReader reader) => ((PointReader)reader).Read();
}

sealed class PointWriter : XmlSerializationWriter
{
    protected override void InitCallbacks() { }
    public void Write(Point point)
    {
        WriteStartDocument();
        WriteStartElement("point", string.Empty, null, false);
        WriteAttribute("x", point.X.ToString(CultureInfo.InvariantCulture));
        WriteAttribute("y", point.Y.ToString(CultureInfo.InvariantCulture));
        WriteEndElement();
    }
}

sealed class PointReader : XmlSerializationReader
{
    protected override void InitCallbacks() { }
    protected override void InitIDs() { }
    public Point Read()
    {
        Reader.MoveToContent();
        var p = new Point(int.Parse(Reader.GetAttribute("x")!, CultureInfo.InvariantCulture), int.Parse(Reader.GetAttribute("y")!, CultureInfo.InvariantCulture));
        Reader.Skip();
        return p;
    }
}

public class Item { public string? Name; public int Count; }

static class Program
{
    static string Write(XmlSerializer s, object? o)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using (var w = XmlWriter.Create(output, new XmlWriterSettings { OmitXmlDeclaration = true })) s.Serialize(w, o);
        return output.ToString();
    }

    static void Read(XmlSerializer s, string xml)
    {
        try { Console.WriteLine("read " + (s.Deserialize(XmlReader.Create(new StringReader(xml))) ?? "null")); }
        catch (Exception e) { Console.WriteLine($"{e.GetType().Name}: {e.Message} / {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
    }

    static void Main()
    {
        var count = new XmlSerializer(typeof(int), new XmlRootAttribute("count") { Namespace = "urn:c" });
        Console.WriteLine(Write(count, 5));
        Read(count, "<count xmlns=\"urn:c\">5</count>");
        Read(count, "<int>5</int>");
        Read(count, "<count>5</count>");

        var item = new XmlSerializer(typeof(Item));
        string x = Write(item, new Item { Name = "a", Count = 2 });
        Console.WriteLine(x);
        Read(item, x);
        Read(item, "<Other />");

        var points = new PointSerializer();
        try
        {
            string p = Write(points, new Point(3, 4));
            Console.WriteLine(p);
            Read(points, p);
            Console.WriteLine(points.CanDeserialize(XmlReader.Create(new StringReader(p))));
        }
        catch (Exception e) { Console.WriteLine($"{e.GetType().Name}: {e.Message} / {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
    }
}
