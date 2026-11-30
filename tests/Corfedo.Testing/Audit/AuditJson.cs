using System.Text.Json.Nodes;

namespace Corfedo.Testing.Audit;

/// <summary>Audit detail JSON with object keys sorted, so a detail read back from <c>jsonb</c> compares equal to the written form.</summary>
public static class AuditJson
{
    public static string? Canonical(string? json) => json is null ? null : Sort(JsonNode.Parse(json))?.ToJsonString();

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject value => new JsonObject(value.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => KeyValuePair.Create(x.Key, Sort(x.Value)))),
        JsonArray value => new JsonArray([.. value.Select(Sort)]),
        _ => node?.DeepClone()
    };
}
