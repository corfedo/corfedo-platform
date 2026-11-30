using static Corfedo.Channel.Api.Tests.Fixtures.PublicApiServer;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Catalog;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using EngineProtocol = Corfedo.Engine.Protocol.V1;
using Corfedo.Contracts.Repositories;
using Corfedo.Identity.ClientConnections;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Integration")]
public sealed class PublicSearchApiTests(Xunit.ITestOutputHelper output)
{

    private static Api.SearchCode Search(string? continuation = null) => new()
    { Query = "needle", Options = new() { PageSize = 1 }, Continuation = continuation };

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object request)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/" + path, request, ApiJson.Options);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        return (await response.Content.ReadFromJsonAsync<T>(ApiJson.Options))!;
    }

    [Fact]
    public async Task Real_http_catalogue_preserves_authority_refresh_cursor_exact_reads_and_warm_sql()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var normal = f.First.OnCall!;
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync();
        var first = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var independent = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var foreign = await Flows.AuthorizeAsync(world, issuer, world.Identity.OtherTenant);
        var ingress = new DatabaseCommandCapture(); var api = await StartAsync(world, f, true, ingress);
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", first.AccessToken);
        var connection = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(world.Identity.Tenant, connection.TenantId); Assert.Equal(world.Identity.Actor, connection.ActorId);
        Assert.Equal(first.Connection, connection.ClientConnectionId);
        Assert.Equal(["MetadataRead", "CodeRead"], connection.Permissions.Repository); Assert.Equal(Api.ConnectionSelectionMode.All, connection.RepositorySelection.Mode); Assert.Equal(0, connection.RepositorySelection.Count);
        f.Serving.Forge.GatewayServices.GetRequiredService<OperationCapture>().Requests.Clear();
        var repositories = (await client.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories?limit=1", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        var listed = Assert.Single(repositories.Repositories); var route = (await f.PrepareAsync()).Repositories.Single();
        Assert.Equal((f.Serving.RepositoryId.ToString(), await f.RepositoryNameAsync(), route.Revision), (listed.RepositoryId, listed.Name, listed.Revision));
        var scopes = await PostAsync<Api.ScopeNameSuggestions>(client, "scope/lookup", new Api.LookupScopeNames { Target = Api.ScopeNameTarget.Repositories });
        Assert.NotEmpty(scopes.Matches);
        await SearchWorld.WarmAsync(f);
        await PostAsync<Api.CodeSearchPage>(client, "search", Search());
        ingress.Reset(); f.Commands.Reset();
        var page = await PostAsync<Api.CodeSearchPage>(client, "search", Search());
        Assert.Single(page.Results); Assert.NotNull(page.Continuation); Assert.Equal(Api.CodeSearchStatus.Complete, page.Status);
        SearchWorld.AssertWarm(f); Assert.Empty(ingress.Commands);
        output.WriteLine($"HTTP gRPC: ingress SQL={ingress.Commands.Count}; Gateway SQL={f.Commands.Commands.Count}; transactions={f.Commands.TransactionStarts}");
        var calls = f.Serving.Forge.GatewayServices.GetRequiredService<OperationCapture>();
        var caller = Caller(world, first, connection);
        var tokens = f.Serving.Forge.ReadServices(caller).GetRequiredService<GatewayContinuationTokens>();
        var expiry = tokens.Validate(page.Continuation!, DateTimeOffset.UtcNow).ExpiresAt;
        var hit = Assert.IsType<CodeFileSearchResult>(page.Results[0]);
        Assert.Equal((listed.Name, listed.RepositoryId, route.Revision), (hit.Repository, hit.RepositoryId, hit.Revision));
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(EngineReadResponses.Found(request, "needle"));
        var address = new Api.ReadCodeFile { Repository = hit.Repository, Path = hit.Path };
        var file = await PostAsync<Api.CodeFileResult>(client, "code/file", address);
        Assert.Equal(Api.CodeReadStatus.Found, file.Status); Assert.Equal((hit.Repository, hit.Path, hit.Revision), (file.Repository, file.Path, file.Revision));
        Assert.Equal("needle", Encoding.UTF8.GetString(file.Content)); Assert.Equal((new Api.CodeLineRange { Start = 1, End = 1 }, 1u), (file.Lines, file.LineCount));
        var stale = await PostAsync<Api.CodeFileResult>(client, "code/file", address with { Revision = "0000000" });
        Assert.Equal((Api.CodeReadStatus.Stale, null, route.Revision), (stale.Status, stale.Revision, stale.CurrentRevision)); Assert.Empty(stale.Content);
        // Every remaining approved operation uses its production application handler; this fixture reports explicit unavailable state.
        Assert.Equal(Api.CodeReadStatus.Unavailable, (await PostAsync<Api.CodeTreePage>(client, "code/tree", new Api.ListCodeTree { Repository = hit.Repository })).Status);
        Assert.Equal(Api.CodeReadStatus.Unavailable, (await PostAsync<Api.CodeSymbolPage>(client, "code/symbols", new Api.ListCodeSymbols { Repository = hit.Repository, Path = hit.Path })).Status);
        Assert.Equal(Api.CodeReadStatus.Unavailable, (await PostAsync<Api.CodeChunkResult>(client, "code/chunks", new Api.ReadCodeChunks { Repository = hit.Repository, Path = hit.Path })).Status);
        f.First.OnCall = f.Second.OnCall = (request, _) => Task.FromResult(new EngineProtocol.SearchResponse
            { Page = new() { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 1 } } });
        await PostAsync<Api.CodeSymbolLookupPage>(client, "symbols/lookup", new Api.LookupCodeSymbols { Name = "Class" });
        await PostAsync<Api.CodeCompletions>(client, "completions", new Api.CompleteCode { Field = Api.CodeCompletionField.Symbol, Prefix = "Cl" });
        // A search whose groups find nothing is complete.
        Assert.Equal(Api.CodeSearchStatus.Complete, (await PostAsync<Api.CodeSearchPage>(client, "search", new Api.SearchCode { Query = "code that handles needles" })).Status);
        // AI operations, dependency and security reads, saved contexts and the repository resolution of AI messages have their own tests.
        Assert.Equal(Corfedo.Generated.Operations.Create().Operations.Where(x => x.Exposure.Contains(PlatformRole.Api)
            && x.Request.Namespace != typeof(Corfedo.Contracts.Ai.StartAgentRunRequest).Namespace
            && x.Request.Namespace != typeof(Corfedo.Contracts.Dependencies.ListRepositoryDependenciesRequest).Namespace
            && x.Request.Namespace != typeof(Corfedo.Contracts.Vulnerabilities.ListSecurityFindingsRequest).Namespace
            && x.Request != typeof(Corfedo.Contracts.Repositories.ResolveRepositoriesRequest)
            && !x.Request.Name.Contains("SavedContext", StringComparison.Ordinal)).Select(x => x.Request.Name).Order(), calls.Requests.Keys.Select(x => x.Name).Order());
        f.First.OnCall = f.Second.OnCall = normal;
        using var other = api.Client(); other.DefaultRequestHeaders.Authorization = new("Bearer", independent.AccessToken);
        using (var response = await other.PostAsJsonAsync("/api/v1/search", Search(page.Continuation), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.BadRequest, "invalid_argument");
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeFileResult>(other, "code/file", address)).Status);
        using var foreignClient = api.Client(host: OAuthWorld.OtherIssuerUri.Host); foreignClient.DefaultRequestHeaders.Authorization = new("Bearer", foreign.AccessToken);
        Assert.Empty((await foreignClient.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!.Repositories);
        // Another tenant's repository is indistinguishable from an unknown one.
        using (var response = await foreignClient.PostAsJsonAsync("/api/v1/code/file", address, ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.NotFound, "repository_not_found");
        using var refreshClient = issuer.Client(); var refreshed = await OAuthClient.RefreshAsync(refreshClient, first.RefreshToken, scope: "corfedo:repositories:code:read");
        Assert.True(refreshed.Succeeded, refreshed.Error); client.DefaultRequestHeaders.Authorization = new("Bearer", refreshed.AccessToken);
        var renewed = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(connection.TenantId, renewed.TenantId); Assert.Equal(connection.ClientConnectionId, renewed.ClientConnectionId);
        Assert.Equal(connection.Permissions.Repository, renewed.Permissions.Repository);
        var next = await PostAsync<Api.CodeSearchPage>(client, "search", Search(page.Continuation));
        Assert.Single(next.Results); Assert.NotEqual(hit.ContentMatch!.Ranges[0].Start, Assert.IsType<CodeFileSearchResult>(next.Results[0]).ContentMatch!.Ranges[0].Start);
        Assert.Equal(expiry, tokens.Validate(page.Continuation!, DateTimeOffset.UtcNow).ExpiresAt);
        var expired = SearchWorld.Expire(f, page.Continuation!, caller);
        using (var response = await client.PostAsJsonAsync("/api/v1/search", Search(expired), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.Gone, "continuation_expired");
        f.First.OnCall = f.Second.OnCall = async (request, _) =>
        { await world.RevokeConnectionAsync(first.Connection); await f.Serving.Forge.WaitForReadStateAsync(); return await normal(request, null!); };
        using (var response = await client.PostAsJsonAsync("/api/v1/search", Search(), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
        {
            response.EnsureSuccessStatusCode();
            Assert.Single((await response.Content.ReadFromJsonAsync<Api.CodeSearchPage>(ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!.Results);
        }
        await api.WaitForFeedAsync();
        using (var response = await client.PostAsJsonAsync("/api/v1/search", Search(), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
        f.First.OnCall = f.Second.OnCall = normal;
        Assert.Single((await PostAsync<Api.CodeSearchPage>(other, "search", Search())).Results);
    }

    [Fact]
    public async Task Only_connection_intersects_current_roles_before_listing_scope_count_and_engine_and_survives_refresh()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var identity = f.Serving.Forge.Identity;
        var b = f.Serving.RepositoryId;
        var a = await CatalogTestData.AddRepositoryAsync(identity, external: "unselected-a");
        var c = await CatalogTestData.AddRepositoryAsync(identity, external: "revoked-c");
        await using var world = await OAuthWorld.CreateAsync(identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync();
        var issued = await Flows.AuthorizeAsync(world, issuer, identity.Tenant,
            selection: new() { Mode = ResourceSelectionMode.Only, Ids = [c, b, c] });
        await using (var db = identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            foreach (var id in new[] { a, b })
                db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = id, Role = RepositoryRole.Reader });
            var access = await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); access.Revision++;
            ChangeFeed.Record(db, ChangeKind.TenantAccess, identity.Tenant, (string?)null, access.Revision);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.Equal([b, c], await db.ClientConnectionRepositories.Where(x => x.ClientConnectionId == issued.Connection).OrderBy(x => x.RepositoryId).Select(x => x.RepositoryId).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        await f.Serving.Forge.WaitForReadStateAsync();
        var ingress = new DatabaseCommandCapture();
        var api = await StartAsync(world, f, true, ingress);
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        var connection = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(Api.ConnectionSelectionMode.Only, connection.RepositorySelection.Mode);
        Assert.Equal(2, connection.RepositorySelection.Count);
        var listing = (await client.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories?limit=1", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(b.ToString(), Assert.Single(listing.Repositories).RepositoryId); Assert.Null(listing.NextCursor);
        var names = await PostAsync<Api.ScopeNameSuggestions>(client, "scope/lookup", new Api.LookupScopeNames { Target = Api.ScopeNameTarget.Repositories });
        Assert.Single(names.Matches);
        // Owner counts cover only the repositories the connection selects.
        var owners = await PostAsync<Api.ScopeNameSuggestions>(client, "scope/lookup", new Api.LookupScopeNames { Target = Api.ScopeNameTarget.Owners });
        Assert.Equal(1, Assert.IsType<Api.OwnerNameSuggestion>(Assert.Single(owners.Matches)).RepositoryCount);
        await SearchWorld.WarmAsync(f);
        await PostAsync<Api.CodeSearchPage>(client, "search", Search());
        ingress.Reset(); f.Commands.Reset();
        var page = await PostAsync<Api.CodeSearchPage>(client, "search", Search());
        Assert.Equal(1, page.Scope!.IncludedCount);
        Assert.Empty(page.Repositories);
        Assert.Equal(1, page.Coverage.Total); Assert.Equal(1, page.Coverage.Complete);
        Assert.NotNull(page.Continuation);
        Assert.All(f.First.Requests.Concat(f.Second.Requests), request => Assert.Equal([(ulong)b], request.Scope.RepositoryIds));
        SearchWorld.AssertWarm(f);
        Assert.Empty(ingress.Commands);
        output.WriteLine($"Only HTTP gRPC: ingress SQL={ingress.Commands.Count}; Gateway SQL=0; transactions=0");
        ingress.Reset(); f.Commands.Reset();
        using var refreshClient = issuer.Client();
        var refreshed = await OAuthClient.RefreshAsync(refreshClient, issued.RefreshToken);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        client.DefaultRequestHeaders.Authorization = new("Bearer", refreshed.AccessToken);
        // The refresh announces the connection, so the store reloads it with its selection in the background.
        await api.WaitForFeedAsync();
        Assert.Single((await PostAsync<Api.CodeSearchPage>(client, "search", Search(page.Continuation))).Results);
        SearchWorld.AssertWarm(f); Assert.Empty(ingress.Commands); Assert.NotEqual(0, ingress.BackgroundTransactionCommits);
        ingress.Reset();
        var after = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Empty(ingress.Commands);
        Assert.Equal(connection.ClientConnectionId, after.ClientConnectionId);
        Assert.Equal(connection.RepositorySelection, after.RepositorySelection);
        var administrator = Guid.NewGuid();
        await using (var db = identity.SystemDb())
        {
            db.Actors.Add(new() { ActorId = administrator });
            db.Memberships.Add(new() { TenantId = identity.Tenant, ActorId = administrator, Role = MembershipRole.Administrator });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await f.Serving.Forge.Gateway(true).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = c, ExpectedRevision = 1 }, identity.Authority with { ActorId = administrator, ContinuityId = Guid.NewGuid() }, TestContext.Current.CancellationToken);
        // The test runs the operation the identity subscription invokes for the deletion event rather than wait for the subscription.
        await f.Serving.Forge.GatewayDestination.InvokeSystemAsync(new RemoveRepositoryFromClientConnections { TenantId = identity.Tenant, RepositoryId = c }, TestContext.Current.CancellationToken);
        await api.WaitForFeedAsync();
        var narrowed = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(1, narrowed.RepositorySelection.Count);
        var callsBeforeNarrowedCursor = f.First.Requests.Count + f.Second.Requests.Count;
        using (var stale = await client.PostAsJsonAsync("/api/v1/search", Search(page.Continuation), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))
            await ErrorAsync(stale, HttpStatusCode.BadRequest, "invalid_argument");
        Assert.Equal(callsBeforeNarrowedCursor, f.First.Requests.Count + f.Second.Requests.Count);
        var empty = await Flows.AuthorizeAsync(world, issuer, identity.Tenant,
            selection: new() { Mode = ResourceSelectionMode.Only, Ids = [] });
        client.DefaultRequestHeaders.Authorization = new("Bearer", empty.AccessToken);
        Assert.Empty((await client.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!.Repositories);
        Assert.Empty((await PostAsync<Api.ScopeNameSuggestions>(client, "scope/lookup", new Api.LookupScopeNames { Target = Api.ScopeNameTarget.Repositories })).Matches);
        // A connection that selects no repository searches nothing: an empty complete page without an engine call.
        var before = f.First.Requests.Count + f.Second.Requests.Count;
        var nothing = await PostAsync<Api.CodeSearchPage>(client, "search", Search());
        Assert.Equal(Api.CodeSearchStatus.Complete, nothing.Status); Assert.Empty(nothing.Results);
        Assert.Equal(before, f.First.Requests.Count + f.Second.Requests.Count);
    }

    [Fact]
    public async Task Api_key_Only_connection_admits_private_key_tokens_and_limits_gateway_scope()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var identity = f.Serving.Forge.Identity;
        var repository = f.Serving.RepositoryId;
        var other = await CatalogTestData.AddRepositoryAsync(identity, external: "service-unselected");
        await using var world = await OAuthWorld.CreateAsync(identity);
        var actor = await ApiKeyWorld.AddServiceAccountAsync(world, identity.Tenant, "Only");
        await using (var db = identity.SystemDb())
        {
            db.RepositoryActorGrants.AddRange(new[] { repository, other }.Select(id => new RepositoryActorGrant
            { TenantId = identity.Tenant, ActorId = actor, RepositoryId = id, Role = RepositoryRole.Reader }));
            var access = await db.TenantAccessStates.IgnoreQueryFilters().SingleAsync(x => x.TenantId == identity.Tenant, TestContext.Current.CancellationToken);
            access.Revision++;
            ChangeFeed.Record(db, ChangeKind.TenantAccess, identity.Tenant, (string?)null, access.Revision);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var key = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var created = await ApiKeyWorld.CreateAsync(world, "Only", identity.Tenant, key, actor,
            new() { Mode = ResourceSelectionMode.Only, Ids = [repository] });
        var issuer = await world.StartIssuerAsync(); using var protocol = issuer.Client();
        var tokens = await OAuthClient.AssertionAsync(protocol, created.ClientId, key.Assertion(created.ClientId), proofKey: proof);
        Assert.True(tokens.Succeeded, tokens.Error);
        var api = await StartAsync(world, f, true, new()); using var client = proof.Client(api, tokens.AccessToken!);
        var connection = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(actor, connection.ActorId); Assert.Equal(created.ClientConnectionId, connection.ClientConnectionId);
        Assert.Equal(Api.ConnectionSelectionMode.Only, connection.RepositorySelection.Mode); Assert.Equal(1, connection.RepositorySelection.Count);
        var repositories = (await client.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories?limit=1", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(repository.ToString(), Assert.Single(repositories.Repositories).RepositoryId); Assert.Null(repositories.NextCursor);
        var page = await PostAsync<Api.CodeSearchPage>(client, "search", Search());
        Assert.Equal(1, page.Scope!.IncludedCount);
        Assert.All(f.First.Requests.Concat(f.Second.Requests), request => Assert.Equal([(ulong)repository], request.Scope.RepositoryIds));
    }

    [Fact]
    public async Task A_connection_without_code_read_is_denied_repository_operations()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync();
        var issued = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, scope: "corfedo:ai:invoke offline_access");
        var api = await StartAsync(world, f, true, new());
        using var client = api.Client();
        client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        var connection = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Empty(connection.Permissions.Repository);
        using (var unlisted = await client.GetAsync("/api/v1/repositories", TestContext.Current.CancellationToken))
            await ErrorAsync(unlisted, HttpStatusCode.Forbidden, "permission_denied");
        var before = f.First.Requests.Count + f.Second.Requests.Count;
        using var denied = await client.PostAsJsonAsync("/api/v1/search", Search(), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken);
        await ErrorAsync(denied, HttpStatusCode.Forbidden, "permission_denied");
        Assert.Equal(before, f.First.Requests.Count + f.Second.Requests.Count);
    }

    [Fact]
    public async Task Every_route_requires_admission_and_strict_inputs_do_not_reach_gateway()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync();
        await world.RegisterClientAsync("mcp-native");
        var issuer = await world.StartIssuerAsync(); var issued = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var mcp = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, clientId: OAuthWorld.ClientId("mcp-native"), resource: OAuthWorld.McpUri.AbsoluteUri);
        var narrow = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        using var refreshClient = issuer.Client();
        var refresh = await OAuthClient.RefreshAsync(refreshClient, narrow.RefreshToken, scope: "corfedo:repositories:code:read");
        Assert.True(refresh.Succeeded, refresh.Error);
        var api = await StartAsync(world, f, true, new());
        string[] posts = ["scope/lookup", "search", "code/file", "code/tree", "code/symbols", "code/chunks", "symbols/lookup", "completions"];
        using var anonymous = api.Client();
        anonymous.DefaultRequestHeaders.ExpectContinue = true;
        foreach (var path in new[] { "connection", "repositories" }.Concat(posts))
        {
            using var response = posts.Contains(path)
                ? await anonymous.PostAsJsonAsync("/api/v1/" + path, new { }, cancellationToken: TestContext.Current.CancellationToken) : await anonymous.GetAsync("/api/v1/" + path, TestContext.Current.CancellationToken);
            await ErrorAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
            Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());
        }
        using (var response = await anonymous.PostAsync("/api/v1/search", new StringContent("{}", Encoding.UTF8, "text/plain"), TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
        using (var response = await anonymous.PostAsync("/api/v1/search", new StringContent(new string(' ', 256 * 1024 + 1), Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
        foreach (var token in new[] { mcp.AccessToken, "upstream-token", issued.AccessToken + "x" })
        {
            anonymous.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var response = await anonymous.PostAsJsonAsync("/api/v1/search", Search(), ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken);
            await ErrorAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
            Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString());
        }
        using var client = api.Client(); client.DefaultRequestHeaders.ExpectContinue = true; client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        f.Commands.Reset();
        foreach (var query in new[] { "tenantId=forged", "afterRepositoryId=1", "cursor=1", "limit=1&limit=2", "limit=101" })
        {
            using var response = await client.GetAsync("/api/v1/repositories?" + query, TestContext.Current.CancellationToken);
            await ErrorAsync(response, HttpStatusCode.BadRequest, "invalid_argument");
        }
        foreach (var json in new[]
        {
            "{\"query\":\"needle\",\"history\":1}",
            "{\"query\":null}",
            "{\"query\":\"needle\",\"mode\":0}",
            "{\"query\":{\"kind\":\"text\",\"text\":\"needle\"}}"
        })
        {
            using var response = await client.PostAsync("/api/v1/search", new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
            Assert.Equal("The request contains an invalid value.", (await ErrorAsync(response, HttpStatusCode.BadRequest, "invalid_argument")).Message);
        }
        Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests);
        // Rejected search text keeps the Gateway's message, which names the rewrite.
        using (var response = await client.PostAsJsonAsync("/api/v1/search", new Api.SearchCode { Query = "foo repo:x OR (bar baz)" }, ApiJson.Options,
            TestContext.Current.CancellationToken))
            Assert.Contains("as in repo:x a OR (b c)", (await ErrorAsync(response, HttpStatusCode.BadRequest, "invalid_argument")).Message);
        using (var response = await client.PostAsync("/api/v1/search", new StringContent("{}", Encoding.UTF8, "text/plain"), TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.UnsupportedMediaType, "invalid_argument");
        using (var response = await client.PostAsync("/api/v1/search", new StringContent(new string(' ', 256 * 1024 + 1), Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken))
            await ErrorAsync(response, HttpStatusCode.RequestEntityTooLarge, "invalid_argument");
        client.DefaultRequestHeaders.Authorization = new("Bearer", refresh.AccessToken);
        var info = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(["MetadataRead", "CodeRead"], info.Permissions.Repository); Assert.Empty(info.Permissions.Tenant);
        Assert.NotEmpty((await client.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories", ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken))!.Repositories);
        var empty = await PostAsync<Api.CodeSearchPage>(client, "search", Search() with { Scope = new() { Repositories = [] } });
        Assert.Equal(Api.CodeSearchStatus.Complete, empty.Status); Assert.Empty(empty.Results);
        Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests);
    }

    // The signed cursor uses stable connection identity; the helper never enters application admission or becomes an HTTP credential.
    private static InvocationAuthority Caller(OAuthWorld world, IssuedConnection credential, Api.ConnectionInfo connection) => new()
    { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = connection.ClientConnectionId, Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), TenantId = connection.TenantId, ActorId = connection.ActorId, Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Api, Origin = InvocationChannel.Api } };
}
