using System.Text;
using System.Text.Json.Nodes;

namespace Corfedo.Intelligence.Tests.Advisories;

/// <summary>Recorded OSV records (see Osv/ATTRIBUTION.md) and synthetic records for edge cases.</summary>
internal static class OsvFixtures
{
    public static byte[] Recorded(string id)
    {
        using var stream = typeof(OsvFixtures).Assembly.GetManifestResourceStream($"Osv/{id}.json")
            ?? throw new InvalidOperationException($"Missing OSV fixture {id}.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>A synthetic record with one npm package unless <paramref name="affected"/> replaces it.</summary>
    public static JsonObject Record(string id, string modified, string[]? aliases = null, string? withdrawn = null, JsonArray? severity = null,
        JsonObject? databaseSpecific = null, JsonArray? affected = null, string ecosystem = "npm", string? package = null)
    {
        var record = new JsonObject
        {
            ["schema_version"] = "1.7.3", ["id"] = id, ["modified"] = modified, ["published"] = "2026-01-01T00:00:00Z",
            ["summary"] = $"Summary of {id}", ["details"] = $"Details of {id}",
            ["affected"] = affected ?? new JsonArray(new JsonObject
            {
                ["package"] = new JsonObject { ["ecosystem"] = ecosystem, ["name"] = package ?? "pkg-" + id.ToLowerInvariant() },
                ["ranges"] = new JsonArray(new JsonObject
                {
                    ["type"] = "SEMVER", ["events"] = new JsonArray(new JsonObject { ["introduced"] = "0" }, new JsonObject { ["fixed"] = "1.0.1" })
                })
            }),
            ["references"] = new JsonArray(new JsonObject { ["type"] = "ADVISORY", ["url"] = $"https://example.test/{id}" })
        };
        if (aliases is not null) record["aliases"] = new JsonArray([.. aliases.Select(x => (JsonNode)x)]);
        if (withdrawn is not null) record["withdrawn"] = withdrawn;
        if (severity is not null) record["severity"] = severity;
        if (databaseSpecific is not null) record["database_specific"] = databaseSpecific;
        return record;
    }

    public static JsonArray Cvss(params string[] vectors) =>
        new([.. vectors.Select(x => (JsonNode)new JsonObject { ["type"] = x.StartsWith("CVSS:4", StringComparison.Ordinal) ? "CVSS_V4" : "CVSS_V3", ["score"] = x })]);

    public static byte[] Bytes(JsonObject record) => Encoding.UTF8.GetBytes(record.ToJsonString());
}
