using System.Text.Json.Nodes;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack;

namespace Corfedo.Features.Tests.Integrations.Slack;

public sealed class SlackManifestTests
{
    // Slack shows the bot under its display name, so the app's name keeps its case and spaces there; punctuation other than
    // apostrophes and periods, which Slack refuses in display names, becomes a space.
    [Theory]
    [InlineData("Acme Code", "Acme Code")]
    [InlineData("Corfedo (dev) - Acme's v2.1", "Corfedo dev Acme's v2.1")]
    [InlineData("--", "Corfedo")]
    public void The_bot_is_shown_under_the_apps_name(string name, string botName)
    {
        var manifest = JsonNode.Parse(SlackManifest.Create(name, SlackAppIngress.Socket, new Uri("https://acme.corfedo.example"), Guid.NewGuid()))!;
        Assert.Equal((name, botName),
            ((string)manifest["display_information"]!["name"]!, (string)manifest["features"]!["bot_user"]!["display_name"]!));
    }
}
