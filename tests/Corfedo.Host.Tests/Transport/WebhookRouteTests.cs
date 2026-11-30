using Corfedo.Contracts.Hosting;
using Corfedo.Host.Tests.Architecture;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Host.Tests.Transport;

/// <summary>
/// The Slack and Teams request URLs carry their providers' own credentials, so in every profile that serves them, the combined one among them,
/// the platform's authentication does not read those credentials.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WebhookRouteTests(ComposedProfiles profiles) : IClassFixture<ComposedProfiles>
{
    [Fact]
    public void Profiles_serving_webhooks_do_not_authenticate_their_requests()
    {
        var serving = profiles.Result.Profiles.Select(profile => (Name: profile.Profile!.Name, Endpoints: profile.AspNetManifest?.Endpoints
            .Select(entry => entry.Endpoint).OfType<RouteEndpoint>().Where(endpoint => endpoint.RoutePattern.RawText?.TrimStart('/') is { } path
                && (path.StartsWith("webhooks/slack/", StringComparison.Ordinal) || path.StartsWith("webhooks/teams/", StringComparison.Ordinal))
                && !path.StartsWith("webhooks/teams/consent", StringComparison.Ordinal)).ToArray() ?? []))
            .Where(profile => profile.Endpoints.Length > 0).ToArray();
        Assert.Equal(["combined", "webhooks"], serving.Select(profile => profile.Name).Order(StringComparer.Ordinal));
        Assert.All(serving, profile => Assert.Equal(2, profile.Endpoints.Length));
        Assert.All(serving.SelectMany(profile => profile.Endpoints), endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<AnonymousEndpoint>()));
    }
}
