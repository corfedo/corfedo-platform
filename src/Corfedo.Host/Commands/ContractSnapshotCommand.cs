using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace Corfedo.Host.Commands;

/// <summary>
/// Writes the contract snapshot that the compatibility check compares between releases: the wire schema of exposed operations,
/// failure codes, change feed kinds, event types by name, JSON documents the database stores, the mapped database schema, the database
/// grant sets and worker job definitions with their arguments. Each section lists the members a reader of the other release sees,
/// with their types and whether they are required.
/// </summary>
internal static class ContractSnapshotCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    // Serializers of the JSON columns written through EF value conversions, by the converted CLR type.
    private static readonly Dictionary<Type, JsonTypeInfo> StrictDocuments = new()
    {
        [typeof(AgentEventPayload)] = AgentEventPayloads.TypeInfo, [typeof(AiProviderSettings)] = AiProviderSettings.TypeInfo
    };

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

        text.Append("[change-kinds]\n");
        foreach (var kind in Enum.GetValues<ChangeKind>())
            text.Append(kind).Append('=').Append((short)kind).Append('\n');

        text.Append("[messages]\n");
        foreach (var (name, type) in assemblies.SelectMany(a => a.GetTypes())
                     .Select(t => (Name: t.GetCustomAttribute<MessageAttribute>()?.Name, Type: t)).Where(x => x.Name is not null)
                     .OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            text.Append("message ").Append(name).Append(' ').Append(Name(type)).Append('\n');
            Members(text, Json.GetTypeInfo(type), nested);
        }

        Nested(text, nested, Json);

        text.Append("[documents]\n");
        nested.Clear();
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create("Host=localhost"), new() { Kind = DatabaseAccessKind.System });
        var entities = db.Model.GetEntityTypes().OrderBy(e => e.GetSchema() + "." + e.GetTableName(), StringComparer.Ordinal).ToList();
        foreach (var entity in entities)
            foreach (var property in entity.GetComplexProperties().Where(p => p.ComplexType.IsMappedToJson()).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                text.Append("document ").Append(entity.GetSchema()).Append('.').Append(entity.GetTableName()).Append('.')
                    .Append(property.ComplexType.GetContainerColumnName()).Append(' ').Append(Name(property.ClrType)).Append('\n');
                Document(text, property.ComplexType, "  ", nested);
            }
        Nested(text, nested, Json);

        // JSON columns written through EF value conversions, whose serializers reject unknown members. Members follow each serializer's own
        // options. A platform type is listed once, after the first document that reaches it; documents whose serializers write it
        // differently fail the snapshot, since one block cannot describe both.
        text.Append("[strict-documents]\n");
        var written = new Dictionary<Type, (string Block, string Document)>();
        foreach (var entity in entities)
            foreach (var property in Converted(entity).Where(p => Platform(p.ClrType)).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (!StrictDocuments.TryGetValue(property.ClrType, out var info))
                    throw new InvalidOperationException($"{entity.DisplayName()}.{property.Name} stores {Name(property.ClrType)} through a value conversion, "
                        + "and the contract snapshot does not know its serializer.");
                var document = $"{entity.GetSchema()}.{entity.GetTableName()}.{property.GetColumnName()}";
                text.Append("document ").Append(document).Append(' ').Append(Name(property.ClrType)).Append('\n');
                var reached = new List<Type>();
                Members(text, info, reached);
                for (var index = 0; index < reached.Count; index++)
                {
                    var block = Block(reached[index], info.Options, reached);
                    if (written.TryAdd(reached[index], (block, document)))
                        text.Append(block);
                    else if (written[reached[index]].Block != block)
                        throw new InvalidOperationException($"{written[reached[index]].Document} and {document} reach {Name(reached[index])} through serializers "
                            + "that write it differently, and the contract snapshot lists a type once in [strict-documents].");
                }
            }
        cancellationToken.ThrowIfCancellationRequested();

        // The head migration, then the tables and columns of the design-time relational model that migrations build from.
        text.Append("[schema]\nmigration ").Append(db.Database.GetMigrations().Last()).Append('\n');
        var mappings = db.GetService<IRelationalTypeMappingSource>();
        foreach (var table in db.GetService<IDesignTimeModel>().Model.GetRelationalModel().Tables.OrderBy(t => t.Schema + "." + t.Name, StringComparer.Ordinal))
        {
            text.Append("table ").Append(table.Schema).Append('.').Append(table.Name).Append('\n');
            foreach (var column in table.Columns.OrderBy(c => c.Name, StringComparer.Ordinal))
                text.Append("  column ").Append(column.Name).Append(' ').Append(column.StoreType).Append(column.IsNullable ? "" : " required")
                    .Append(Default(column, mappings) is { } sql ? " default " + sql : "").Append('\n');
        }

        // Each grant set's template for the role runtime_role, one statement per line without comments. Templates have full-line comments
        // only: lines are joined into statements, so a comment after a statement would hide the statements that follow it.
        text.Append("[grants]\n");
        foreach (var set in Enum.GetValues<GrantSet>())
        {
            text.Append("set ").Append(set).Append('\n');
            var lines = DatabaseGrants.Sql(set, "runtime_role").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal)).ToList();
            if (lines.FirstOrDefault(l => l.Contains("--", StringComparison.Ordinal)) is { } commented)
                throw new InvalidOperationException($"The {set} grant template has a comment after a statement, which the contract snapshot does not render: {commented}");
            foreach (var statement in string.Join(' ', lines).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                text.Append("  ").Append(statement).Append(";\n");
        }

        text.Append("[jobs]\n");
        nested.Clear();
        // Corfedo Work job definitions: key, policy revision, policy digest as hexadecimal, argument type and the subject kind when the
        // definition has one; arguments use the host's JSON options.
        foreach (var definition in assemblies.SelectMany(a => a.GetTypes()).SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                     .Where(f => typeof(JobDefinition).IsAssignableFrom(f.FieldType) && f.DeclaringType?.Assembly != typeof(JobDefinition).Assembly)
                     .Select(f => (JobDefinition)f.GetValue(null)!).OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            var args = ArgsType(definition.GetType());
            text.Append("job ").Append(definition.Key).Append(' ').Append(definition.Revision).Append(' ').Append(Convert.ToHexStringLower(definition.Digest))
                .Append(' ').Append(Name(args)).Append(definition.Subject is { } subject ? " subject " + subject : "").Append('\n');
            Members(text, Json.GetTypeInfo(args), nested);
        }

        Nested(text, nested, Json);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, text.ToString(), cancellationToken);
    }

    // The database default of a column, by kind: a computed column as GENERATED ALWAYS AS (<sql>) STORED, or VIRTUAL when it is not
    // stored; default value SQL verbatim; a default value as the SQL literal migrations generate for it; an identity column as
    // GENERATED ALWAYS AS IDENTITY or GENERATED BY DEFAULT AS IDENTITY. A sequence default is default value SQL (nextval). A JSON
    // container column maps no property and has no default.
    private static string? Default(IColumn column, IRelationalTypeMappingSource mappings) =>
        column.ComputedColumnSql is { } computed ? $"GENERATED ALWAYS AS ({computed}) {(column.IsStored == true ? "STORED" : "VIRTUAL")}"
        : column.DefaultValueSql is { } sql ? sql
        : column.TryGetDefaultValue(out var value)
            ? ((value is null ? null : mappings.FindMapping(value.GetType(), column.StoreType)) ?? mappings.GetMappingForValue(value)).GenerateSqlLiteral(value)
        : column.PropertyMappings.FirstOrDefault()?.Property.GetValueGenerationStrategy(StoreObjectIdentifier.Table(column.Table.Name, column.Table.Schema)) switch
        {
            NpgsqlValueGenerationStrategy.IdentityAlwaysColumn => "GENERATED ALWAYS AS IDENTITY",
            NpgsqlValueGenerationStrategy.IdentityByDefaultColumn => "GENERATED BY DEFAULT AS IDENTITY",
            NpgsqlValueGenerationStrategy.SerialColumn => throw new InvalidOperationException(
                $"{column.Table.SchemaQualifiedName}.{column.Name} is a serial column, which the contract snapshot does not render."),
            _ => null
        };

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

    // JSON members as System.Text.Json reads them (ignored members have no accessors), then the discriminator property name and the
    // derived types of a polymorphic type by discriminator. Platform types they reach are listed once per section: after the section's
    // entries, or after the first strict document that reaches them.
    private static void Members(StringBuilder text, JsonTypeInfo type, List<Type> nested)
    {
        foreach (var property in type.Properties.Where(p => p.Get is not null || p.Set is not null).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var info = property.AttributeProvider is PropertyInfo member ? new NullabilityInfoContext().Create(member) : null;
            text.Append("  property ").Append(property.Name).Append(' ').Append(Name(property.PropertyType, info))
                .Append(property.IsRequired ? " required" : "").Append('\n');
            Reach(property.PropertyType, nested);
        }

        if (type.PolymorphismOptions is { } polymorphism)
            text.Append("  discriminator ").Append(polymorphism.TypeDiscriminatorPropertyName).Append('\n');
        foreach (var derived in (type.PolymorphismOptions?.DerivedTypes ?? []).OrderBy(d => d.TypeDiscriminator?.ToString(), StringComparer.Ordinal))
        {
            text.Append("  union ").Append(derived.TypeDiscriminator).Append(' ').Append(Name(derived.DerivedType)).Append('\n');
            Reach(derived.DerivedType, nested);
        }
    }

    private static void Nested(StringBuilder text, List<Type> nested, JsonSerializerOptions options)
    {
        for (var index = 0; index < nested.Count; index++)
            text.Append(Block(nested[index], options, nested));
    }

    // The enum or type block of a reached platform type under the serializer options; platform types its members reach are added to nested.
    private static string Block(Type type, JsonSerializerOptions options, List<Type> nested)
    {
        var text = new StringBuilder();
        if (type.IsEnum)
        {
            text.Append("enum ").Append(Name(type)).Append(' ').Append(Name(Enum.GetUnderlyingType(type))).Append('\n');
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                text.Append("  ").Append(field.Name).Append('=').Append(JsonSerializer.Serialize(field.GetValue(null), type, options)).Append('\n');
            return text.ToString();
        }

        text.Append("type ").Append(Name(type)).Append('\n');
        Members(text, options.GetTypeInfo(type), nested);
        return text.ToString();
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

    // Properties stored through a value conversion, on the type and on its complex types.
    private static IEnumerable<IProperty> Converted(ITypeBase type) =>
        type.GetProperties().Where(p => p.GetTypeMapping().Converter is not null).Concat(type.GetComplexProperties().SelectMany(p => Converted(p.ComplexType)));

    // Whether the type is, or contains as nullable underlying type, array element or generic argument, a platform type other than an enum.
    private static bool Platform(Type type) => Nullable.GetUnderlyingType(type) is { } underlying ? Platform(underlying)
        : type.IsArray ? Platform(type.GetElementType()!)
        : type.IsGenericType && type.GetGenericArguments().Any(Platform)
          || !type.IsEnum && type.Assembly.GetName().Name?.StartsWith("Corfedo.", StringComparison.Ordinal) == true;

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
