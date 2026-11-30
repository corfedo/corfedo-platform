using System.Text.Json.Nodes;
using Corfedo.Features.Access.Scim.Groups;
using static Corfedo.Features.Access.Scim.Endpoint.ScimJson;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// The JSON of the Groups resource (RFC 7643 §4.2): group bodies, PATCH operations and list filters in, group resources out. Attribute names
/// are case-insensitive and may carry the core Group schema URN. Members are referenced by the <c>value</c> of each entry, a directory user's
/// <c>id</c>; <c>display</c> and <c>$ref</c> are ignored. Other attributes are accepted and not stored.
/// </summary>
internal static class ScimGroupJson
{
    private const string CorePrefix = ScimDiscovery.GroupSchema + ":";

    /// <summary>The stored attributes of a <c>POST</c> or <c>PUT</c> body; members are null when the body has none.</summary>
    public static ScimGroupValues Values(JsonNode? body)
    {
        if (body is not JsonObject group) throw Syntax("The body is not a Group resource.");
        var values = new ScimGroupValues { DisplayName = "" };
        foreach (var (key, value) in group)
            values = Attribute(key) switch
            {
                ScimGroupAttribute.DisplayName => values with { DisplayName = Text(value, key) ?? "" },
                ScimGroupAttribute.ExternalId => values with { ExternalId = Text(value, key) },
                ScimGroupAttribute.Members => values with { Members = Members(value) },
                _ => values
            };
        return values;
    }

    /// <summary>The operations of a PATCH body, in order; an operation without a path becomes one operation per stored attribute it sets.</summary>
    public static IReadOnlyList<ScimGroupPatch> Patch(JsonNode? body)
    {
        var result = new List<ScimGroupPatch>();
        foreach (var (op, name, path, value) in PatchOperations(body))
        {
            if (path is not null)
            {
                if (Operation(op, path, value) is { } parsed) result.Add(parsed);
                continue;
            }
            if (value is not JsonObject attributes) throw new ScimSyntaxException("invalidValue", $"The {name} operation without a path needs an object value.");
            foreach (var (key, attribute) in attributes)
                if (Operation(op, key, attribute) is { } parsed) result.Add(parsed);
        }
        return result;
    }

    /// <summary>The <c>eq</c> comparisons of a list filter joined by <c>and</c>, on <c>id</c>, <c>displayName</c> or <c>externalId</c>.</summary>
    public static IReadOnlyList<ScimGroupCondition> Filter(string? filter) =>
        [.. Conditions<ScimGroupFilterAttribute>(filter, "Filters compare id, displayName or externalId with eq, joined by and.",
            attribute => Stripped(attribute).ToLowerInvariant() switch
            {
                "id" => ScimGroupFilterAttribute.Id, "displayname" => ScimGroupFilterAttribute.DisplayName, "externalid" => ScimGroupFilterAttribute.ExternalId,
                _ => null
            }).Select(x => new ScimGroupCondition { Attribute = x.Attribute, Value = x.Value })];

    /// <summary>Whether <c>excludedAttributes</c> names <c>members</c>.</summary>
    public static bool ExcludesMembers(string? excluded) => excluded is not null
        && excluded.Split(',', StringSplitOptions.TrimEntries).Any(x => Attribute(x) == ScimGroupAttribute.Members);

    public static JsonObject Resource(ScimGroupResource group, Uri directory, bool members = true)
    {
        var document = new JsonObject
        {
            ["schemas"] = new JsonArray(ScimDiscovery.GroupSchema), ["id"] = group.GroupId.ToString("D"), ["displayName"] = group.DisplayName
        };
        if (group.ExternalId is not null) document["externalId"] = group.ExternalId;
        if (members)
            document["members"] = new JsonArray([.. group.Members.Select(x => (JsonNode)new JsonObject
            {
                ["value"] = x.ToString("D"), ["$ref"] = ScimUserJson.Location(directory, x).AbsoluteUri
            })]);
        document["meta"] = new JsonObject { ["resourceType"] = "Group", ["location"] = Location(directory, group.GroupId).AbsoluteUri };
        return document;
    }

    public static JsonObject List(ScimGroupPage page, Uri directory, bool members) => new()
    {
        ["schemas"] = new JsonArray(ScimDiscovery.ListSchema), ["totalResults"] = page.Total, ["itemsPerPage"] = page.Groups.Count,
        ["startIndex"] = page.StartIndex, ["Resources"] = new JsonArray([.. page.Groups.Select(x => (JsonNode)Resource(x, directory, members))])
    };

    public static Uri Location(Uri directory, Guid groupId) => new(directory, "Groups/" + groupId.ToString("D"));

    private static ScimGroupPatch? Operation(ScimPatchOp op, string path, JsonNode? value)
    {
        var match = PathSyntax().Match(path.Trim());
        if (!match.Success) throw new ScimSyntaxException("invalidPath", $"The path {path} is not an attribute path.");
        // Other attributes are not stored.
        if (Attribute(match.Groups["attribute"].Value) is not { } attribute) return null;
        if (match.Groups["filter"].Success)
        {
            // members[value eq "…"], which Okta sends to remove one member.
            if (attribute != ScimGroupAttribute.Members || op != ScimPatchOp.Remove || match.Groups["sub"].Success)
                throw new ScimSyntaxException("invalidPath", "A value filter is supported only to remove members, as members[value eq \"id\"].");
            var comparison = Comparison().Match(match.Groups["filter"].Value.Trim());
            if (!comparison.Success || !string.Equals(comparison.Groups["attribute"].Value, "value", StringComparison.OrdinalIgnoreCase))
                throw new ScimSyntaxException("invalidFilter", "A members filter compares value with eq.");
            return new() { Op = op, Attribute = attribute, Members = [Member(FilterValue(comparison.Groups["value"].Value))] };
        }
        return attribute switch
        {
            ScimGroupAttribute.Members => new() { Op = op, Attribute = attribute, Members = op == ScimPatchOp.Remove && value is null ? null : Members(value) },
            _ when op == ScimPatchOp.Remove => new() { Op = op, Attribute = attribute },
            _ => new() { Op = op, Attribute = attribute, Text = Text(value, path) }
        };
    }

    private static ScimGroupAttribute? Attribute(string name) => Stripped(name).ToLowerInvariant() switch
    {
        "displayname" => ScimGroupAttribute.DisplayName, "externalid" => ScimGroupAttribute.ExternalId, "members" => ScimGroupAttribute.Members, _ => null
    };

    // The core Group schema URN may prefix an attribute; another URN names an extension, which is not stored.
    private static string Stripped(string name) => name.StartsWith(CorePrefix, StringComparison.OrdinalIgnoreCase) ? name[CorePrefix.Length..]
        : name.StartsWith("urn:", StringComparison.OrdinalIgnoreCase) ? "" : name;

    private static IReadOnlyList<Guid> Members(JsonNode? value) => value switch
    {
        null => [],
        JsonArray members => [.. members.Select(x => x is JsonObject member ? Member(Text(Property(member, "value"), "members.value"))
            : throw new ScimSyntaxException("invalidValue", "A member is an object with a value."))],
        // A single member object, as some clients send with add.
        JsonObject member => [Member(Text(Property(member, "value"), "members.value"))],
        _ => throw new ScimSyntaxException("invalidValue", "members is an array.")
    };

    private static Guid Member(string? value) => Guid.TryParse(value, out var id) ? id
        : throw new ScimSyntaxException("invalidValue", "A member's value is the id of a user of this directory.");
}
