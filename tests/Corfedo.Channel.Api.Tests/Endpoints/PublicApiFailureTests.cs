using System.Net;
using System.Net.Http.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Integration")]
public sealed class PublicApiFailureTests
{

    [Fact]
    public async Task Ingress_store_loss_and_stale_gateway_feed_use_public_errors_and_recover()
    {
        await using var world = await OAuthWorld.CreateAsync();
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); var issued = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        await using var ingressFault = new PostgresTcpFault(world.ValidationConnection);
        await using var gatewayFault = new PostgresTcpFault(await world.Database.CreateRuntimeConnectionAsync());
        await using var gateway = await AccessTransport.StartAsync(world.Identity, TestOperations.Register, connectionOverride: gatewayFault.ConnectionString,
            channel: InvocationChannel.Api, configuration: new Dictionary<string, string?> { ["ChangeFeed:PollInterval"] = "00:00:00.100", ["ChangeFeed:Staleness"] = "00:00:01" });
        var api = await world.StartApiAsync(connection: ingressFault.ConnectionString,
            configuration: new Dictionary<string, string?> { ["ChangeFeed:PollInterval"] = "00:00:00.100", ["ChangeFeed:Staleness"] = "00:00:01" },
            overrides: builder => builder.ReplaceGateway(PlatformRole.Api, gateway.RemoteCatalog));
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        using (var warm = await client.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        // Admission fails closed once the resource server's own feed is stale.
        var ingressClock = api.Services.GetRequiredService<ChangeFeedClock>();
        ingressFault.Cut();
        await Eventual.UntilAsync(() => Task.FromResult(!ingressClock.IsFresh), "stale resource server feed");
        using (var response = await client.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken))
        {
            await PublicApiServer.ErrorAsync(response, HttpStatusCode.ServiceUnavailable, "unavailable");
            Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter!.Delta);
        }
        ingressFault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(ingressClock.IsFresh), "recovered resource server feed");
        using (var recovered = await client.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        gatewayFault.Cut(); var clock = gateway.Services.GetRequiredService<ChangeFeedClock>();
        await Eventual.UntilAsync(() => Task.FromResult(!clock.IsFresh), "stale public Gateway feed");
        using (var response = await client.PostAsJsonAsync("/api/v1/scope/lookup", new Api.LookupScopeNames(), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await PublicApiServer.ErrorAsync(response, HttpStatusCode.ServiceUnavailable, "unavailable");
        gatewayFault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(clock.IsFresh), "recovered public Gateway feed");
        using (var recovered = await client.PostAsJsonAsync("/api/v1/scope/lookup", new Api.LookupScopeNames(), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        await world.RevokeConnectionAsync(issued.Connection);
        await api.WaitForFeedAsync();
        using (var response = await client.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken))
        {
            await PublicApiServer.ErrorAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
            Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString());
        }
    }

    [Fact]
    public async Task Actor_capacity_deadlines_and_partial_results_keep_distinct_http_outcomes()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture(), limits: new ReadExecutionOptions
            { ActiveRequests = 1, ActivePerTenant = 1, ActivePerActor = 1, QueuedRequests = 0, QueuedPerTenant = 0, QueuedPerActor = 0 });
        var normal = f.First.OnCall!;
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); var first = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var second = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var api = await PublicApiServer.StartAsync(world, f, true, new());
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", first.AccessToken);
        using var other = api.Client(); other.DefaultRequestHeaders.Authorization = new("Bearer", second.AccessToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnCall = f.Second.OnCall = async (request, _) => { entered.TrySetResult(); await release.Task; return await normal(request, null!); };
        var query = new Api.SearchCode { Query = "needle", Options = new() { PageSize = 1 } };
        var held = client.PostAsJsonAsync("/api/v1/search", query, ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            using var response = await other.PostAsJsonAsync("/api/v1/search", query, ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken);
            var failure = await PublicApiServer.ErrorAsync(response, HttpStatusCode.TooManyRequests, "resource_exhausted");
            Assert.Equal(1, failure.RetryAfterSeconds); Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter!.Delta);
        }
        finally { release.TrySetResult(); using var response = await held; Assert.Equal(HttpStatusCode.OK, response.StatusCode); }
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        { await Task.Delay(200, context.CancellationToken); return await normal(request, context); };
        using (var response = await client.PostAsJsonAsync("/api/v1/search", query with { Options = new() { DeadlineMilliseconds = 30 } }, ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await PublicApiServer.ErrorAsync(response, HttpStatusCode.GatewayTimeout, "deadline_exceeded");
        var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnCall = f.Second.OnCall = async (_, context) =>
        {
            cancelEntered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken); }
            finally { cancelObserved.TrySetResult(); }
            throw new InvalidOperationException("The engine call must be cancelled.");
        };
        using (var cancelled = new CancellationTokenSource())
        {
            var call = client.PostAsJsonAsync("/api/v1/search", query, ApiJson.Options, cancelled.Token);
            await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        }
        f.First.OnCall = f.Second.OnCall = normal;
        await Eventual.UntilAsync(async () =>
        {
            using var response = await client.PostAsJsonAsync("/api/v1/search", query, ApiJson.Options);
            return response.StatusCode == HttpStatusCode.OK;
        }, "capacity recovery after public HTTP cancellation");
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        {
            var result = await normal(request, context);
            result.Page.Next = Google.Protobuf.ByteString.Empty; result.Page.Execution.PartialReasons.Add(Corfedo.Engine.Protocol.V1.PartialReason.WorkLimit);
            return result;
        };
        using (var response = await client.PostAsJsonAsync("/api/v1/search", query, ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = (await response.Content.ReadFromJsonAsync<Api.CodeSearchPage>(ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
            Assert.Equal(Api.CodeSearchStatus.Partial, page.Status); Assert.Single(page.Results);
            Assert.Contains(Api.SearchPartialReason.WorkLimit, page.Execution!.PartialReasons);
            Assert.Null(response.Headers.RetryAfter);
        }
    }
}
