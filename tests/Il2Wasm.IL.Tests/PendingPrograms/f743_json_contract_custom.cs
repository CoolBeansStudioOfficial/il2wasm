// PENDING (work/nw-libraries): JsonTypeInfo.CreateJsonTypeInfo<T> asks the reflection resolver for T's converter, and
// ObjectConverterFactory makes SmallObjectWithParameterizedConstructorConverter`5<Person, int, string, object, object> with
// MakeGenericType from the constructor's parameter types at run time: an instantiation over a value type the program never
// makes, so il2wasm throws PlatformNotSupportedException ("not a type the program makes"). .NET's JIT makes it; NativeAOT
// would need the instantiation found at compile time too. Split from f740 (whose property names now pass).
// The contract-customisation API over metadata built the way the source generator builds it: a property added to a
// JsonTypeInfo writes its name section ("Number":) like the generated ones.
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
        // the contract-customisation API: the same property-name section
        var custom = JsonTypeInfo.CreateJsonTypeInfo<Person>(new JsonSerializerOptions { TypeInfoResolver = new Resolver() });
        var p = custom.CreateJsonPropertyInfo(typeof(int), "Number");
        p.Get = static o => ((Person)o).Id * 2;
        custom.Properties.Add(p);
        Console.WriteLine(JsonSerializer.Serialize(new Person(21, "x"), custom));
    }
}
