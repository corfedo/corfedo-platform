using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Corfedo.Host.Commands;

/// <summary>
/// Writes the contract snapshot that the compatibility check compares between releases: the wire schema of exposed operations,
/// event types by name, JSON documents the database stores and worker job arguments by version. Each section lists the
/// members a reader of the other release sees, with their types and whether they are required.
/// </summary>
internal static class ContractSnapshotCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    public static async Task WriteAsync(string output, CancellationToken cancellationToken)
    {
        var text = new StringBuilder("[operations]\n").Append(Corfedo.Generated.Operations.Schema);
        var assemblies = PlatformAssemblies();
        var nested = new List<Type>();

        // A receiver does not apply property initializers to absent keys, so a key added with an initializer reads its default.
        text.Append("[initializers]\n");
        var types = assemblies.SelectMany(a => a.GetTypes()).Where(t => !t.IsGenericTypeDefinition).GroupBy(t => Name(t)).ToDictionary(g => g.Key, g => g.First());
        foreach (var line in Corfedo.Generated.Operations.Schema.Split('\n').Where(l => l.StartsWith("type ", StringComparison.Ordinal)))
        {
            if (!types.TryGetValue(line[5..], out var type) || type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes) is null)
                continue;
            var instance = Activator.CreateInstance(type, nonPublic: true)!;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(p => p.GetCustomAttribute<MessagePack.KeyAttribute>() is not null && p.GetIndexParameters().Length == 0)
                         .OrderBy(p => p.GetCustomAttribute<MessagePack.KeyAttribute>()!.IntKey))
            {
                var value = property.GetValue(instance);
                var empty = property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null;
                if (!Equals(value, empty))
                    text.Append("initialized ").Append(line[5..]).Append(' ').Append(property.GetCustomAttribute<MessagePack.KeyAttribute>()!.IntKey).Append('\n');
            }
        }

        text.Append("[failures]\n");
        foreach (var code in Enum.GetValues<FailureCode>())
            text.Append(code).Append('=').Append((int)code).Append('\n');

        text.Append("[messages]\n");
        foreach (var (name, type) in assemblies.SelectMany(a => a.GetTypes())
                     .Select(t => (Name: t.GetCustomAttribute<MessageAttribute>()?.Name, Type: t)).Where(x => x.Name is not null)
                     .OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            text.Append("message ").Append(name).Append(' ').Append(Name(type)).Append('\n');
            Members(text, type, nested);
        }

        Nested(text, nested);

        text.Append("[documents]\n");
        nested.Clear();
        await using (var db = new CorfedoDbContext(ProductDatabaseOptions.Create("Host=localhost"), new() { Kind = DatabaseAccessKind.System }))
            foreach (var entity in db.Model.GetEntityTypes().OrderBy(e => e.GetSchema() + "." + e.GetTableName(), StringComparer.Ordinal))
                foreach (var property in entity.GetComplexProperties().Where(p => p.ComplexType.IsMappedToJson()).OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    text.Append("document ").Append(entity.GetSchema()).Append('.').Append(entity.GetTableName()).Append('.')
                        .Append(property.ComplexType.GetContainerColumnName()).Append(' ').Append(Name(property.ClrType)).Append('\n');
                    Document(text, property.ComplexType, "  ", nested);
                }
        Nested(text, nested);
        cancellationToken.ThrowIfCancellationRequested();

        text.Append("[jobs]\n");
        nested.Clear();
        // Corfedo Work job definitions with their policy revision, argument type and subject kind; arguments use the host's JSON options.
        foreach (var definition in assemblies.SelectMany(a => a.GetTypes()).SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                     .Where(f => typeof(JobDefinition).IsAssignableFrom(f.FieldType) && f.DeclaringType?.Assembly != typeof(JobDefinition).Assembly)
                     .Select(f => (JobDefinition)f.GetValue(null)!).OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            var args = ArgsType(definition.GetType());
            text.Append("job ").Append(definition.Key).Append(' ').Append(definition.Revision).Append(' ').Append(Name(args))
                .Append(definition.Subject is { } subject ? " subject " + subject : "").Append('\n');
            Members(text, args, nested);
        }

        Nested(text, nested);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, text.ToString(), cancellationToken);
    }

    private static Type ArgsType(Type definition)
    {
        for (var type = definition; type is not null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(JobDefinition<>))
                return type.GetGenericArguments()[0];
        throw new InvalidOperationException($"{definition} is not a job definition with arguments.");
    }

    private static Assembly[] PlatformAssemblies()
    {
        var found = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Stack<Assembly>([typeof(ContractSnapshotCommand).Assembly]);
        while (pending.TryPop(out var assembly))
        {
            if (!found.TryAdd(assembly.GetName().Name!, assembly)) continue;
            foreach (var reference in assembly.GetReferencedAssemblies().Where(r => r.Name!.StartsWith("Corfedo.", StringComparison.Ordinal)))
                pending.Push(Assembly.Load(reference));
        }

        return [.. found.Values.OrderBy(a => a.GetName().Name, StringComparer.Ordinal)];
    }

    // JSON members as System.Text.Json reads them; platform types they reach are listed once after the section's entries.
    private static void Members(StringBuilder text, Type type, List<Type> nested)
    {
        foreach (var property in Json.GetTypeInfo(type).Properties.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var info = property.AttributeProvider is PropertyInfo member ? new NullabilityInfoContext().Create(member) : null;
            text.Append("  property ").Append(property.Name).Append(' ').Append(Name(property.PropertyType, info))
                .Append(property.IsRequired ? " required" : "").Append('\n');
            Reach(property.PropertyType, nested);
        }
    }

    private static void Nested(StringBuilder text, List<Type> nested)
    {
        for (var index = 0; index < nested.Count; index++)
        {
            var type = nested[index];
            if (type.IsEnum)
            {
                text.Append("enum ").Append(Name(type)).Append(' ').Append(Name(Enum.GetUnderlyingType(type))).Append('\n');
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                    text.Append("  ").Append(field.Name).Append('=').Append(Convert.ToInt64(field.GetRawConstantValue())).Append('\n');
                continue;
            }

            text.Append("type ").Append(Name(type)).Append('\n');
            Members(text, type, nested);
        }
    }

    private static void Document(StringBuilder text, IComplexType type, string indent, List<Type> nested)
    {
        foreach (var property in type.GetProperties().OrderBy(p => p.GetJsonPropertyName(), StringComparer.Ordinal))
        {
            var info = property.PropertyInfo is { } member ? new NullabilityInfoContext().Create(member) : null;
            text.Append(indent).Append("property ").Append(property.GetJsonPropertyName()).Append(' ').Append(Name(property.ClrType, info))
                .Append(property.IsNullable ? "" : " required").Append('\n');
            Reach(property.ClrType, nested);
        }

        foreach (var complex in type.GetComplexProperties().OrderBy(p => p.ComplexType.GetJsonPropertyName(), StringComparer.Ordinal))
        {
            text.Append(indent).Append("object ").Append(complex.ComplexType.GetJsonPropertyName()).Append(' ').Append(Name(complex.ClrType))
                .Append(complex.IsNullable ? "" : " required").Append('\n');
            Document(text, complex.ComplexType, indent + "  ", nested);
        }
    }

    private static void Reach(Type type, List<Type> nested)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            Reach(underlying, nested);
            return;
        }

        if (type.IsArray)
        {
            Reach(type.GetElementType()!, nested);
            return;
        }

        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments()) Reach(argument, nested);
            return;
        }

        if (type.Assembly.GetName().Name?.StartsWith("Corfedo.", StringComparison.Ordinal) == true && !nested.Contains(type))
            nested.Add(type);
    }

    private static readonly Dictionary<Type, string> Keywords = new()
    {
        [typeof(bool)] = "bool", [typeof(byte)] = "byte", [typeof(short)] = "short", [typeof(int)] = "int", [typeof(long)] = "long",
        [typeof(float)] = "float", [typeof(double)] = "double", [typeof(decimal)] = "decimal", [typeof(string)] = "string", [typeof(object)] = "object"
    };

    private static string Name(Type type, NullabilityInfo? nullability = null)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying) return Name(underlying) + "?";
        var suffix = !type.IsValueType && nullability?.ReadState == NullabilityState.Nullable ? "?" : "";
        if (type.IsArray) return Name(type.GetElementType()!, nullability?.ElementType) + "[]" + suffix;
        if (Keywords.TryGetValue(type, out var keyword)) return keyword + suffix;
        var name = "global::" + (type.IsGenericType ? type.GetGenericTypeDefinition().FullName![..type.GetGenericTypeDefinition().FullName!.IndexOf('`')] : type.FullName)!.Replace('+', '.');
        if (type.IsGenericType)
            name += "<" + string.Join(", ", type.GetGenericArguments().Select((argument, index) =>
                Name(argument, nullability?.GenericTypeArguments.ElementAtOrDefault(index)))) + ">";
        return name + suffix;
    }
}
