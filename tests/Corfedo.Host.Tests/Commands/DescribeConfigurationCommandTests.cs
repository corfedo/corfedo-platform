using System.Text.Json;
using Corfedo.Host.Commands;
using Corfedo.Troupe;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Unit")]
public sealed class DescribeConfigurationCommandTests
{
    [Fact]
    public async Task The_description_lists_every_declared_read_and_listener_of_every_built_profile_in_order()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var verified = await ServingProfiles.VerifyAsync(cancellation);
        Assert.True(verified.Succeeded, verified.ToString());
        var output = Path.Combine(Path.GetTempPath(), "corfedo-configuration-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await DescribeConfigurationCommand.WriteAsync(output, cancellation);
            var text = await File.ReadAllTextAsync(output, cancellation);
            var description = JsonSerializer.Deserialize<ConfigurationDescription>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("CORFEDO_", description.EnvironmentPrefix);

            // The built profiles' reads and listener requirements, against the entries of the description.
            var built = verified.Profiles.SelectMany(entry => entry.Manifest!.Configuration
                    .Select(read => (entry.Profile!.Name, read.Section, Options: read.OptionsType?.FullName, Owner: read.Owner.Type!.Name, Requirement: Requirement(read)))
                    .Concat(entry.AspNetManifest!.KestrelEndpoints.SelectMany(endpoint => endpoint.Owners.Select(owner =>
                        (entry.Profile!.Name, Section: "Kestrel:Endpoints:" + endpoint.Name, Options: (string?)null, Owner: owner.Type!.Name, Requirement: "required")))))
                .ToHashSet();
            Assert.Contains(built, read => read.Section == "Kestrel:Endpoints:internal");
            Assert.Contains(built, read => read.Section == "Browser:Https");
            Assert.All(built, read => Assert.Contains(description.Sections, section => section.Section == read.Section && section.Options == read.Options
                && section.Requirement == read.Requirement && section.Owners.Contains(read.Owner) && section.Profiles.Contains(read.Name)));
            // Each entry merges the owners of a section across profiles; every profile it names reads the section so.
            var described = description.Sections.SelectMany(section => section.Profiles.Select(profile => (profile, section.Section, section.Options, section.Requirement)));
            Assert.Empty(described.Except(built.Select(read => (read.Name, read.Section, read.Options, read.Requirement))));

            var sections = description.Sections.Select(s => $"{s.Section}\t{s.Requirement}\t{s.Options}").ToArray();
            Assert.Equal(sections.Order(StringComparer.Ordinal), sections);
            Assert.Equal(sections.Length, sections.Distinct().Count());
            Assert.All(description.Sections, s => Assert.Equal(s.Owners.Order(StringComparer.Ordinal), s.Owners));
            Assert.All(description.Sections, s => Assert.Equal(s.Profiles.Order(StringComparer.Ordinal), s.Profiles));
            Assert.Equal(description.Commands.Select(c => c.Section).Order(StringComparer.Ordinal), description.Commands.Select(c => c.Section));
            Assert.All(description.Commands, c => Assert.Equal(c.Commands.Order(StringComparer.Ordinal), c.Commands));
            Assert.Contains(description.Commands, c => c.Section == CommandConfiguration.MigrationConnection && c.Commands.Contains("migrate"));
            Assert.Contains(description.Commands, c => c.Section == CommandConfiguration.MigrationPasswordFile && c.Commands.Contains("migrate"));
            Assert.Contains(description.Sections, s => s.Section == "Database:PasswordFiles:Corfedo" && s.Requirement == "optional");

            await DescribeConfigurationCommand.WriteAsync(output, cancellation);
            Assert.Equal(text, await File.ReadAllTextAsync(output, cancellation));
        }
        finally { File.Delete(output); }
    }

    private static string Requirement(ConfigurationRead read) =>
        read.Required ? "required" : read.UnlessComposed is { } unless ? "unless " + unless.Name : "optional";
}
