using Corfedo.Ai.Schemas;
using Corfedo.Contracts.Execution;

namespace Corfedo.Ai.Tests.Schemas;

/// <summary>JSON Schema 2020-12 conformance of the keywords run schemas use, and the dialect and reference rules.</summary>
[Trait("Category", "Unit")]
public sealed class RunSchemaTests
{
    private const string Subject = "The schema";

    [Theory]
    // $ref into $defs, applied to an array of items.
    [InlineData("""{"$defs":{"name":{"type":"string","minLength":1}},"type":"array","items":{"$ref":"#/$defs/name"}}""", """["a","b"]""", true)]
    [InlineData("""{"$defs":{"name":{"type":"string","minLength":1}},"type":"array","items":{"$ref":"#/$defs/name"}}""", """["a",""]""", false)]
    // oneOf: exactly one branch; both matching fails.
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number","minimum":10}]}""", "5", true)]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number","minimum":10}]}""", "12", false)]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number","minimum":10}]}""", "10.5", true)]
    // anyOf: at least one branch.
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"null"}]}""", "null", true)]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"null"}]}""", "1", false)]
    // additionalProperties sees only the properties declared beside it.
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}},"additionalProperties":false}""", """{"a":"x"}""", true)]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}},"additionalProperties":false}""", """{"a":"x","b":1}""", false)]
    [InlineData("""{"type":"object","allOf":[{"properties":{"a":{}}}],"additionalProperties":false}""", """{"a":1}""", false)]
    // unevaluatedProperties sees properties evaluated by applicators, including $ref and a matching anyOf branch.
    [InlineData("""{"$defs":{"base":{"properties":{"a":{"type":"string"}}}},"$ref":"#/$defs/base","properties":{"b":{}},"unevaluatedProperties":false}""",
        """{"a":"x","b":1}""", true)]
    [InlineData("""{"$defs":{"base":{"properties":{"a":{"type":"string"}}}},"$ref":"#/$defs/base","unevaluatedProperties":false}""", """{"a":"x","c":1}""", false)]
    [InlineData("""{"anyOf":[{"properties":{"a":{"const":1}},"required":["a"]},{"properties":{"b":{}}}],"unevaluatedProperties":false}""", """{"a":1,"b":2}""", true)]
    [InlineData("""{"anyOf":[{"properties":{"a":{"const":1}},"required":["a"]},{"properties":{"b":{}}}],"unevaluatedProperties":false}""", """{"a":2,"c":2}""", false)]
    // A recursive local reference.
    [InlineData("""{"$defs":{"node":{"type":"object","properties":{"next":{"$ref":"#/$defs/node"}},"additionalProperties":false}},"$ref":"#/$defs/node"}""",
        """{"next":{"next":{}}}""", true)]
    [InlineData("""{"$defs":{"node":{"type":"object","properties":{"next":{"$ref":"#/$defs/node"}},"additionalProperties":false}},"$ref":"#/$defs/node"}""",
        """{"next":{"other":1}}""", false)]
    // format is an annotation; patterns follow ECMA-262.
    [InlineData("""{"type":"string","format":"email"}""", "\"not an email\"", true)]
    [InlineData("""{"type":"string","pattern":"^\\d{2}$"}""", "\"42\"", true)]
    [InlineData("""{"type":"string","pattern":"^\\d{2}$"}""", "\"4a\"", false)]
    public void Values_conform_as_2020_12_specifies(string schema, string value, bool conforms)
    {
        using var compiled = RunSchema.Compile(schema, Subject);
        var errors = compiled.Errors(value);
        Assert.True(conforms == errors is null, errors is null ? "conformed" : string.Join(" ", errors));
    }

    [Fact]
    public void Errors_carry_their_location()
    {
        using var compiled = RunSchema.Compile("""{"type":"object","properties":{"path":{"type":"string"}}}""", Subject);
        Assert.Contains(compiled.Errors("""{"path":5}""")!, x => x.StartsWith("At /path", StringComparison.Ordinal));
        Assert.Equal(["The value is not JSON or nests too deeply."], compiled.Errors("{"));
    }

    [Theory]
    [InlineData("""{"type":5}""")]
    [InlineData("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object"}""")]
    [InlineData("""{"$ref":"https://example.com/schema.json"}""")]
    [InlineData("""{"$ref":"file:///etc/schema.json"}""")]
    [InlineData("""{"$ref":"other.json#/x"}""")]
    [InlineData("""{"$ref":"#/$defs/missing"}""")]
    [InlineData("not json")]
    public void Invalid_other_dialect_and_unresolvable_schemas_are_rejected(string schema)
    {
        var error = Assert.Throws<OperationFailure>(() => RunSchema.Compile(schema, Subject).Dispose());
        Assert.Equal(FailureCode.InvalidArgument, error.Code);
        Assert.StartsWith(Subject, error.Message, StringComparison.Ordinal);
    }
}
