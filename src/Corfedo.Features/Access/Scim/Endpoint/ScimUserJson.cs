using System.Text.Json.Nodes;
using Corfedo.Features.Access.Scim.Users;
using static Corfedo.Features.Access.Scim.Endpoint.ScimJson;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// The JSON of the Users resource (RFC 7643 §4.1, RFC 7644 §3.4.2.2 and §3.5.2): user bodies, PATCH operations and list filters in, user
/// resources out. Attribute names are case-insensitive and may carry the core User schema URN. Attributes Corfedo does not store, the
/// enterprise extension included, are accepted and ignored. <c>active</c> accepts the boolean strings Entra ID sends.
/// </summary>
internal static class ScimUserJson
{
    private const string CorePrefix = ScimDiscovery.UserSchema + ":";

    /// <summary>The stored attributes of a <c>POST</c> or <c>PUT</c> body.</summary>
    public static ScimUserValues Values(JsonNode? body)
    {
        if (body is not JsonObject user) throw Syntax("The body is not a User resource.");
        var values = new ScimUserValues { UserName = "" };
        foreach (var (key, value) in user)
        {
            if (Attribute(key) is not { } attribute) continue;
            values = attribute switch
            {
                ScimUserAttribute.UserName => values with { UserName = Text(value, key) ?? "" },
                ScimUserAttribute.ExternalId => values with { ExternalId = Text(value, key) },
                ScimUserAttribute.Active => values with { Active = value is null ? null : Flag(value, key) },
                ScimUserAttribute.DisplayName => values with { DisplayName = Text(value, key) },
                ScimUserAttribute.Name when Name(value) is var name => values with { GivenName = name.Given, FamilyName = name.Family, Formatted = name.Formatted },
                ScimUserAttribute.Emails => values with { Emails = Emails(value) },
                _ => values
            };
        }
        return values;
    }

    /// <summary>The operations of a PATCH body, in order; an operation without a path becomes one operation per stored attribute it sets.</summary>
    public static IReadOnlyList<ScimUserPatch> Patch(JsonNode? body)
    {
        var result = new List<ScimUserPatch>();
        foreach (var (op, name, path, value) in PatchOperations(body))
        {
            if (path is not null)
            {
                if (Operation(op, path, value) is { } parsed) result.Add(parsed);
            }
            else
            {
                if (value is not JsonObject attributes) throw new ScimSyntaxException("invalidValue", $"The {name} operation without a path needs an object value.");
                foreach (var (key, attribute) in attributes)
                    if (Operation(op, key, attribute) is { } parsed) result.Add(parsed);
            }
        }
        return result;
    }

    /// <summary>The <c>eq</c> comparisons of a list filter joined by <c>and</c>, on <c>id</c>, <c>userName</c> or <c>externalId</c>.</summary>
    public static IReadOnlyList<ScimUserCondition> Filter(string? filter) =>
        [.. Conditions<ScimUserFilterAttribute>(filter, "Filters compare id, userName or externalId with eq, joined by and.",
            attribute => Stripped(attribute).ToLowerInvariant() switch
            {
                "id" => ScimUserFilterAttribute.Id, "username" => ScimUserFilterAttribute.UserName, "externalid" => ScimUserFilterAttribute.ExternalId,
                _ => null
            }).Select(x => new ScimUserCondition { Attribute = x.Attribute, Value = x.Value })];

    public static JsonObject Resource(ScimUserResource user, Uri directory)
    {
        var values = user.Values;
        var document = new JsonObject
        {
            ["schemas"] = new JsonArray(ScimDiscovery.UserSchema), ["id"] = user.UserId.ToString("D"), ["userName"] = values.UserName,
            ["active"] = values.Active ?? true
        };
        if (values.ExternalId is not null) document["externalId"] = values.ExternalId;
        if (values.DisplayName is not null) document["displayName"] = values.DisplayName;
        if (values is { GivenName: not null } or { FamilyName: not null } or { Formatted: not null })
        {
            var name = new JsonObject();
            if (values.GivenName is not null) name["givenName"] = values.GivenName;
            if (values.FamilyName is not null) name["familyName"] = values.FamilyName;
            if (values.Formatted is not null) name["formatted"] = values.Formatted;
            document["name"] = name;
        }
        if (values.Emails.Count > 0)
            document["emails"] = new JsonArray([.. values.Emails.Select(x =>
            {
                var email = new JsonObject { ["value"] = x.Value, ["primary"] = x.Primary };
                if (x.Type is not null) email["type"] = x.Type;
                return (JsonNode)email;
            })]);
        document["meta"] = new JsonObject
        {
            ["resourceType"] = "User", ["created"] = Timestamp(user.CreatedAt), ["lastModified"] = Timestamp(user.UpdatedAt),
            ["location"] = Location(directory, user.UserId).AbsoluteUri
        };
        return document;
    }

    public static JsonObject List(ScimUserPage page, Uri directory) => new()
    {
        ["schemas"] = new JsonArray(ScimDiscovery.ListSchema), ["totalResults"] = page.Total, ["itemsPerPage"] = page.Users.Count,
        ["startIndex"] = page.StartIndex, ["Resources"] = new JsonArray([.. page.Users.Select(x => (JsonNode)Resource(x, directory))])
    };

    public static Uri Location(Uri directory, Guid userId) => new(directory, "Users/" + userId.ToString("D"));

    private static ScimUserPatch? Operation(ScimPatchOp op, string path, JsonNode? value)
    {
        var match = PathSyntax().Match(path.Trim());
        if (!match.Success) throw new ScimSyntaxException("invalidPath", $"The path {path} is not an attribute path.");
        var attributeName = match.Groups["attribute"].Value;
        var sub = match.Groups["sub"].Success ? match.Groups["sub"].Value : null;
        if (!match.Groups["filter"].Success && Stripped(attributeName).StartsWith("emails.", StringComparison.OrdinalIgnoreCase))
            throw new ScimSyntaxException("invalidPath", "An emails sub-attribute needs a value filter, such as emails[type eq \"work\"].value.");
        // Other attributes, and sub-attributes of attributes other than name, are not stored.
        if (Attribute(attributeName) is not { } attribute) return null;
        if (match.Groups["filter"].Success)
        {
            if (attribute != ScimUserAttribute.Emails) throw new ScimSyntaxException("invalidPath", $"Only emails take a value filter, not {attributeName}.");
            var field = sub is null ? ScimEmailField.Whole : EmailField(sub) ?? throw new ScimSyntaxException("invalidPath", $"Emails have no {sub}.");
            var filter = EmailFilter(match.Groups["filter"].Value);
            return field switch
            {
                _ when op == ScimPatchOp.Remove => new() { Op = op, Attribute = attribute, Filter = filter, Field = field },
                ScimEmailField.Primary => new() { Op = op, Attribute = attribute, Filter = filter, Field = field, Flag = Flag(value, path) },
                ScimEmailField.Whole => new() { Op = op, Attribute = attribute, Filter = filter, Field = field, Emails = [Email(value)] },
                _ => new() { Op = op, Attribute = attribute, Filter = filter, Field = field, Text = Text(value, path) }
            };
        }
        if (op == ScimPatchOp.Remove) return new() { Op = op, Attribute = attribute };
        return attribute switch
        {
            ScimUserAttribute.Active => new() { Op = op, Attribute = attribute, Flag = Flag(value, path) },
            ScimUserAttribute.Name when Name(value) is var name =>
                new() { Op = op, Attribute = attribute, GivenName = name.Given, FamilyName = name.Family, Formatted = name.Formatted },
            ScimUserAttribute.Emails => new() { Op = op, Attribute = attribute, Emails = value is JsonArray ? Emails(value) : [Email(value)] },
            _ => new() { Op = op, Attribute = attribute, Text = Text(value, path) }
        };
    }

    private static ScimUserAttribute? Attribute(string name) => Stripped(name).ToLowerInvariant() switch
    {
        "username" => ScimUserAttribute.UserName, "externalid" => ScimUserAttribute.ExternalId, "active" => ScimUserAttribute.Active,
        "displayname" => ScimUserAttribute.DisplayName, "name" => ScimUserAttribute.Name, "emails" => ScimUserAttribute.Emails,
        "name.givenname" => ScimUserAttribute.GivenName, "name.familyname" => ScimUserAttribute.FamilyName, "name.formatted" => ScimUserAttribute.Formatted,
        _ => null
    };

    // The core User schema URN may prefix an attribute; another URN names an extension, which is not stored.
    private static string Stripped(string name) => name.StartsWith(CorePrefix, StringComparison.OrdinalIgnoreCase) ? name[CorePrefix.Length..]
        : name.StartsWith("urn:", StringComparison.OrdinalIgnoreCase) ? "" : name;

    private static ScimEmailField? EmailField(string name) => name.ToLowerInvariant() switch
    {
        "value" => ScimEmailField.Value, "type" => ScimEmailField.Type, "primary" => ScimEmailField.Primary, _ => null
    };

    private static ScimEmailFilter EmailFilter(string filter)
    {
        var match = Comparison().Match(filter.Trim());
        if (!match.Success || EmailField(match.Groups["attribute"].Value) is not { } field)
            throw new ScimSyntaxException("invalidFilter", "An emails filter compares value, type or primary with eq.");
        var literal = match.Groups["value"].Value;
        if (field == ScimEmailField.Primary)
            return bool.TryParse(literal, out var flag) ? new() { Field = field, Flag = flag }
                : throw new ScimSyntaxException("invalidFilter", "primary compares with true or false.");
        return new() { Field = field, Text = ScimJson.Literal(literal) };
    }

    private static (string? Given, string? Family, string? Formatted) Name(JsonNode? value)
    {
        if (value is null) return (null, null, null);
        if (value is not JsonObject name) throw new ScimSyntaxException("invalidValue", "name is an object.");
        return (Text(Property(name, "givenName"), "name.givenName"), Text(Property(name, "familyName"), "name.familyName"),
            Text(Property(name, "formatted"), "name.formatted"));
    }

    private static IReadOnlyList<ScimUserEmail> Emails(JsonNode? value) => value switch
    {
        null => [],
        JsonArray emails => [.. emails.Select(Email)],
        _ => throw new ScimSyntaxException("invalidValue", "emails is an array.")
    };

    private static ScimUserEmail Email(JsonNode? value)
    {
        if (value is not JsonObject email) throw new ScimSyntaxException("invalidValue", "An email is an object.");
        return new()
        {
            Value = Text(Property(email, "value"), "emails.value") ?? "", Type = Text(Property(email, "type"), "emails.type"),
            Primary = Property(email, "primary") is { } primary && Flag(primary, "emails.primary")
        };
    }

    private static bool Flag(JsonNode? value, string attribute) => value switch
    {
        JsonValue flag when flag.TryGetValue<bool>(out var b) => b,
        JsonValue text when text.TryGetValue<string>(out var s) && bool.TryParse(s.Trim(), out var parsed) => parsed,
        _ => throw new ScimSyntaxException("invalidValue", $"{attribute} is a boolean.")
    };
}
