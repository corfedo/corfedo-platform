using System.Text.Json;
using Corfedo.Runtime.Scheduling;

namespace Corfedo.Runtime.Tests.Scheduling;

/// <summary>The JSON options of the platform's job arguments and results.</summary>
public sealed class PlatformJobsJsonTests
{
    private sealed record Args(string Name, string? Note = null);

    private sealed record RequiredArgs
    {
        public required string Name { get; init; }
    }

    private static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General);
        PlatformJobs.StrictJson(options);
        return options;
    }

    [Fact]
    public void Arguments_of_the_declared_shape_round_trip()
    {
        var args = new Args("a", "b");
        Assert.Equal(args, JsonSerializer.Deserialize<Args>(JsonSerializer.Serialize(args, Options), Options));
        Assert.Equal(new Args("a"), JsonSerializer.Deserialize<Args>("""{"Name":"a"}""", Options));
    }

    // Arguments of another shape fail the read instead of losing or defaulting a property.
    [Theory]
    [InlineData("""{"Name":"a","Added":1}""")]
    [InlineData("""{"Note":"b"}""")]
    [InlineData("""{"Name":null}""")]
    public void Arguments_of_another_shape_fail_the_read(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Args>(json, Options));

    [Fact]
    public void A_missing_required_property_fails_the_read() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RequiredArgs>("{}", Options));
}
