using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// A request the endpoint cannot parse: <c>400</c> with its <c>scimType</c> (<c>invalidSyntax</c>, <c>invalidFilter</c>, <c>invalidPath</c>,
/// <c>invalidValue</c>, <c>noTarget</c>), or another status such as <c>413</c> for a body that is too large.
/// </summary>
internal sealed class ScimSyntaxException(string? scimType, string detail, int status = 400) : Exception(detail)
{
    public string? ScimType { get; } = scimType;
    public int Status { get; } = status;
}

/// <summary>The JSON shared by the SCIM resources: PatchOp bodies, list filters, string values and timestamps.</summary>
internal static partial class ScimJson
{
    private const string PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";

    /// <summary>
    /// The operations of a PatchOp body, in order: the operation, its name as sent, its path (null without one) and its value. An operation with
    /// a path other than remove needs a value; a remove needs a path.
    /// </summary>
    internal static List<(ScimPatchOp Op, string Name, string? Path, JsonNode? Value)> PatchOperations(JsonNode? body)
    {
        if (body is not JsonObject patch || Property(patch, "schemas") is not JsonArray schemas
            || !schemas.Any(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s == PatchSchema))
            throw Syntax("The body is not a PatchOp request.");
        if (Property(patch, "Operations") is not JsonArray operations || operations.Count == 0) throw Syntax("A PatchOp request needs operations.");
        var result = new List<(ScimPatchOp, string, string?, JsonNode?)>();
        foreach (var node in operations)
        {
            if (node is not JsonObject operation || Text(Property(operation, "op"), "op") is not { } name) throw Syntax("Each operation needs an op.");
            var op = name.ToLowerInvariant() switch
            {
                "add" => ScimPatchOp.Add, "replace" => ScimPatchOp.Replace, "remove" => ScimPatchOp.Remove,
                _ => throw Syntax($"The operation {name} is not add, replace or remove.")
            };
            var value = Property(operation, "value");
            var path = Text(Property(operation, "path"), "path") is { Length: > 0 } given ? given : null;
            if (path is not null && op != ScimPatchOp.Remove && value is null) throw new ScimSyntaxException("invalidValue", $"The {name} operation needs a value.");
            if (path is null && op == ScimPatchOp.Remove) throw new ScimSyntaxException("noTarget", "A remove operation needs a path.");
            result.Add((op, name, path, value));
        }
        return result;
    }

    /// <summary>
    /// The <c>eq</c> comparisons of a list filter joined by <c>and</c>, each on an attribute <paramref name="attribute"/> maps; anything else is
    /// <c>invalidFilter</c> with <paramref name="supported"/> as its detail.
    /// </summary>
    internal static List<(T Attribute, string Value)> Conditions<T>(string? filter, string supported, Func<string, T?> attribute) where T : struct
    {
        if (string.IsNullOrWhiteSpace(filter)) return [];
        var match = Conjunction().Match(filter);
        if (!match.Success) throw new ScimSyntaxException("invalidFilter", supported);
        var conditions = new List<(T, string)>();
        for (var index = 0; index < match.Groups["attribute"].Captures.Count; index++)
        {
            var name = attribute(match.Groups["attribute"].Captures[index].Value) ?? throw new ScimSyntaxException("invalidFilter", supported);
            conditions.Add((name, FilterValue(match.Groups["value"].Captures[index].Value)));
        }
        return conditions;
    }

    /// <summary>A quoted filter value, which may not contain control characters.</summary>
    /// <summary>
    /// Parses a request body. A repeated property is a syntax error, and so is a string escape that is not valid UTF-16 (a lone surrogate),
    /// which JSON's grammar allows but no stored text can hold.
    /// </summary>
    internal static JsonNode? Parse(byte[] body)
    {
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using (var document = JsonDocument.Parse(body, options)) RequireText(document.RootElement);
            return JsonNode.Parse(body, documentOptions: options);
        }
        catch (JsonException)
        {
            throw new ScimSyntaxException("invalidSyntax", "The request body is not JSON or repeats a property.");
        }
        catch (InvalidOperationException)
        {
            throw new ScimSyntaxException("invalidSyntax", "The request body has a string that is not valid text.");
        }
    }

    private static void RequireText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String: _ = element.GetString(); break;
            case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) RequireText(item); break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    RequireText(property.Value);
                }
                break;
        }
    }

    /// <summary>A filter's quoted string literal; one that is not JSON or not valid text is <c>invalidFilter</c>.</summary>
    internal static string? Literal(string literal)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(literal);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new ScimSyntaxException("invalidFilter", "A filter value is a quoted string.");
        }
    }

    internal static string FilterValue(string literal)
    {
        var value = Literal(literal) ?? throw new ScimSyntaxException("invalidFilter", "A filter value is a quoted string.");
        if (ScimValues.HasControl(value)) throw new ScimSyntaxException("invalidFilter", "A filter value cannot contain control characters.");
        return value;
    }

    internal static string? Text(JsonNode? value, string attribute) => value switch
    {
        null => null,
        JsonValue text when text.TryGetValue<string>(out var s) => s,
        _ => throw new ScimSyntaxException("invalidValue", $"{attribute} is a string.")
    };

    // Attribute names are case-insensitive (RFC 7643 §2.1).
    internal static JsonNode? Property(JsonObject node, string name) =>
        node.FirstOrDefault(x => string.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    internal static string Timestamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal static ScimSyntaxException Syntax(string detail) => new("invalidSyntax", detail);

    [GeneratedRegex(@"^\s*(?<attribute>[A-Za-z][\w:.]*)\s+eq\s+(?<value>""(?:[^""\\]|\\.)*"")(?:\s+and\s+(?<attribute>[A-Za-z][\w:.]*)\s+eq\s+(?<value>""(?:[^""\\]|\\.)*""))*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Conjunction();

    [GeneratedRegex(@"^(?<attribute>[A-Za-z][\w:.]*)\s+eq\s+(?<value>""(?:[^""\\]|\\.)*""|true|false)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex Comparison();

    // attribute, attribute.sub, attribute[filter] or attribute[filter].sub; the attribute may carry a schema URN, whose parts contain dots.
    [GeneratedRegex(@"^(?<attribute>(?:urn:[^\[\]]*:)?[A-Za-z][\w]*(?:\.[A-Za-z]\w*)?)(?:\[(?<filter>[^\[\]]+)\](?:\.(?<sub>[A-Za-z]\w*))?)?$",
        RegexOptions.CultureInvariant)]
    internal static partial Regex PathSyntax();
}
