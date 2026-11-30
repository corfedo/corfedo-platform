using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using MessagePack;

namespace Corfedo.Runtime.Tests.Execution;

[Trait("Category", "Unit")]
public sealed class WireContractTests
{
    // Every wire contract round-trips through the source-generated resolver; a dynamic MessagePack formatter would emit an assembly.
    [Fact]
    public void Every_contract_round_trips_without_dynamic_formatters()
    {
        var contracts = typeof(InvocationAuthority).Assembly.GetTypes()
            .Where(type => !type.ContainsGenericParameters && (type.IsDefined(typeof(MessagePackObjectAttribute)) || type.IsDefined(typeof(UnionAttribute))))
            .ToArray();
        Assert.True(contracts.Length > 150, $"Found {contracts.Length} contract types.");
        foreach (var type in contracts)
        {
            var bytes = MessagePackSerializer.Serialize(type, Sample(type, 0), WireSerializer.Options, TestContext.Current.CancellationToken);
            var copy = MessagePackSerializer.Deserialize(type, bytes, WireSerializer.Options, TestContext.Current.CancellationToken);
            Assert.True(bytes.AsSpan().SequenceEqual(MessagePackSerializer.Serialize(type, copy, WireSerializer.Options, TestContext.Current.CancellationToken)), type.FullName);
        }
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), assembly => assembly.IsDynamic && assembly.FullName!.StartsWith("MessagePack", StringComparison.Ordinal));
    }

    // Ill-formed strings fail instead of crossing the wire as U+FFFD, in members and list elements alike; surrogate pairs round-trip.
    [Fact]
    public void Strings_are_strict_utf8_in_both_directions()
    {
        var request = (CreateServiceAccountApiKeyRequest)Sample(typeof(CreateServiceAccountApiKeyRequest), 0)!;
        foreach (var invalid in new[] { request with { Label = "\ud800" }, request with { Capabilities = ["x\udc00"] } })
            Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Serialize(invalid, WireSerializer.Options, TestContext.Current.CancellationToken));
        var paired = request with { Label = "\U0001F600" };
        Assert.Equal(paired.Label, MessagePackSerializer.Deserialize<CreateServiceAccountApiKeyRequest>(
            MessagePackSerializer.Serialize(paired, WireSerializer.Options, TestContext.Current.CancellationToken), WireSerializer.Options, TestContext.Current.CancellationToken).Label);
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<string>(new byte[] { 0xa1, 0xff }, WireSerializer.Options, TestContext.Current.CancellationToken));
    }

    // Builds a value with every key member set, one element per collection and the first case of each union.
    private static object? Sample(Type type, int depth)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying) return Sample(underlying, depth);
        if (type == typeof(string)) return "x";
        if (type == typeof(bool)) return true;
        if (type == typeof(Guid)) return new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff");
        if (type == typeof(DateTimeOffset)) return new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);
        if (type == typeof(DateTime)) return new DateTime(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc);
        if (type == typeof(TimeSpan)) return TimeSpan.FromSeconds(1);
        if (type == typeof(byte[])) return new byte[] { 1 };
        if (type == typeof(Uri)) return new Uri("https://example.com/x");
        if (type.IsEnum) return Enum.GetValues(type).GetValue(Enum.GetValues(type).Length - 1);
        if (type.IsPrimitive || type == typeof(decimal)) return Convert.ChangeType(1, type);
        if (depth > 6) return null;
        if (type.IsArray) return OneElement(type.GetElementType()!, depth);
        if (type.IsGenericType && type.GetGenericArguments() is { Length: 2 } pair && typeof(IDictionary).IsAssignableFrom(typeof(Dictionary<,>).MakeGenericType(pair))
            && type.IsAssignableFrom(typeof(Dictionary<,>).MakeGenericType(pair)))
        {
            var dictionary = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(pair))!;
            dictionary.Add(Sample(pair[0], depth + 1)!, Sample(pair[1], depth + 1));
            return dictionary;
        }
        if (type.IsGenericType && type.GetGenericArguments() is [var element] && typeof(IEnumerable).IsAssignableFrom(type))
        {
            var array = OneElement(element, depth);
            if (type.IsAssignableFrom(array.GetType())) return array;
            if (type.IsAssignableFrom(typeof(List<>).MakeGenericType(element))) return Activator.CreateInstance(typeof(List<>).MakeGenericType(element), array);
        }
        if (type.GetCustomAttributes<UnionAttribute>().FirstOrDefault() is { } union) return Sample(union.SubType, depth);
        if (!type.IsDefined(typeof(MessagePackObjectAttribute))) throw new NotSupportedException($"No sample for {type}.");
        var value = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(property => property.IsDefined(typeof(KeyAttribute))))
            property.SetValue(value, Sample(property.PropertyType, depth + 1));
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(field => field.IsDefined(typeof(KeyAttribute))))
            field.SetValue(value, Sample(field.FieldType, depth + 1));
        return value;
    }

    private static Array OneElement(Type element, int depth)
    {
        var array = Array.CreateInstance(element, 1);
        array.SetValue(Sample(element, depth + 1), 0);
        return array;
    }
}
