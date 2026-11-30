using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Host.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>describe-configuration --output FILE</c>: the configuration sections every declared serving profile reads and the sections the operator
/// commands read, as JSON. Each profile is composed without configuration; the composition's manifest lists the declared reads, and its web
/// snapshot names the Kestrel endpoints the profile requires and their requiring components.
/// </summary>
public static class DescribeConfigurationCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task WriteAsync(string output, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(Describe(), Json) + "\n", cancellationToken);
    }

    /// <summary>The sections of every declared profile, one entry per section, options type and requirement, and the command sections.</summary>
    public static ConfigurationDescription Describe()
    {
        var reads = CompositionExtensions.DeclaredProfiles<PlatformComposition>().SelectMany(profile => Unconfigured(profile.Name));
        return new()
        {
            EnvironmentPrefix = PlatformConfiguration.EnvironmentPrefix,
            Sections = [.. reads.GroupBy(read => (read.Section, read.Options, read.Requirement))
                .Select(group => new SectionDescription
                {
                    Section = group.Key.Section,
                    Options = group.Key.Options,
                    Requirement = group.Key.Requirement,
                    Owners = [.. group.Select(read => read.Owner).Distinct().Order(StringComparer.Ordinal)],
                    Profiles = [.. group.Select(read => read.Profile).Distinct().Order(StringComparer.Ordinal)]
                })
                .OrderBy(section => section.Section, StringComparer.Ordinal).ThenBy(section => section.Requirement, StringComparer.Ordinal)
                .ThenBy(section => section.Options, StringComparer.Ordinal)],
            Commands = [.. CommandConfiguration.Sections.Select(entry => new CommandDescription
                {
                    Section = entry.Section,
                    Commands = [.. entry.Commands.Order(StringComparer.Ordinal)]
                })
                .OrderBy(entry => entry.Section, StringComparer.Ordinal)]
        };
    }

    /// <summary>
    /// The declared configuration reads and the Kestrel endpoint requirements of <paramref name="profile"/>, from its composition without
    /// configuration.
    /// </summary>
    public static IReadOnlyList<ProfileRead> Unconfigured(string profile)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Logging.ClearProviders();
        ((IConfigurationBuilder)builder.Configuration).Sources.Clear();
        builder.Configuration.AddInMemoryCollection([new("Profile", profile)]);
        CompositionManifest manifest;
        try
        {
            manifest = builder.AddTroupe<PlatformComposition>();
        }
        catch (CompositionException failure) when (failure.Manifest is { } failed)
        {
            manifest = failed;
        }

        var web = Listeners(profile, builder.AspNetComposition());
        var reads = manifest.Configuration.Select(read => new ProfileRead
        {
            Profile = profile,
            Section = read.Section,
            Options = read.OptionsType?.FullName,
            Owner = Name(read.Owner),
            Requirement = read.Required ? "required" : read.UnlessComposed is { } unless ? "unless " + unless.Name : "optional"
        });
        var endpoints = web.KestrelEndpoints.SelectMany(endpoint => endpoint.Owners.Select(owner => new ProfileRead
        {
            Profile = profile,
            Section = "Kestrel:Endpoints:" + endpoint.Name,
            Owner = Name(owner),
            Requirement = "required"
        }));
        return [.. reads, .. endpoints];
    }

    /// <summary>
    /// The web snapshot of <paramref name="profile"/>'s composition. Every platform profile declares listeners, so a missing snapshot, or one
    /// whose composition stopped before every component declared its listeners, leaves the profile's Kestrel endpoints unknown and fails.
    /// </summary>
    private static AspNetCompositionManifest Listeners(string profile, AspNetCompositionManifest? web) => web switch
    {
        null => throw new InvalidOperationException($"Profile {profile} has no web composition, so its Kestrel endpoints are unknown."),
        { Complete: false } => throw new InvalidOperationException(
            $"Profile {profile} stopped composing before every component declared its listeners, so its Kestrel endpoints are unknown."),
        _ => web
    };

    private static string Name(CompositionOwner owner) => owner.Type?.Name ?? owner.Name;
}

/// <summary>The JSON document of <c>describe-configuration</c>.</summary>
public sealed record ConfigurationDescription
{
    public required string EnvironmentPrefix { get; init; }
    public required IReadOnlyList<SectionDescription> Sections { get; init; }
    public required IReadOnlyList<CommandDescription> Commands { get; init; }
}

/// <summary>
/// A section with its options type when bound through settings, the components that declare it, its requirement (<c>required</c>,
/// <c>optional</c> or <c>unless</c> a component is composed in the process) and the profiles that declare it so.
/// </summary>
public sealed record SectionDescription
{
    public required string Section { get; init; }
    public string? Options { get; init; }
    public required IReadOnlyList<string> Owners { get; init; }
    public required string Requirement { get; init; }
    public required IReadOnlyList<string> Profiles { get; init; }
}

/// <summary>A section the operator commands read and the commands that read it.</summary>
public sealed record CommandDescription
{
    public required string Section { get; init; }
    public required IReadOnlyList<string> Commands { get; init; }
}

/// <summary>One declared read of a profile.</summary>
public sealed record ProfileRead
{
    public required string Profile { get; init; }
    public required string Section { get; init; }
    public string? Options { get; init; }
    public required string Owner { get; init; }
    public required string Requirement { get; init; }
}
