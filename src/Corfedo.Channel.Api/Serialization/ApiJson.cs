using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;

namespace Corfedo.Channel.Api;

public static class ApiJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false,
        MaxDepth = 40
    };
}

internal static class ApiNumbers
{
    public static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "The request contains an invalid value.");
    public static long Int64(string value) => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result)
        && Format(result) == value ? result : throw Invalid();
    public static ulong UInt64(string value) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
        && Format(result) == value ? result : throw Invalid();
    public static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
    public static string Format(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}
