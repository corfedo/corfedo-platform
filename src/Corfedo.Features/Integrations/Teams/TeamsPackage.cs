using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Data.Entities.Integrations;
using System.Text.Json.Nodes;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// The app package an administrator uploads to Teams (https://learn.microsoft.com/microsoftteams/platform/resources/schema/manifest-schema):
/// <c>manifest.json</c> with the bot in personal chats, group chats, teams and Microsoft 365 Copilot, the prompt starters as the command list,
/// the Entra application for sign-in, the bot declared as a custom engine agent, which lists it in the agent inventory of the Microsoft 365
/// admin center, and the workspace's privacy and terms pages, which need a sign-in; and the colour and outline icons. The manifest declares
/// <c>supportsChannelFeatures: tier1</c>, which lets the app be added to shared and private channels; Teams refuses to publish a manifest of
/// version 1.25 or later with the team scope without it. The package version is <c>{n}.0.0</c>, where <c>n</c> is raised whenever the package's
/// content changes (<see cref="Issue"/>): Teams takes an uploaded package as an update only when its version is higher than the installed one.
/// </summary>
public static class TeamsPackage
{
    public const string ManifestVersion = "1.30";
    /// <summary>The major version of an app's first package.</summary>
    public const int FirstVersion = 1;
    public const string AccentColor = "#783B56";
    public const string ShortDescription = "Answers questions about your organisation's code.";
    public const string FullDescription =
        "Corfedo answers questions about your organisation's code with the access of the person who asks. Ask in a chat with Corfedo, in "
        + "Microsoft 365 Copilot, or mention Corfedo in a group chat or channel. Link your Corfedo account the first time you ask.";
    public static readonly IReadOnlyList<string> Scopes = ["personal", "team", "groupChat", "copilot"];

    /// <summary>The prompt starters, as Slack's suggested prompts.</summary>
    public static readonly IReadOnlyList<(string Title, string Prompt)> PromptStarters =
    [
        ("What can you do?", "What can you help me with in our code?"),
        ("Find an implementation", "Where is user authentication implemented?"),
        ("Explain the code", "Give me an overview of the main repositories you can read.")
    ];

    /// <summary>
    /// Gives the app's package a version for its current content: the stored one when the content's fingerprint is unchanged, the next one
    /// otherwise, or <see cref="FirstVersion"/> for the first package. True when the row changed; saving it is the caller's.
    /// </summary>
    public static bool Issue(TeamsApp app, string name, Uri website)
    {
        var fingerprint = Fingerprint(name, app.ApplicationId ?? throw new InvalidOperationException("The app has no application ID."), website);
        if (app.PackageVersion is not null && app.PackageFingerprint is { } stored && stored.AsSpan().SequenceEqual(fingerprint)) return false;
        (app.PackageVersion, app.PackageFingerprint) = (app.PackageVersion is { } version ? checked(version + 1) : FirstVersion, fingerprint);
        return true;
    }

    /// <summary>The SHA-256 of the package's content without its version: the manifest with version 0 and the icons.</summary>
    public static byte[] Fingerprint(string name, Guid applicationId, Uri website)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(Manifest(name, applicationId, 0, website)));
        foreach (var icon in Icons) hash.AppendData(Icon(icon));
        return hash.GetHashAndReset();
    }

    public static string Manifest(string name, Guid applicationId, int version, Uri website)
    {
        var id = applicationId.ToString("D");
        var manifest = new JsonObject
        {
            ["$schema"] = $"https://developer.microsoft.com/en-us/json-schemas/teams/v{ManifestVersion}/MicrosoftTeams.schema.json",
            ["manifestVersion"] = ManifestVersion,
            ["version"] = $"{version}.0.0",
            ["id"] = id,
            ["name"] = new JsonObject { ["short"] = name, ["full"] = name },
            ["developer"] = new JsonObject
            {
                ["name"] = "Corfedo", ["websiteUrl"] = website.AbsoluteUri, ["privacyUrl"] = new Uri(website, "/privacy").AbsoluteUri,
                ["termsOfUseUrl"] = new Uri(website, "/terms").AbsoluteUri
            },
            ["description"] = new JsonObject { ["short"] = ShortDescription, ["full"] = FullDescription },
            ["icons"] = new JsonObject { ["outline"] = "outline.png", ["color"] = "color.png" },
            ["accentColor"] = AccentColor,
            ["supportsChannelFeatures"] = "tier1",
            ["bots"] = new JsonArray(new JsonObject
            {
                ["botId"] = id,
                ["scopes"] = Array(Scopes),
                ["isNotificationOnly"] = false, ["supportsCalling"] = false, ["supportsVideo"] = false, ["supportsFiles"] = false,
                ["commandLists"] = new JsonArray(new JsonObject
                {
                    ["scopes"] = Array(Scopes),
                    ["commands"] = new JsonArray([.. PromptStarters.Select(x => (JsonNode)new JsonObject { ["title"] = x.Title, ["description"] = x.Prompt })])
                })
            }),
            ["validDomains"] = new JsonArray(website.IdnHost),
            ["webApplicationInfo"] = new JsonObject { ["id"] = id },
            ["copilotAgents"] = new JsonObject { ["customEngineAgents"] = new JsonArray(new JsonObject { ["type"] = "bot", ["id"] = id }) }
        };
        return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The package: the manifest and the icons in a ZIP file.</summary>
    public static byte[] Create(string manifest)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open())) writer.Write(manifest);
            foreach (var icon in Icons)
            {
                using var entry = zip.CreateEntry(icon).Open();
                entry.Write(Icon(icon));
            }
        }
        return output.ToArray();
    }

    private static readonly string[] Icons = ["color.png", "outline.png"];

    private static byte[] Icon(string icon)
    {
        using var source = typeof(TeamsPackage).Assembly.GetManifestResourceStream("Corfedo.Features.Integrations.Teams.Package." + icon)
            ?? throw new InvalidOperationException($"The Teams icon {icon} is not embedded.");
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(x => JsonValue.Create(x))]);
}
