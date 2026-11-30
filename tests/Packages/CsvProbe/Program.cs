using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CsvHelper;
using CsvHelper.Configuration;
using CsvHelper.Configuration.Attributes;
using CsvHelper.TypeConversion;

public enum Kind { Small, Large }

public class Item
{
    public int Id { get; set; }
    public string Name { get; set; }
    public decimal Price { get; set; }
    public DateTime? When { get; set; }
    public Kind Kind { get; set; }
    public bool Flag { get; set; }
    [Name("extra note")] public string Note { get; set; }
    [Ignore] public string Hidden { get; set; }
}

public sealed class ItemMap : ClassMap<Item>
{
    public ItemMap()
    {
        Map(m => m.Id).Index(0).Name("ID");
        Map(m => m.Name).Index(1);
        Map(m => m.Price).Index(2).TypeConverterOption.Format("0.00");
        Map(m => m.When).Index(3).TypeConverterOption.Format("yyyy-MM-dd");
        Map(m => m.Kind).Index(4);
        Map(m => m.Flag).Index(5).Default(true);
        Map(m => m.Note).Index(6).Name("extra note");
    }
}

public sealed class UpperConverter : DefaultTypeConverter
{
    public override object ConvertFromString(string text, IReaderRow row, MemberMapData memberMapData) => text?.ToUpperInvariant();
    public override string ConvertToString(object value, IWriterRow row, MemberMapData memberMapData) => ((string)value)?.ToLowerInvariant();
}

public class Plain { public string A { get; set; } public int B { get; set; } public double C { get; set; } }

static class Program
{
    static void Main()
    {
        var ci = CultureInfo.InvariantCulture;
        string text = "Id,Name,Price,When,Kind,Flag,extra note\n1,Apple,1.50,2020-01-02,Small,true,\"has, comma\"\n2,\"Quoted \"\"name\"\"\",20,,Large,false,\n3,Plain,0.1,2021-12-31,Small,false,\"two\nlines\"\n";
        using (var r = new CsvReader(new StringReader(text), new CsvConfiguration(ci) { HasHeaderRecord = true }))
        {
            var items = r.GetRecords<Item>().ToList();
            foreach (var i in items) Console.WriteLine(i.Id + "|" + i.Name + "|" + i.Price + "|" + (i.When?.ToString("yyyy-MM-dd") ?? "null") + "|" + i.Kind + "|" + i.Flag + "|" + i.Note?.Replace("\n", "\\n"));
            using var w = new StringWriter();
            using (var cw = new CsvWriter(w, new CsvConfiguration(ci)))
            {
                cw.Context.RegisterClassMap<ItemMap>();
                cw.WriteRecords(items);
            }
            Console.WriteLine(w.ToString().Replace("\r\n", "\n"));
        }
        using (var r = new CsvReader(new StringReader("a;b;c\n1;2;3\n4;5;6\n"), new CsvConfiguration(ci) { Delimiter = ";", HasHeaderRecord = false }))
        {
            while (r.Read()) Console.WriteLine(string.Join("/", Enumerable.Range(0, r.Parser.Count).Select(i => r.GetField(i))) + " " + r.Parser.Row + " " + r.Parser.RawRow);
        }
        using (var r = new CsvReader(new StringReader("A,B,C\nx,1,2.5\ny,2,3.5\nz,bad,1\n"), new CsvConfiguration(ci)))
        {
            r.Read(); r.ReadHeader();
            var ok = new List<Plain>();
            while (r.Read())
            {
                try { ok.Add(r.GetRecord<Plain>()); }
                catch (TypeConverterException e) { Console.WriteLine("bad: " + e.Text + " in " + e.Context.Reader.CurrentIndex); }
            }
            Console.WriteLine(string.Join(",", ok.Select(p => p.A + p.B + p.C)));
        }
        var cfg = new CsvConfiguration(ci) { HasHeaderRecord = true, TrimOptions = TrimOptions.Trim, PrepareHeaderForMatch = a => a.Header.ToLowerInvariant() };
        using (var r = new CsvReader(new StringReader(" A , B ,C \n  hi , 3 , 4.5 \n"), cfg))
        {
            var p = r.GetRecords<Plain>().First();
            Console.WriteLine(p.A + p.B + p.C);
        }
        using (var w = new StringWriter())
        using (var cw = new CsvWriter(w, new CsvConfiguration(ci) { ShouldQuote = a => a.Field != null && a.Field.Contains("x") }))
        {
            cw.WriteField("ax"); cw.WriteField(12); cw.WriteField(1.5); cw.WriteField(true); cw.WriteField((string)null); cw.NextRecord();
            cw.WriteRecords(new[] { new Plain { A = "q\"x", B = 1, C = 2 } });
            Console.WriteLine(w.ToString().Replace("\r\n", "\n"));
        }
        var anon = new[] { new { Id = 1, Label = "one" }, new { Id = 2, Label = "two" } };
        using (var w = new StringWriter())
        using (var cw = new CsvWriter(w, new CsvConfiguration(ci)))
        {
            cw.WriteRecords(anon);
            Console.WriteLine(w.ToString().Replace("\r\n", "\n"));
        }
    }
}
