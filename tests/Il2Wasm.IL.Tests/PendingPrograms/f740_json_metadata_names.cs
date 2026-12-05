// PENDING (WIP, work/nw-libraries): fails, writes {9,"Grace"}; JsonPropertyInfo.EscapedNameSection reads null after ValidateAndCachePropertyName set it (NameAsUtf8Bytes is fine). Move back to FrameworkPrograms when fixed.
// System.Text.Json with metadata built the way the source generator builds it (JsonMetadataServices, no reflection):
// each property's name section ("Id":) must be written before its value, and read back.
// (NetWasm's System.Text.Json and System.Net.Http.Json library cases wrote {9,"Grace"} for {"Id":9,"Name":"Grace"}.)
using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

public sealed record Person(int Id, string Name);

sealed class Resolver : IJsonTypeInfoResolver
{
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
    {
        if (type == typeof(int)) return JsonMetadataServices.CreateValueInfo<int>(options, JsonMetadataServices.Int32Converter);
        if (type == typeof(string)) return JsonMetadataServices.CreateValueInfo<string>(options, JsonMetadataServices.StringConverter);
        if (type != typeof(Person)) return null;
        var values = new JsonObjectInfoValues<Person>
        {
            ObjectWithParameterizedConstructorCreator = static args => new Person((int)args[0], (string)args[1]),
            PropertyMetadataInitializer = _ => new JsonPropertyInfo[]
            {
                JsonMetadataServices.CreatePropertyInfo<int>(options, new JsonPropertyInfoValues<int>
                {
                    IsProperty = true, IsPublic = true, DeclaringType = typeof(Person), PropertyName = "Id",
                    Getter = static o => ((Person)o).Id,
                }),
                JsonMetadataServices.CreatePropertyInfo<string>(options, new JsonPropertyInfoValues<string>
                {
                    IsProperty = true, IsPublic = true, DeclaringType = typeof(Person), PropertyName = "Name",
                    Getter = static o => ((Person)o).Name,
                }),
            },
            ConstructorParameterMetadataInitializer = static () => new JsonParameterInfoValues[]
            {
                new() { Name = "Id", ParameterType = typeof(int), Position = 0 },
                new() { Name = "Name", ParameterType = typeof(string), Position = 1 },
            },
        };
        return JsonMetadataServices.CreateObjectInfo(options, values);
    }
}

static class Program
{
    static void Main()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new Resolver() };
        string json = JsonSerializer.Serialize(new Person(9, "Grace"), options);
        Console.WriteLine(json);
        Person back = JsonSerializer.Deserialize<Person>("{\"Id\":7,\"Name\":\"Ada\"}", options)!;
        Console.WriteLine(back);
        Console.WriteLine(JsonSerializer.Deserialize<Person>(json, options));

        // the contract-customisation API: the same property-name section
        var custom = JsonTypeInfo.CreateJsonTypeInfo<Person>(new JsonSerializerOptions { TypeInfoResolver = new Resolver() });
        var p = custom.CreateJsonPropertyInfo(typeof(int), "Number");
        p.Get = static o => ((Person)o).Id * 2;
        custom.Properties.Add(p);
        Console.WriteLine(JsonSerializer.Serialize(new Person(21, "x"), custom));
    }
}
