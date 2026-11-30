using Corfedo.Testing.Transport;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Features.Tests.Sources.Forge;

[Trait("Category", "Integration")]
public sealed class GitHubForgeTests
{
    [Fact]
    public async Task App_token_is_signed_short_lived_repository_scoped_and_redacted()
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates();
        string? path = null, authorization = null, version = null, body = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            path = context.Request.Path; authorization = context.Request.Headers.Authorization; version = context.Request.Headers["X-GitHub-Api-Version"];
            using var reader = new StreamReader(context.Request.Body); body = await reader.ReadToEndAsync();
            context.Response.StatusCode = 201;
            await context.Response.WriteAsJsonAsync(TokenResponse());
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        var client = Client(http, server.Address);
        var credential = Credential(key);
        var result = await client.IssueTokenAsync("https://forge.example", credential, [42], CancellationToken.None);
        Assert.Equal("/api/v3/app/installations/99/access_tokens", path);
        Assert.Equal(GitHubForgeClient.ApiVersion, version);
        using var request = JsonDocument.Parse(body!);
        Assert.Equal(42, request.RootElement.GetProperty("repository_ids")[0].GetInt64());
        Assert.Equal("read", request.RootElement.GetProperty("permissions").GetProperty("contents").GetString());
        var jwt = authorization![7..].Split('.');
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), Decode(jwt[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var claims = JsonDocument.Parse(Decode(jwt[1]));
        Assert.Equal("123", claims.RootElement.GetProperty("iss").GetString());
        Assert.InRange(claims.RootElement.GetProperty("exp").GetInt64() - claims.RootElement.GetProperty("iat").GetInt64(), 359, 361);
        Assert.Equal([42L], result.RepositoryIds);
        Assert.DoesNotContain(result.Value, result.ToString());
        Assert.DoesNotContain("PRIVATE KEY", credential.ToString());
    }

    [Fact]
    public async Task Discovery_token_requests_only_metadata_and_no_repository_names()
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates(); string? body = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body); body = await reader.ReadToEndAsync();
            context.Response.StatusCode = 201;
            await context.Response.WriteAsJsonAsync(new { token = "ghs_metadata_token", expires_at = DateTimeOffset.UtcNow.AddHours(1),
                permissions = new { metadata = "read" } });
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        var token = await Client(http, server.Address).IssueTokenAsync("https://forge.example", Credential(key), [], CancellationToken.None);
        Assert.Empty(token.RepositoryIds);
        using var request = JsonDocument.Parse(body!);
        Assert.False(request.RootElement.TryGetProperty("repositories", out _));
        Assert.False(request.RootElement.TryGetProperty("repository_ids", out _));
        Assert.Single(request.RootElement.GetProperty("permissions").EnumerateObject());
    }

    // A host clock a day apart from the forge's accepts the token and keeps the forge's expiry instant.
    [Theory]
    [InlineData(-24)]
    [InlineData(24)]
    public async Task Token_expiry_follows_the_forge_clock_on_a_skewed_host(int skewHours)
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates();
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        { context.Response.StatusCode = 201; await context.Response.WriteAsJsonAsync(TokenResponse()); }));
        using var http = new HttpClient(certificates.HttpHandler());
        var before = DateTimeOffset.UtcNow;
        var token = await Client(http, server.Address, new OffsetTime(TimeSpan.FromHours(skewHours)))
            .IssueTokenAsync("https://forge.example", Credential(key), [42], CancellationToken.None);
        Assert.InRange(token.ExpiresAt, before.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("unbounded-expiry")]
    [InlineData("write")]
    [InlineData("extra-permission")]
    [InlineData("other-repository")]
    [InlineData("no-repositories")]
    [InlineData("invalid-token")]
    public async Task Invalid_scoped_token_response_is_rejected_without_exposing_provider_body(string failure)
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates();
        var body = TokenResponse();
        switch (failure)
        {
            case "expired": body["expires_at"] = DateTimeOffset.UtcNow.AddMinutes(1); break;
            case "unbounded-expiry": body["expires_at"] = DateTimeOffset.UtcNow.AddDays(1); break;
            case "write": body["permissions"] = new { contents = "write", metadata = "read" }; break;
            case "extra-permission": body["permissions"] = new { contents = "read", metadata = "read", issues = "read" }; break;
            case "other-repository": body["repositories"] = new[] { new { id = 43 } }; break;
            case "no-repositories": body.Remove("repositories"); break;
            case "invalid-token": body["token"] = "provider-secret\r\nheader"; break;
        }
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        { context.Response.StatusCode = 201; await context.Response.WriteAsJsonAsync(body); }));
        using var http = new HttpClient(certificates.HttpHandler());
        var error = await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address)
            .IssueTokenAsync("https://forge.example", Credential(key), [42], CancellationToken.None));
        Assert.Equal(ForgeErrorCategory.InvalidResponse, error.Category); Assert.Equal(FailureCode.Unavailable, error.Failure.Code);
        Assert.DoesNotContain("provider-secret", error.ToString());
    }

    [Fact]
    public async Task Discovery_is_one_bounded_page_and_does_not_follow_untrusted_pagination_urls()
    {
        using var certificates = new TestCertificates(); int calls = 0; string? query = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            Interlocked.Increment(ref calls); query = context.Request.QueryString.Value;
            context.Response.Headers.Link = "<https://untrusted.invalid/exfiltrate>; rel=\"next\"";
            await context.Response.WriteAsJsonAsync(new { total_count = 201, repositories = Enumerable.Range(1, 100).Select(x => Repository(x)) });
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        var result = await Client(http, server.Address).ListAsync("https://forge.example", Token, GitHubListing.Installation, null, 2, CancellationToken.None);
        Assert.Equal("?per_page=100&page=2", query); Assert.Equal(1, calls); Assert.True(result.HasMore); Assert.Equal(100, result.Repositories.Count);
        Assert.Equal("org/repository1", result.Repositories[0].FullName);
    }

    [Theory]
    [InlineData("foreign-clone")]
    [InlineData("credential-clone")]
    [InlineData("invalid-name")]
    [InlineData("invalid-node-id")]
    [InlineData("duplicate")]
    [InlineData("too-many")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    public async Task Untrusted_discovery_response_is_rejected(string failure)
    {
        using var certificates = new TestCertificates();
        var repo = Repository(42);
        if (failure == "foreign-clone") repo["clone_url"] = "https://foreign.invalid/org/repository42.git";
        if (failure == "credential-clone") repo["clone_url"] = "https://provider-secret@forge.example/org/repository42.git";
        if (failure == "invalid-name") repo["full_name"] = "../repository";
        if (failure == "invalid-node-id") repo["node_id"] = "R_42\r\n";
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            if (failure == "malformed") { await context.Response.WriteAsync("{invalid provider-secret}"); return; }
            if (failure == "oversized")
            {
                await context.Response.StartAsync();
                await context.Response.WriteAsync(new string('x', ForgeHttp.MaximumResponseBytes + 1)); return;
            }
            await context.Response.WriteAsJsonAsync(new { total_count = 1000, repositories = Enumerable.Repeat(repo, failure == "too-many" ? 101 : failure == "duplicate" ? 2 : 1) });
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        var error = await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address)
            .ListAsync("https://forge.example", Token, GitHubListing.Installation, null, 1, CancellationToken.None));
        Assert.Equal(ForgeErrorCategory.InvalidResponse, error.Category); Assert.Equal(FailureCode.Unavailable, error.Failure.Code);
        Assert.DoesNotContain("provider-secret", error.ToString());
    }

    [Theory]
    [InlineData(302, null, FailureCode.Unavailable, ForgeErrorCategory.InvalidResponse)]
    [InlineData(400, null, FailureCode.Unavailable, ForgeErrorCategory.InvalidResponse)]
    [InlineData(401, null, FailureCode.PermissionDenied, ForgeErrorCategory.CredentialRejected)]
    [InlineData(403, null, FailureCode.PermissionDenied, ForgeErrorCategory.InsufficientAccess)]
    [InlineData(403, "0", FailureCode.Unavailable, ForgeErrorCategory.RateLimited)]
    [InlineData(404, null, FailureCode.PermissionDenied, ForgeErrorCategory.NotFound)]
    [InlineData(422, null, FailureCode.PermissionDenied, ForgeErrorCategory.NotFound)]
    [InlineData(429, null, FailureCode.Unavailable, ForgeErrorCategory.RateLimited)]
    [InlineData(500, null, FailureCode.Unavailable, ForgeErrorCategory.Unreachable)]
    public async Task Redirects_and_provider_errors_are_classified_and_not_followed_or_reflected(int status, string? remaining, FailureCode code, ForgeErrorCategory category)
    {
        using var certificates = new TestCertificates(); int calls = 0;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            Interlocked.Increment(ref calls); context.Response.StatusCode = status; context.Response.Headers.Location = "/redirected";
            if (remaining is not null) context.Response.Headers["x-ratelimit-remaining"] = remaining;
            await context.Response.WriteAsync("provider-secret error details");
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        var error = await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address)
            .ListAsync("https://forge.example", Token, GitHubListing.Installation, null, 1, CancellationToken.None));
        Assert.Equal(category, error.Category); Assert.Equal(code, error.Failure.Code); Assert.Equal(1, calls);
        Assert.DoesNotContain("provider-secret", error.ToString());
    }

    // A 403 with allowance left and no Retry-After that names a secondary limit is a rate limit, not missing access, and blocks the
    // budget scope for a minute; the blocking observation keeps the reported allowance.
    [Fact]
    public async Task A_secondary_limit_named_only_by_its_message_blocks_the_budget_scope()
    {
        using var certificates = new TestCertificates();
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            context.Response.StatusCode = 403;
            context.Response.Headers["x-ratelimit-remaining"] = "4000"; context.Response.Headers["x-ratelimit-limit"] = "5000";
            await context.Response.WriteAsync("""{"message":"You have exceeded a secondary rate limit. Please wait a few minutes before you try again."}""");
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        using var limits = ForgeLimitScope.Begin();
        var error = await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address)
            .ListAsync("https://forge.example", Token, GitHubListing.Installation, null, 1, CancellationToken.None));
        Assert.Equal((ForgeErrorCategory.RateLimited, FailureCode.Unavailable), (error.Category, error.Failure.Code));
        var blocked = Assert.Single(limits.Observations, x => x.BlockedUntil is not null);
        Assert.Equal(("core", 4000L, 5000L), (blocked.Bucket, blocked.Remaining!.Value, blocked.Limit!.Value));
        Assert.Equal(DateTimeOffset.UtcNow.AddMinutes(1), blocked.BlockedUntil!.Value, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Caller_cancellation_interrupts_response_body_read()
    {
        using var certificates = new TestCertificates(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            await context.Response.StartAsync(); started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); } catch (OperationCanceledException) { }
        }));
        using var http = new HttpClient(certificates.HttpHandler()); using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = Client(http, server.Address).ListAsync("https://forge.example", Token, GitHubListing.Installation, null, 1, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    [Fact]
    public async Task Repository_lookup_uses_stable_id_and_checks_returned_identity()
    {
        using var certificates = new TestCertificates(); string? path = null, nextGlobalId = null; int id = 42;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            path = context.Request.Path; nextGlobalId = context.Request.Headers[GitHubForgeClient.NextGlobalIdHeader];
            await context.Response.WriteAsJsonAsync(Repository(id));
        }));
        using var http = new HttpClient(certificates.HttpHandler()); var client = Client(http, server.Address);
        var repository = await client.GetRepositoryAsync("https://forge.example", Token, 42L, CancellationToken.None);
        Assert.Equal("/api/v3/repositories/42", path); Assert.Equal(42, repository.ExternalRepositoryId);
        // The node ID is stored as GitHub returns it, in the format the header asks for.
        Assert.Equal(("1", "R_42", "R_42"), (nextGlobalId, repository.GlobalId, GitHubForgeClient.Map(repository).ExternalGlobalId));
        id = 43;
        Assert.Equal(ForgeErrorCategory.InvalidResponse, (await Assert.ThrowsAsync<ForgeFailure>(() => client.GetRepositoryAsync(
            "https://forge.example", Token, 42L, CancellationToken.None))).Category);
    }

    // A renamed or transferred repository answers its old name with a 301 to its ID address on the API base (here an Enterprise-style
    // /api/v3/ base); the repository is read by that ID under its current name, with the token sent only to the configured API base.
    [Fact]
    public async Task A_moved_repository_is_read_by_the_id_its_redirect_names()
    {
        using var certificates = new TestCertificates(); var requests = new List<(string Path, string? Authorization)>();
        Uri? address = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            lock (requests) requests.Add((context.Request.Path + context.Request.QueryString, context.Request.Headers.Authorization));
            if (context.Request.Path == "/api/v3/repos/facebook/fresco")
            {
                context.Response.StatusCode = 301; context.Response.Headers.Location = new Uri(address!, "/api/v3/repositories/42").AbsoluteUri; return;
            }
            var moved = Repository(42); moved["full_name"] = "meta/fresco"; moved["clone_url"] = "https://forge.example/meta/fresco.git";
            await context.Response.WriteAsJsonAsync(moved);
        }));
        address = server.Address;
        using var http = new HttpClient(certificates.HttpHandler());
        var repository = await Client(http, server.Address).GetRepositoryAsync("https://forge.example", Token, "facebook/fresco", CancellationToken.None);
        Assert.Equal((42L, "meta/fresco", "https://forge.example/meta/fresco.git"), (repository.ExternalRepositoryId, repository.FullName, repository.CloneUrl));
        Assert.Equal([("/api/v3/repos/facebook/fresco", "Bearer " + Token), ("/api/v3/repositories/42", "Bearer " + Token)], requests);
    }

    // Only a 301 to exactly {API base}repositories/{positive ID} is a move; anything else is an invalid response and is not followed.
    [Theory]
    [InlineData(301, "https://other.example/api/v3/repositories/42")] [InlineData(301, "http://{authority}/api/v3/repositories/42")]
    [InlineData(301, "https://{host}:1/api/v3/repositories/42")] [InlineData(301, "https://user@{authority}/api/v3/repositories/42")]
    [InlineData(301, "{base}repos/meta/fresco")] [InlineData(301, "https://{authority}/repositories/42")]
    [InlineData(301, "{base}repositories/42?token=1")] [InlineData(301, "{base}repositories/42#top")] [InlineData(301, "{base}repositories/42/")]
    [InlineData(301, "{base}repositories/0")] [InlineData(301, "{base}repositories/-42")] [InlineData(301, "{base}repositories/+42")]
    [InlineData(301, "{base}repositories/99999999999999999999")] [InlineData(301, "/api/v3/repositories/42")] [InlineData(301, null)]
    [InlineData(302, "{base}repositories/42")] [InlineData(307, "{base}repositories/42")]
    public async Task Other_redirects_of_a_repository_lookup_are_invalid_responses_and_not_followed(int status, string? location)
    {
        using var certificates = new TestCertificates(); int calls = 0; Uri? address = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            Interlocked.Increment(ref calls);
            if (context.Request.Path != "/api/v3/repos/facebook/fresco") { await context.Response.WriteAsJsonAsync(Repository(42)); return; }
            context.Response.StatusCode = status;
            if (location is not null)
                context.Response.Headers.Location = location.Replace("{base}", new Uri(address!, "/api/v3/").AbsoluteUri, StringComparison.Ordinal)
                    .Replace("{authority}", address!.Authority, StringComparison.Ordinal).Replace("{host}", address.Host, StringComparison.Ordinal);
        }));
        address = server.Address;
        using var http = new HttpClient(certificates.HttpHandler());
        var error = await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address)
            .GetRepositoryAsync("https://forge.example", Token, "facebook/fresco", CancellationToken.None));
        Assert.Equal(ForgeErrorCategory.InvalidResponse, error.Category); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_moved_repository_must_answer_with_the_id_its_redirect_names()
    {
        using var certificates = new TestCertificates(); Uri? address = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            if (context.Request.Path == "/api/v3/repos/facebook/fresco")
            {
                context.Response.StatusCode = 301; context.Response.Headers.Location = new Uri(address!, "/api/v3/repositories/42").AbsoluteUri; return;
            }
            await context.Response.WriteAsJsonAsync(Repository(43));
        }));
        address = server.Address;
        using var http = new HttpClient(certificates.HttpHandler());
        Assert.Equal(ForgeErrorCategory.InvalidResponse, (await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address)
            .GetRepositoryAsync("https://forge.example", Token, "facebook/fresco", CancellationToken.None))).Category);
    }

    // Internal repositories are private to outside readers; without "visibility" the "private" flag decides; unknown values are rejected.
    [Theory]
    [InlineData("public", false, true, RepositoryVisibility.Public)] [InlineData("private", true, false, RepositoryVisibility.Private)]
    [InlineData("internal", true, false, RepositoryVisibility.Private)] [InlineData(null, false, false, RepositoryVisibility.Public)]
    [InlineData(null, true, true, RepositoryVisibility.Private)] [InlineData("secret", true, false, null)]
    public async Task Repository_metadata_maps_fork_and_visibility(string? visibility, bool isPrivate, bool fork, RepositoryVisibility? expected)
    {
        using var certificates = new TestCertificates();
        var body = Repository(42); body["fork"] = fork; body["private"] = isPrivate;
        if (visibility is null) body.Remove("visibility"); else body["visibility"] = visibility;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(context => context.Response.WriteAsJsonAsync(body)));
        using var http = new HttpClient(certificates.HttpHandler());
        var read = Client(http, server.Address).GetRepositoryAsync("https://forge.example", Token, 42L, CancellationToken.None);
        if (expected is null) { Assert.Equal(ForgeErrorCategory.InvalidResponse, (await Assert.ThrowsAsync<ForgeFailure>(() => read)).Category); return; }
        var repository = await read;
        Assert.Equal((fork, expected.Value), (repository.Fork, repository.Visibility));
    }

    [Fact]
    public void Origins_and_private_keys_are_validated_before_network_access()
    {
        Assert.Throws<ArgumentException>(() => new ForgeOrigin(ForgeProvider.GitHub, "http://forge.example", "https://forge.example/api/v3/"));
        Assert.Throws<ArgumentException>(() => new ForgeOrigin(ForgeProvider.GitHub, "https://forge.example/path", "https://forge.example/api/v3/"));
        Assert.Throws<ArgumentException>(() => new ForgeOrigin(ForgeProvider.GitHub, "https://forge.example", "https://secret@forge.example/api/v3/"));
        Assert.Throws<OperationFailure>(() => new ForgeOrigins().Get(ForgeProvider.GitHub, "https://127.0.0.1"));
        using var key = RSA.Create(2048);
        Assert.Throws<OperationFailure>(() => (Credential(key) with { PrivateKeyPem = key.ExportSubjectPublicKeyInfoPem() }).Validate());
    }

    // One GraphQL query resolves the batch: selectors and global IDs are variables, each alias is checked like a REST payload, and
    // each repository gets its own outcome. A request with an invalid selector is not queried. The query spends the graphql bucket.
    [Fact]
    public async Task A_graphql_batch_resolves_each_repository_with_its_own_outcome()
    {
        using var certificates = new TestCertificates(); string? path = null, nextGlobalId = null; JsonDocument? request = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            path = context.Request.Path; nextGlobalId = context.Request.Headers[GitHubForgeClient.NextGlobalIdHeader];
            context.Request.EnableBuffering();
            request = await JsonDocument.ParseAsync(context.Request.Body); context.Request.Body.Position = 0;
            context.Response.Headers["x-ratelimit-resource"] = "graphql"; context.Response.Headers["x-ratelimit-remaining"] = "4999";
            context.Response.Headers["x-ratelimit-limit"] = "5000";
            await AnswerAsync(context, (id, _) => id switch
            {
                "R_1" => new(Node(1)), "R_2" => new(null, "NOT_FOUND"), "R_3" => new(Node(3, oid: null), "FORBIDDEN", "object"),
                "R_4" => new(Node(4, disabled: true)), "R_5" => new(Node(5, oid: null, empty: true)), "R_6" => new(Node(6, oid: null)),
                "R_7" => new(Node(7) with { DatabaseId = 70 }), "R_8" => new(Node(8) with { Url = "https://foreign.invalid/org/repository8" }),
                _ => new(Node(9) with { Visibility = "INTERNAL" })
            });
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        using var limits = ForgeLimitScope.Begin();
        var requests = Enumerable.Range(1, 9).Select(id => Request(id, id == 6 ? "refs/heads/missing" : "HEAD")).Append(Request(10, "main")).ToArray();
        var results = await Client(http, server.Address).ResolveRevisionsAsync("https://forge.example", Token, requests, CancellationToken.None);
        Assert.Equal(("/api/graphql", "1"), (path, nextGlobalId));
        var variables = request!.RootElement.GetProperty("variables");
        Assert.Equal(("R_1", "HEAD^{commit}", "refs/heads/missing^{commit}"), (variables.GetProperty("i0").GetString(), variables.GetProperty("e0").GetString(),
            variables.GetProperty("e5").GetString()));
        Assert.False(variables.TryGetProperty("i9", out _));
        Assert.DoesNotContain("refs/heads", request.RootElement.GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Equal(requests.Select(x => x.Repository), results.Select(x => x.Repository));
        var revision = results[0].Revision!;
        Assert.Equal((Commit, "org/repository1", "https://forge.example/org/repository1.git", "R_1", RepositoryVisibility.Public),
            (revision.Commit, revision.Repository.Name, revision.Repository.CloneUrl, revision.Repository.ExternalGlobalId, revision.Repository.Visibility));
        Assert.Equal([ForgeErrorCategory.NotFound, ForgeErrorCategory.InsufficientAccess], results.Skip(1).Take(2).Select(x => x.Failure!.Value));
        Assert.Equal((true, true), (results[3].Disabled, results[4].Empty));
        Assert.Equal([ForgeErrorCategory.NotFound, ForgeErrorCategory.InvalidResponse, ForgeErrorCategory.InvalidResponse],
            results.Skip(5).Take(3).Select(x => x.Failure!.Value));
        Assert.Equal(RepositoryVisibility.Private, results[8].Revision!.Repository.Visibility);
        // Only a node the forge does not find is missing; a missing ref is not.
        Assert.Equal([true, false, false], new[] { results[1], results[2], results[5] }.Select(x => x.Missing));
        Assert.Equal(ForgeErrorCategory.NotFound, results[9].Failure);
        var observed = Assert.Single(limits.Observations);
        Assert.Equal(("graphql", 4999L), (observed.Bucket, observed.Remaining!.Value));
    }

    // Failures of the query itself fail the batch: a rejected credential, an exhausted limit (recorded on the graphql bucket) or a
    // secondary limit (which blocks the budget scope), and any answer other than per-repository NOT_FOUND or FORBIDDEN errors.
    [Theory]
    [InlineData(401, null, null, ForgeErrorCategory.CredentialRejected)]
    [InlineData(403, null, "secondary", ForgeErrorCategory.RateLimited)]
    [InlineData(200, "RATE_LIMITED", "0", ForgeErrorCategory.RateLimited)]
    [InlineData(200, "RATE_LIMITED", "100", ForgeErrorCategory.RateLimited)]
    [InlineData(200, "MAX_NODE_LIMIT_EXCEEDED", null, ForgeErrorCategory.InvalidResponse)]
    [InlineData(200, "untyped", null, ForgeErrorCategory.InvalidResponse)]
    [InlineData(200, "no-data", null, ForgeErrorCategory.InvalidResponse)]
    public async Task Graphql_query_failures_fail_the_batch(int status, string? error, string? remaining, ForgeErrorCategory expected)
    {
        using var certificates = new TestCertificates(); var reset = DateTimeOffset.UtcNow.AddMinutes(30);
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            context.Response.StatusCode = status; context.Response.Headers["x-ratelimit-resource"] = "graphql";
            context.Response.Headers["x-ratelimit-limit"] = "5000"; context.Response.Headers["x-ratelimit-reset"] = reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (remaining is not null) context.Response.Headers["x-ratelimit-remaining"] = remaining == "secondary" ? "4000" : remaining;
            await context.Response.WriteAsync(error switch
            {
                null when remaining == "secondary" => """{"message":"You have exceeded a secondary rate limit."}""",
                null => "{}",
                "untyped" => """{"errors":[{"message":"Parse error on \"provider-secret\""}]}""",
                "no-data" => """{"data":null}""",
                _ => $$"""{"data":{"r0":null},"errors":[{"type":"{{error}}","message":"provider-secret"}]}"""
            });
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        using var limits = ForgeLimitScope.Begin();
        var failure = await Assert.ThrowsAsync<ForgeFailure>(() => Client(http, server.Address).ResolveRevisionsAsync("https://forge.example", Token, [Request(1)], CancellationToken.None));
        Assert.Equal(expected, failure.Category); Assert.DoesNotContain("provider-secret", failure.ToString());
        if (expected != ForgeErrorCategory.RateLimited) return;
        Assert.All(limits.Observations, x => Assert.Equal("graphql", x.Bucket));
        if (remaining == "0")
        {
            // An exhausted allowance is the bucket's numbers only; it does not block the scope.
            var exhausted = Assert.Single(limits.Observations);
            Assert.Equal((0L, reset.ToUnixTimeSeconds(), (DateTimeOffset?)null), (exhausted.Remaining!.Value, exhausted.ResetAt!.Value.ToUnixTimeSeconds(), exhausted.BlockedUntil));
            return;
        }
        var blocked = Assert.Single(limits.Observations, x => x.BlockedUntil is not null);
        Assert.Equal(DateTimeOffset.UtcNow.AddMinutes(1), blocked.BlockedUntil!.Value, TimeSpan.FromSeconds(10));
    }

    // A token connection resolves in queries of 50, starting the next only while the caller allows it; a rejected credential is reported
    // for the rest without calling, and a repository without a global ID is resolved alone through REST.
    [Fact]
    public async Task Token_connections_resolve_in_batches_of_fifty_and_honour_proceed()
    {
        using var certificates = new TestCertificates(); var sizes = new List<int>(); var rest = new List<string>(); var reject = false;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            if (context.Request.Path == "/api/graphql")
            {
                lock (sizes) { if (reject && sizes.Count > 0) { context.Response.StatusCode = 401; return; } }
                await AnswerAsync(context, (id, _) => new(Node(int.Parse(id[2..], System.Globalization.CultureInfo.InvariantCulture))), size => { lock (sizes) sizes.Add(size); });
                return;
            }
            lock (rest) rest.Add(context.Request.Path!);
            if (context.Request.Path.Value!.Contains("/commits/", StringComparison.Ordinal)) await context.Response.WriteAsync(Commit);
            else await context.Response.WriteAsJsonAsync(Repository(500));
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        IForgeAdapter adapter = new GitHubTokenAdapter(Client(http, server.Address));
        var credential = new GitHubTokenCredential { Token = Token };
        var requests = Enumerable.Range(1, 120).Select(id => Request(id)).ToArray();
        requests[100] = new() { Repository = new() { ExternalRepositoryId = "500", Name = "org/repository500" }, Reference = "HEAD" };
        var first = await adapter.ResolveRevisionsAsync("https://forge.example", credential, requests, RevisionResolution.GraphQL, () => false, CancellationToken.None);
        Assert.Equal((50, 1), (first.Count, sizes.Count));
        sizes.Clear();
        var all = await adapter.ResolveRevisionsAsync("https://forge.example", credential, requests, RevisionResolution.GraphQL, () => true, CancellationToken.None);
        Assert.Equal([50, 50, 19], sizes);
        Assert.All(all, x => Assert.Equal(Commit, x.Revision!.Commit));
        Assert.Equal(("org/repository500", "R_500"), (all[100].Revision!.Repository.Name, all[100].Revision!.Repository.ExternalGlobalId));
        Assert.Equal(["/api/v3/repositories/500", "/api/v3/repos/org/repository500/commits/HEAD", "/api/v3/repositories/500"], rest);
        sizes.Clear(); reject = true; rest.Clear();
        var rejected = await adapter.ResolveRevisionsAsync("https://forge.example", credential, requests, RevisionResolution.GraphQL, () => true, CancellationToken.None);
        Assert.Equal(120, rejected.Count);
        Assert.All(rejected.Take(50), x => Assert.NotNull(x.Revision));
        Assert.All(rejected.Skip(50), x => Assert.Equal(ForgeErrorCategory.CredentialRejected, x.Failure));
        Assert.Empty(rest);
    }

    // An App batch uses one token that reads only its repositories stored as private; a batch of public repositories uses a metadata
    // token. A public repository that is not found is resolved again alone with its own token; a 422 for the batch token resolves the
    // batch with a token per repository, which reports the repository outside the installation alone.
    [Fact]
    public async Task App_batches_use_one_token_scoped_to_their_private_repositories()
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates();
        var tokens = new List<string>(); var queries = new List<string?>(); int[] outside = [4];
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            var path = context.Request.Path.Value!;
            if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                lock (tokens) tokens.Add(body.RootElement.GetRawText());
                var ids = body.RootElement.TryGetProperty("repository_ids", out var listed) ? listed.EnumerateArray().Select(x => x.GetInt64()).ToArray() : [];
                if (ids.Any(x => outside.Contains((int)x))) { context.Response.StatusCode = 422; return; }
                context.Response.StatusCode = 201;
                await context.Response.WriteAsJsonAsync(ids.Length == 0
                    ? new Dictionary<string, object> { ["token"] = "ghs_metadata", ["expires_at"] = DateTimeOffset.UtcNow.AddHours(1), ["permissions"] = new { metadata = "read" } }
                    : new Dictionary<string, object> { ["token"] = "ghs_" + string.Join('_', ids), ["expires_at"] = DateTimeOffset.UtcNow.AddHours(1),
                        ["permissions"] = new { contents = "read", metadata = "read" }, ["repositories"] = ids.Select(x => new { id = x }) });
                return;
            }
            if (path == "/api/graphql")
            {
                lock (queries) queries.Add(context.Request.Headers.Authorization);
                // Repository 3 became private, so a token that does not list it does not find it.
                await AnswerAsync(context, (id, _) => id == "R_3" ? new(null, "NOT_FOUND") : new(Node(int.Parse(id[2..], System.Globalization.CultureInfo.InvariantCulture))));
                return;
            }
            if (path.Contains("/commits/", StringComparison.Ordinal)) { await context.Response.WriteAsync(Commit); return; }
            await context.Response.WriteAsJsonAsync(Repository(int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture)));
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        IForgeAdapter adapter = new GitHubAppAdapter(Client(http, server.Address));
        var credential = Credential(key);
        var results = await adapter.ResolveRevisionsAsync("https://forge.example", credential,
            [Request(1), Request(2, visibility: RepositoryVisibility.Public), Request(3, visibility: RepositoryVisibility.Public)], RevisionResolution.GraphQL, () => true, CancellationToken.None);
        Assert.All(results, x => Assert.Equal(Commit, x.Revision!.Commit));
        Assert.Equal(RepositoryVisibility.Private, results[2].Revision!.Repository.Visibility);
        Assert.Equal(["Bearer ghs_1"], queries);
        Assert.Equal(["""{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[1]}""",
            """{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[3]}"""], tokens);
        tokens.Clear(); queries.Clear();
        await adapter.ResolveRevisionsAsync("https://forge.example", credential, [Request(2, visibility: RepositoryVisibility.Public)], RevisionResolution.GraphQL, () => true, CancellationToken.None);
        Assert.Equal(["""{"permissions":{"metadata":"read"}}"""], tokens); Assert.Equal(["Bearer ghs_metadata"], queries);
        tokens.Clear(); queries.Clear();
        var refused = await adapter.ResolveRevisionsAsync("https://forge.example", credential, [Request(1), Request(4)], RevisionResolution.GraphQL, () => true, CancellationToken.None);
        Assert.Equal(Commit, refused[0].Revision!.Commit); Assert.Equal(ForgeErrorCategory.NotFound, refused[1].Failure);
        Assert.Empty(queries);
        Assert.Equal(["""{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[1,4]}""",
            """{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[1]}""",
            """{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[4]}""", """{"permissions":{"metadata":"read"}}"""], tokens);
    }

    // A check resolves 50 repositories through GraphQL and the next one through REST: each request is admitted on its own bucket and
    // both are recorded. With core below the sync reserve the REST request is not sent and the 50 results are kept.
    [Theory]
    [InlineData(4000)]
    [InlineData(900)]
    public async Task An_app_check_admits_graphql_and_rest_each_on_its_own_bucket(long core)
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates();
        var reset = DateTimeOffset.UtcNow.AddMinutes(30); var rest = new List<string>();
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            var path = context.Request.Path.Value!;
            if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                var ids = body.RootElement.TryGetProperty("repository_ids", out var listed) ? listed.EnumerateArray().Select(x => x.GetInt64()).ToArray() : [];
                context.Response.StatusCode = 201;
                await context.Response.WriteAsJsonAsync(new Dictionary<string, object> { ["token"] = "ghs_batch", ["expires_at"] = DateTimeOffset.UtcNow.AddHours(1),
                    ["permissions"] = new { contents = "read", metadata = "read" }, ["repositories"] = ids.Select(x => new { id = x }) });
                return;
            }
            context.Response.Headers["x-ratelimit-limit"] = "5000"; context.Response.Headers["x-ratelimit-reset"] = reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (path == "/api/graphql")
            {
                context.Response.Headers["x-ratelimit-resource"] = "graphql"; context.Response.Headers["x-ratelimit-remaining"] = "4999";
                await AnswerAsync(context, (id, _) => new(Node(int.Parse(id[2..], System.Globalization.CultureInfo.InvariantCulture))));
                return;
            }
            lock (rest) rest.Add(path);
            context.Response.Headers["x-ratelimit-resource"] = "core"; context.Response.Headers["x-ratelimit-remaining"] = (core - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (path.Contains("/commits/", StringComparison.Ordinal)) await context.Response.WriteAsync(Commit);
            else await context.Response.WriteAsJsonAsync(Repository(500));
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        IForgeAdapter adapter = new GitHubAppAdapter(Client(http, server.Address));
        var requests = Enumerable.Range(1, 50).Select(id => Request(id)).Append(new() { Repository = new() { ExternalRepositoryId = "500", Name = "org/repository500" },
            Reference = "HEAD" }).ToArray();
        var budget = new ForgeBudget([new() { Bucket = "core", Remaining = core, Limit = 5000, ResetAt = reset, ObservedAt = DateTimeOffset.UtcNow.AddMinutes(-1) }],
            0.2, DateTimeOffset.UtcNow);
        using var limits = ForgeLimitScope.Begin(budget);
        var results = await adapter.ResolveRevisionsAsync("https://forge.example", Credential(key), requests, RevisionResolution.GraphQL, () => true, CancellationToken.None);
        Assert.Contains(limits.Observations, x => x is { Bucket: "graphql", Remaining: 4999 });
        if (core == 4000)
        {
            Assert.Equal(51, results.Count);
            Assert.Null(budget.Refusal);
            Assert.Contains(limits.Observations, x => x is { Bucket: "core", Remaining: 3999 });
            Assert.Equal(3, rest.Count);
            return;
        }
        Assert.Equal(50, results.Count);
        Assert.All(results, x => Assert.Equal(Commit, x.Revision!.Commit));
        Assert.Equal(("core", reset.ToUnixTimeSeconds()), (budget.Refusal!.Bucket, budget.Refusal.Until.ToUnixTimeSeconds()));
        Assert.Empty(rest);
        Assert.DoesNotContain(limits.Observations, x => x.Bucket == "core");
        Assert.Equal("graphql=1 none=2", limits.Requests);
    }

    // A bucket that crosses the reserve during a batch is refused at its next request: the budget takes every response.
    [Fact]
    public async Task A_bucket_that_crosses_the_reserve_during_a_batch_is_refused_at_its_next_request()
    {
        using var certificates = new TestCertificates(); var served = 0;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            var remaining = 1003 - Interlocked.Increment(ref served);
            context.Response.Headers["x-ratelimit-limit"] = "5000"; context.Response.Headers["x-ratelimit-remaining"] = remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers["x-ratelimit-reset"] = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            var path = context.Request.Path.Value!;
            if (path.Contains("/commits/", StringComparison.Ordinal)) await context.Response.WriteAsync(Commit);
            else await context.Response.WriteAsJsonAsync(Repository(int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture)));
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        IForgeAdapter adapter = new GitHubTokenAdapter(Client(http, server.Address));
        var requests = Enumerable.Range(1, 3).Select(id => new ForgeRevisionRequest { Repository = new() { ExternalRepositoryId = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Name = "org/repository" + id }, Reference = "HEAD" }).ToArray();
        var budget = new ForgeBudget([], 0.2, DateTimeOffset.UtcNow);
        using var limits = ForgeLimitScope.Begin(budget);
        var results = await adapter.ResolveRevisionsAsync("https://forge.example", new GitHubTokenCredential { Token = Token }, requests, RevisionResolution.GraphQL, () => true, CancellationToken.None);
        // Three requests per repository; the fourth response reports 999 of 5000, below the 20% reserve, so the fifth is not sent.
        Assert.Single(results);
        Assert.Equal(4, served);
        Assert.Equal("core", budget.Refusal!.Bucket);
    }

    // A connection test resolves HEAD of the token's first repository with the batch query. An answer records GraphQL; a self-hosted
    // server without the endpoint or whose schema lacks a field the query uses records REST. On github.com those answers, like a
    // malformed answer on any server, fail the test.
    [Theory]
    [InlineData("https://github.com", "answer", RevisionResolution.GraphQL)]
    [InlineData("https://github.example.com", "answer", RevisionResolution.GraphQL)]
    [InlineData("https://github.example.com", "missing", RevisionResolution.Rest)]
    [InlineData("https://github.example.com", "schema", RevisionResolution.Rest)]
    [InlineData("https://github.com", "missing", null)]
    [InlineData("https://github.com", "schema", null)]
    [InlineData("https://github.example.com", "malformed", null)]
    public async Task A_connection_test_records_the_resolution_path_its_probe_finds(string origin, string graphql, RevisionResolution? expected)
    {
        using var certificates = new TestCertificates(); string? probed = null;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            var path = context.Request.Path.Value!;
            if (path == "/api/v3/user") { await context.Response.WriteAsync("""{"login":"someone","id":7}"""); return; }
            if (path == "/api/v3/user/repos") { await context.Response.WriteAsJsonAsync(new[] { Repository(1, origin) }); return; }
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            probed = body.RootElement.GetProperty("variables").GetProperty("e0").GetString();
            if (graphql == "missing") { context.Response.StatusCode = 404; await context.Response.WriteAsync("""{"message":"Not Found"}"""); return; }
            if (graphql == "schema")
            {
                await context.Response.WriteAsync("""{"errors":[{"path":["query","r0","... on Repository","isEmpty"],"extensions":{"code":"undefinedField","typeName":"Repository","fieldName":"isEmpty"},"message":"Field 'isEmpty' doesn't exist on type 'Repository'"}]}""");
                return;
            }
            var node = new JsonObject { ["id"] = "R_1", ["databaseId"] = graphql == "malformed" ? 2 : 1, ["nameWithOwner"] = "org/repository1", ["url"] = origin + "/org/repository1",
                ["isArchived"] = false, ["isDisabled"] = false, ["isFork"] = false, ["visibility"] = "PRIVATE", ["isEmpty"] = false, ["object"] = new JsonObject { ["oid"] = Commit } };
            await context.Response.WriteAsync(new JsonObject { ["data"] = new JsonObject { ["r0"] = node } }.ToJsonString());
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        var check = new GitHubTokenAdapter(Client(http, server.Address)).TestAsync(origin, new GitHubTokenCredential { Token = Token }, CancellationToken.None);
        if (expected is null) Assert.Equal(ForgeErrorCategory.InvalidResponse, (await Assert.ThrowsAsync<ForgeFailure>(() => check)).Category);
        else Assert.Equal(expected, (await check).Resolution);
        Assert.Equal("HEAD^{commit}", probed);
    }

    // A token connection on a forge without a usable GraphQL API resolves each repository through REST.
    [Fact]
    public async Task Token_connections_resolve_through_rest_when_the_connection_records_it()
    {
        using var certificates = new TestCertificates(); var calls = new List<string>();
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            var path = context.Request.Path.Value!;
            lock (calls) calls.Add(path);
            if (path.Contains("/commits/", StringComparison.Ordinal)) await context.Response.WriteAsync(Commit);
            else await context.Response.WriteAsJsonAsync(Repository(int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture)));
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        IForgeAdapter adapter = new GitHubTokenAdapter(Client(http, server.Address));
        var results = await adapter.ResolveRevisionsAsync("https://forge.example", new GitHubTokenCredential { Token = Token }, [Request(1), Request(2)],
            RevisionResolution.Rest, () => true, CancellationToken.None);
        Assert.All(results, x => Assert.Equal(Commit, x.Revision!.Commit));
        Assert.Equal(["/api/v3/repositories/1", "/api/v3/repos/org/repository1/commits/HEAD", "/api/v3/repositories/1",
            "/api/v3/repositories/2", "/api/v3/repos/org/repository2/commits/HEAD", "/api/v3/repositories/2"], calls);
    }

    // An App connection resolving through REST keeps one token per batch: it reads the repositories stored as private, a public
    // repository through any token, and a public repository that became private is not found and is resolved again alone.
    [Fact]
    public async Task App_connections_resolve_through_rest_with_one_token_per_batch()
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates();
        var tokens = new List<string>(); var reads = new List<string>();
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            var path = context.Request.Path.Value!;
            if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                lock (tokens) tokens.Add(body.RootElement.GetRawText());
                var ids = body.RootElement.TryGetProperty("repository_ids", out var listed) ? listed.EnumerateArray().Select(x => x.GetInt64()).ToArray() : [];
                context.Response.StatusCode = 201;
                await context.Response.WriteAsJsonAsync(new Dictionary<string, object> { ["token"] = "ghs_" + string.Join('_', ids), ["expires_at"] = DateTimeOffset.UtcNow.AddHours(1),
                    ["permissions"] = new { contents = "read", metadata = "read" }, ["repositories"] = ids.Select(x => new { id = x }) });
                return;
            }
            Assert.NotEqual("/api/graphql", path);
            var id = path.Contains("/commits/", StringComparison.Ordinal) ? path.Split('/')[^3]["repository".Length..] : path.Split('/')[^1];
            lock (reads) reads.Add(id + " " + context.Request.Headers.Authorization);
            // Repository 3 became private, so only a token that lists it reads it.
            if (id == "3" && context.Request.Headers.Authorization != "Bearer ghs_3") { context.Response.StatusCode = 404; await context.Response.WriteAsync("{}"); return; }
            if (path.Contains("/commits/", StringComparison.Ordinal)) await context.Response.WriteAsync(Commit);
            else await context.Response.WriteAsJsonAsync(Repository(int.Parse(id, System.Globalization.CultureInfo.InvariantCulture)));
        }));
        using var http = new HttpClient(certificates.HttpHandler());
        IForgeAdapter adapter = new GitHubAppAdapter(Client(http, server.Address));
        var results = await adapter.ResolveRevisionsAsync("https://forge.example", Credential(key),
            [Request(1), Request(2, visibility: RepositoryVisibility.Public), Request(3, visibility: RepositoryVisibility.Public)], RevisionResolution.Rest, () => true, CancellationToken.None);
        Assert.All(results, x => Assert.Equal(Commit, x.Revision!.Commit));
        Assert.Equal(["""{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[1]}""",
            """{"permissions":{"contents":"read","metadata":"read"},"repository_ids":[3]}"""], tokens);
        Assert.Equal(["1 Bearer ghs_1", "1 Bearer ghs_1", "1 Bearer ghs_1", "2 Bearer ghs_1", "2 Bearer ghs_1", "2 Bearer ghs_1", "3 Bearer ghs_1",
            "3 Bearer ghs_3", "3 Bearer ghs_3", "3 Bearer ghs_3"], reads);
    }

    // A scope hard block refuses App JWT calls too: nothing is sent.
    [Fact]
    public async Task A_hard_block_refuses_app_token_minting()
    {
        using var key = RSA.Create(2048); using var certificates = new TestCertificates(); var served = 0;
        await using var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(context => { Interlocked.Increment(ref served); return Task.CompletedTask; }));
        using var http = new HttpClient(certificates.HttpHandler());
        var until = DateTimeOffset.UtcNow.AddMinutes(5);
        using var limits = ForgeLimitScope.Begin(new ForgeBudget([new() { Bucket = "core", BlockedUntil = until, ObservedAt = DateTimeOffset.UtcNow }], 0, DateTimeOffset.UtcNow));
        var refusal = await Assert.ThrowsAsync<ForgeBudgetRefusal>(() => new GitHubAppAdapter(Client(http, server.Address)).TestAsync("https://forge.example", Credential(key),
            CancellationToken.None));
        Assert.Equal(("none", until), (refusal.Bucket, refusal.Until));
        Assert.Equal(0, served);
        Assert.Equal("none", limits.Requests);
    }

    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private static ForgeRevisionRequest Request(int id, string reference = "HEAD", RepositoryVisibility visibility = RepositoryVisibility.Private) => new()
    {
        Repository = new() { ExternalRepositoryId = id.ToString(System.Globalization.CultureInfo.InvariantCulture), ExternalGlobalId = "R_" + id,
            Name = "org/repository" + id, Visibility = visibility },
        Reference = reference
    };
    private sealed record GraphNode(int DatabaseId, string Url, string Visibility, bool Disabled, bool Empty, string? Oid);
    private static GraphNode Node(int id, string? oid = Commit, bool disabled = false, bool empty = false) =>
        new(id, "https://forge.example/org/repository" + id, "PUBLIC", disabled, empty, oid);
    private sealed record GraphAnswer(GraphNode? Node, string? Error = null, string? ErrorField = null);
    // Answers a resolution query: alias r<n> from the answer for the ID and expression variables i<n> and e<n>.
    private static async Task AnswerAsync(HttpContext context, Func<string, string, GraphAnswer> answer, Action<int>? size = null)
    {
        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        var variables = body.RootElement.GetProperty("variables");
        var data = new JsonObject(); var errors = new JsonArray();
        var aliases = variables.EnumerateObject().Where(x => x.Name[0] == 'i').Select(x => x.Name[1..]).ToArray();
        size?.Invoke(aliases.Length);
        foreach (var n in aliases)
        {
            var result = answer(variables.GetProperty("i" + n).GetString()!, variables.GetProperty("e" + n).GetString()!);
            data["r" + n] = result.Node is not { } node ? null : new JsonObject
            {
                ["id"] = variables.GetProperty("i" + n).GetString(), ["databaseId"] = node.DatabaseId,
                ["nameWithOwner"] = node.Url["https://forge.example/".Length..], ["url"] = node.Url, ["isArchived"] = false, ["isDisabled"] = node.Disabled,
                ["isFork"] = false, ["visibility"] = node.Visibility, ["isEmpty"] = node.Empty, ["object"] = node.Oid is null ? null : new JsonObject { ["oid"] = node.Oid }
            };
            if (result.Error is not null)
                errors.Add(new JsonObject { ["type"] = result.Error, ["message"] = "provider-secret",
                    ["path"] = result.ErrorField is null ? new JsonArray("r" + n) : new JsonArray("r" + n, result.ErrorField) });
        }
        var response = new JsonObject { ["data"] = data };
        if (errors.Count > 0) response["errors"] = errors;
        await context.Response.WriteAsync(response.ToJsonString());
    }

    private static GitHubForgeClient Client(HttpClient http, Uri address, TimeProvider? time = null) => new(new ForgeHttp(http, new()),
        new ForgeOrigins((_, _) => new Uri(address, "/api/v3/").AbsoluteUri), time ?? TimeProvider.System);
    private static GitHubAppCredential Credential(RSA key) => new() { AppId = 123, InstallationId = 99, PrivateKeyPem = key.ExportPkcs8PrivateKeyPem() };
    private const string Token = "ghs_test_token";
    private static Dictionary<string, object> TokenResponse() => new() { ["token"] = "ghs_provider_secret", ["expires_at"] = DateTimeOffset.UtcNow.AddHours(1),
        ["permissions"] = new { contents = "read", metadata = "read" }, ["repositories"] = new[] { new { id = 42 } } };
    private static Dictionary<string, object> Repository(int id, string origin = "https://forge.example") => new() { ["id"] = id, ["node_id"] = "R_" + id,
        ["full_name"] = "org/repository" + id, ["clone_url"] = origin + "/org/repository" + id + ".git", ["archived"] = false, ["disabled"] = false, ["fork"] = false, ["visibility"] = "private" };
    private static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
}
