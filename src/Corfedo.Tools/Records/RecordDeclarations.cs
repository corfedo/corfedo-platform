using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Corfedo.Tools.Records;

/// <summary>
/// The script records of catalog tools as scripts see them: their JSON with camelCase names and absent values omitted, their TypeScript
/// declarations and the declared fields of each record type, all derived from the record types by reflection. A nullable member is an
/// optional field; a list is an array; a date is an ISO 8601 string; an enum is one of its values as lower-case words, as the text form
/// writes them (NotSupported is "not supported").
/// </summary>
public static class RecordDeclarations
{
    private static readonly JsonNamingPolicy Words = new WordsPolicy();

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(Words, allowIntegerValues: false) }
    };

    private static readonly ConcurrentDictionary<Type, IReadOnlyList<RecordType>> Reached = new();

    /// <summary>A record type: its name and fields in declaration order.</summary>
    public sealed record RecordType
    {
        public required Type Type { get; init; }
        public required IReadOnlyList<RecordField> Fields { get; init; }
        public string Name => Type.Name;
    }

    /// <summary>A field: its JSON name, TypeScript type, whether it may be absent, its comment and the record type it holds, if any.</summary>
    public sealed record RecordField
    {
        public required string Name { get; init; }
        public required string Script { get; init; }
        public required bool Optional { get; init; }
        public string? Description { get; init; }
        public Type? Record { get; init; }
    }

    public static string Serialize(object record) => JsonSerializer.Serialize(record, record.GetType(), Json);

    /// <summary>The record types a tool's record reaches, the tool's record first, each once.</summary>
    public static IReadOnlyList<RecordType> Of(Type record) => Reached.GetOrAdd(record, root =>
    {
        List<RecordType> types = [];
        var pending = new Queue<Type>([root]);
        var seen = new HashSet<Type> { root };
        // NullabilityInfoContext caches per member without synchronization, so each walk has its own.
        var nullability = new NullabilityInfoContext();
        while (pending.TryDequeue(out var type))
        {
            var fields = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(x => Field(x, nullability)).ToArray();
            types.Add(new() { Type = type, Fields = fields });
            foreach (var nested in fields.Select(x => x.Record).OfType<Type>())
                if (seen.Add(nested)) pending.Enqueue(nested);
        }

        return types;
    });

    /// <summary>
    /// The TypeScript declarations of the tools' records: a <c>Results</c> interface from tool name to record, then the record types more
    /// than one field or tool holds, each once in the order the tools reach them. A type held once is written in place.
    /// </summary>
    public static string TypeScript(IEnumerable<ToolDefinition> tools) => TypeScript("Results", tools.Select(x => (x.Name, x.Record)));

    /// <summary>The same for records named by key in an interface named <paramref name="name"/>.</summary>
    public static string TypeScript(string name, IEnumerable<(string Name, Type Record)> records)
    {
        var roots = records.ToArray();
        var types = new List<RecordType>();
        foreach (var root in roots)
            types.AddRange(Of(root.Record).Where(x => types.All(y => y.Type != x.Type)));
        var held = types.SelectMany(x => x.Fields).Select(x => x.Record).OfType<Type>().Concat(roots.Select(x => x.Record))
            .CountBy(x => x).ToDictionary(x => x.Key, x => x.Value);
        var named = types.Where(x => held[x.Type] > 1).ToDictionary(x => x.Type);
        var all = types.ToDictionary(x => x.Type);
        var text = new StringBuilder("interface ").Append(name).Append(" {\n");
        foreach (var root in roots)
            text.Append(root.Name).Append(": ").Append(Reference(root.Record, "")).Append(";\n");
        text.Append("}\n");
        foreach (var type in named.Values)
            Body(text.Append("interface ").Append(type.Name).Append(' '), type).Append('\n');
        return text.ToString();

        string Reference(Type type, string suffix) => named.ContainsKey(type) ? type.Name + suffix : Body(new(), all[type]).Append(suffix).ToString();

        StringBuilder Body(StringBuilder body, RecordType type)
        {
            body.Append('{');
            foreach (var field in type.Fields)
            {
                if (field.Description is not null)
                    body.Append(" /** ").Append(field.Description).Append(" */");
                body.Append(' ').Append(field.Name).Append(field.Optional ? "?: " : ": ")
                    .Append(field.Record is { } record ? Reference(record, field.Script[record.Name.Length..]) : field.Script).Append(';');
            }

            return body.Append(" }");
        }
    }

    private static RecordField Field(PropertyInfo property, NullabilityInfoContext nullability)
    {
        var nullable = Nullable.GetUnderlyingType(property.PropertyType) is not null
            || (!property.PropertyType.IsValueType && nullability.Create(property).ReadState == NullabilityState.Nullable);
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var (script, record) = Script(type);

        return new()
        {
            Name = JsonNamingPolicy.CamelCase.ConvertName(property.Name),
            Script = script,
            Optional = nullable,
            Record = record,
            Description = property.GetCustomAttribute<DescriptionAttribute>()?.Description
        };
    }

    private static (string Script, Type? Record) Script(Type type)
    {
        if (type == typeof(string) || type == typeof(DateTimeOffset)) return ("string", null);
        if (type == typeof(bool)) return ("boolean", null);
        if (type == typeof(int) || type == typeof(long) || type == typeof(decimal) || type == typeof(double))
            return ("number", null);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            var (element, record) = Script(type.GetGenericArguments()[0]);
            return ((element.Contains('|') ? "(" + element + ")" : element) + "[]", record);
        }

        if (type.IsEnum)
            return (string.Join("|", Enum.GetNames(type).Select(x => "\"" + Words.ConvertName(x) + "\"")), null);
        // A record type, which has the compiler's clone method.
        if (type.IsClass && type.GetMethod("<Clone>$") is not null) return (type.Name, type);
        throw new InvalidOperationException($"{type.Name} has no script type.");
    }

    // Enum names as lower-case words: NotIndexed is "not indexed".
    private sealed class WordsPolicy : JsonNamingPolicy
    {
        public override string ConvertName(string name) =>
            string.Concat(name.Select((c, i) => char.IsUpper(c) && i > 0 ? " " + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
    }
}
