using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Execution;
using Corfedo.Identity.Composition;
using Corfedo.Troupe.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>The serving profiles composed and mapped once for the admission label checks.</summary>
public sealed class ComposedProfiles : IAsyncLifetime
{
    public ProfileVerificationResult Result { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Result = await ServingProfiles.VerifyAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Channel endpoints whose handlers read the admitted authority carry a <see cref="ChannelAdmission"/> label in their channel's route group,
/// and every profile that labels endpoints composes the admission stage. A labelled endpoint in a pipeline without the stage finds no
/// authority; the channels' authority accessors throw rather than run the handler anonymously.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ChannelAdmissionTests(ComposedProfiles profiles) : IClassFixture<ComposedProfiles>
{
    // The anonymous Web endpoints and the endpoints the browser cookie scheme alone authorizes.
    private static readonly string[] UnlabelledWeb = ["browserSignIn", "browserFindWorkspace", "browserLogin", "browserStartSetup", "browserStartRecovery",
        "browserConsumeSetupHandOff", "browserSession", "browserLogout"];
    private const string AuthenticationDocument = "discoverAuthentication";

    private static readonly Dictionary<InvocationChannel, string> Groups = new()
    {
        [InvocationChannel.Browser] = "/web-api", [InvocationChannel.Api] = "/api/v1", [InvocationChannel.Mcp] = "/mcp",
    };

    [Theory]
    [InlineData("web")] [InlineData("api")] [InlineData("mcp")] [InlineData("combined")]
    public void Channel_endpoints_that_read_the_authority_carry_a_label(string profile)
    {
        var endpoints = Endpoints(profile).ToArray();
        Assert.NotEmpty(endpoints);
        var missing = endpoints.Where(endpoint => ReadsAuthority(endpoint) && Label(endpoint) is null).Select(Describe).Order().ToArray();
        Assert.True(missing.Length == 0, "Unlabelled endpoints that read the admitted authority:\n" + string.Join('\n', missing));
    }

    [Theory]
    [InlineData("web")] [InlineData("api")] [InlineData("combined")]
    public void Anonymous_and_cookie_only_endpoints_carry_no_label(string profile)
    {
        string[] names = profile switch { "web" => UnlabelledWeb, "api" => [AuthenticationDocument], _ => [.. UnlabelledWeb, AuthenticationDocument] };
        var endpoints = Endpoints(profile).Where(endpoint => Name(endpoint) is { } name && names.Contains(name)).ToArray();
        Assert.Equal(names.Order(), endpoints.Select(endpoint => Name(endpoint)!).Distinct().Order());
        var labelled = endpoints.Where(endpoint => Label(endpoint) is not null).Select(Describe).ToArray();
        Assert.True(labelled.Length == 0, "Anonymous or cookie-authorized endpoints with a label:\n" + string.Join('\n', labelled));
        // The authentication document is not authenticated: a credential it is sent with is never read.
        Assert.All(endpoints.Where(endpoint => Name(endpoint) == AuthenticationDocument),
            endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<AnonymousEndpoint>()));
    }

    [Fact]
    public void Labelled_endpoints_belong_to_their_channel_route_group()
    {
        var foreign = profiles.Result.Profiles.SelectMany(profile => Endpoints(profile.Profile!.Name))
            .Where(endpoint => Label(endpoint) is { } label && !InGroup(Route(endpoint), Groups.GetValueOrDefault(label.Channel)))
            .Select(endpoint => $"{Describe(endpoint)}: {Label(endpoint)!.Channel}").Distinct().Order().ToArray();
        Assert.True(foreign.Length == 0, "Labelled endpoints outside their channel's route group:\n" + string.Join('\n', foreign));
    }

    [Fact]
    public void Every_profile_with_labelled_endpoints_composes_channel_admission()
    {
        Assert.True(profiles.Result.Succeeded, profiles.Result.ToString());
        var labelling = profiles.Result.Profiles.Where(profile => Endpoints(profile.Profile!.Name).Any(endpoint => Label(endpoint) is not null)).ToArray();
        Assert.Contains(labelling, profile => profile.Profile!.Name == "combined");
        Assert.Empty(labelling.Where(profile => profile.Manifest?.Composes<ChannelAdmissionStage>() != true).Select(profile => profile.Profile!.Name));
    }

    private IEnumerable<Endpoint> Endpoints(string profile) =>
        profiles.Result.Profiles.Single(entry => entry.Profile!.Name == profile).AspNetManifest?.Endpoints.Select(entry => entry.Endpoint) ?? [];

    // The channels read the admitted authority in every handler of their groups except the unlabelled endpoints above; on MCP the SDK's
    // POST endpoint runs the tools.
    private static bool ReadsAuthority(Endpoint endpoint)
    {
        var route = Route(endpoint);
        if (InGroup(route, "/web-api")) return !UnlabelledWeb.Contains(Name(endpoint));
        if (InGroup(route, "/api/v1")) return Name(endpoint) != AuthenticationDocument;
        return route == "/mcp" && Methods(endpoint).Contains(HttpMethods.Post);
    }

    private static ChannelAdmission? Label(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ChannelAdmission>();
    private static string? Name(Endpoint endpoint) => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
    private static string Route(Endpoint endpoint) => (endpoint as RouteEndpoint)?.RoutePattern.RawText?.TrimEnd('/') is { Length: > 0 } route
        ? (route.StartsWith('/') ? route : "/" + route) : "/";
    private static IReadOnlyList<string> Methods(Endpoint endpoint) => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
    private static bool InGroup(string route, string? group) => group is not null && (route == group || route.StartsWith(group + "/", StringComparison.Ordinal));
    private static string Describe(Endpoint endpoint) => $"{string.Join(",", Methods(endpoint))} {Route(endpoint)} ({Name(endpoint) ?? endpoint.DisplayName})";
}
