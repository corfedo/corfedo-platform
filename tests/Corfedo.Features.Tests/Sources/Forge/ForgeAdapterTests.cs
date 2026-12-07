using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Corfedo.Features.Tests.Sources.Forge;

// Contract tests against provider responses recorded from public, unauthenticated endpoints (Recorded/): api.github.com,
// gitlab.com, codeberg.org (Forgejo), api.bitbucket.org, a public Azure DevOps project and review.opendev.org (Gerrit).
[Trait("Category", "Integration")]
public sealed class ForgeAdapterTests
{
    [Fact]
    public async Task GitHub_token_lists_a_user_after_an_organization_miss_and_reports_token_expiry()
    {
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v3/orgs/octocat/repos?type=all&sort=full_name&per_page=100&page=1" => new(404, "{}"),
            "/api/v3/user" => new(200, """{"login":"someone","id":583231}""", Headers: new() { [GitHubForgeClient.ExpirationHeader] = "2026-12-31 00:00:00 -0700" }),
            "/api/v3/users/octocat/repos?type=owner&sort=full_name&per_page=100&page=1" => Recorded("github-user-repos.json") with { Next = true },
            // The token reads no repository of its own, so the check has none to probe the resolution path with.
            "/api/v3/user/repos?affiliation=owner,collaborator,organization_member&sort=full_name&per_page=100&page=1" => new(200, "[]"),
            _ => null
        });
        var adapter = new GitHubTokenAdapter(new GitHubForgeClient(forge.Http, forge.Origins("/api/v3/"), TimeProvider.System));
        var credential = new GitHubTokenCredential { Token = "github_pat_secret" };
        var page = await adapter.DiscoverAsync("https://github.com", credential, "octocat", null, TestContext.Current.CancellationToken);
        Assert.Equal(["octocat/boysenberry-repo-1", "octocat/git-consortium"], page.Repositories.Select(x => x.Name));
        Assert.Equal("https://github.com/octocat/boysenberry-repo-1.git", page.Repositories[0].CloneUrl);
        Assert.Equal("MDEwOlJlcG9zaXRvcnkxMzI5MzU2NDg=", page.Repositories[0].ExternalGlobalId);
        Assert.Equal("User:2", page.NextCursor);
        Assert.Equal("Bearer github_pat_secret", forge.Authorization);
        var check = await adapter.TestAsync("https://github.com", credential, TestContext.Current.CancellationToken);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 7, 0, 0, TimeSpan.Zero), check.CredentialExpiresAt);
        Assert.Equal("https://github.com github-user:583231", check.BudgetScope);
        Assert.Null(check.Resolution);
        Assert.Equal(ForgeCapabilities.ExpiringCredential, adapter.Capabilities);
    }

    [Fact]
    public async Task GitHub_App_clones_a_public_repository_outside_its_installation_anonymously()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        await using var forge = await Forge.StartAsync((target, body) => target switch
        {
            // The installation cannot issue a token for a repository it does not cover.
            "/api/v3/app/installations/99/access_tokens" when body.Contains("repository_ids", StringComparison.Ordinal) => new(422, "{}"),
            "/api/v3/app/installations/99/access_tokens" => new(201, JsonSerializer.Serialize(new { token = "ghs_metadata", expires_at = DateTimeOffset.UtcNow.AddHours(1),
                permissions = new { metadata = "read" } })),
            "/api/v3/repositories/1296269" => Recorded("github-repository.json"),
            _ => null
        });
        var adapter = new GitHubAppAdapter(new GitHubForgeClient(forge.Http, forge.Origins("/api/v3/"), TimeProvider.System));
        var access = await adapter.IssueCloneAccessAsync("https://github.com", new GitHubAppCredential { AppId = 1, InstallationId = 99,
            PrivateKeyPem = key.ExportPkcs8PrivateKeyPem() }, new() { ExternalRepositoryId = "1296269", Name = "octocat/Hello-World" }, TestContext.Current.CancellationToken);
        Assert.Null(access.Credential);
        Assert.Equal("https://github.com/octocat/Hello-World.git", access.Repository.CloneUrl);
        Assert.True(access.Acceptable(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task GitLab_lists_group_projects_or_falls_back_to_a_user_and_resolves_full_refs()
    {
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v4/groups/gitlab-org/projects?include_subgroups=true&with_shared=false&order_by=id&sort=asc&per_page=100&page=1"
                or "/api/v4/users/dzaporozhets/projects?order_by=id&sort=asc&per_page=100&page=1" => Recorded("gitlab-group-projects.json") with { Next = true },
            "/api/v4/groups/dzaporozhets/projects?include_subgroups=true&with_shared=false&order_by=id&sort=asc&per_page=100&page=1" => new(404, """{"message":"404 Group Not Found"}"""),
            "/api/v4/projects/13083" => new(200, JsonNode.Parse(File.ReadAllText(RecordedPath("gitlab-group-projects.json")))![0]!.ToJsonString()),
            "/api/v4/projects/13083/repository/commits/refs%2Ftags%2Fv1.1.0" => Recorded("gitlab-commit.json"),
            _ => null
        });
        var adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var credential = new GitLabTokenCredential { Token = "glpat-secret" };
        var group = await adapter.DiscoverAsync("https://gitlab.com", credential, "gitlab-org", null, TestContext.Current.CancellationToken);
        Assert.Equal(["gitlab-org/gitlab-foss", "gitlab-org/gitlab-recipes"], group.Repositories.Select(x => x.Name));
        Assert.Equal(("13083", RepositoryVisibility.Public, false), (group.Repositories[0].ExternalRepositoryId, group.Repositories[0].Visibility, group.Repositories[0].Fork));
        Assert.Equal("gid://gitlab/Project/13083", group.Repositories[0].ExternalGlobalId);
        Assert.Equal("g:2", group.NextCursor);
        Assert.Equal("glpat-secret", forge.PrivateToken);
        Assert.Equal("u:2", (await adapter.DiscoverAsync("https://gitlab.com", credential, "dzaporozhets", null, TestContext.Current.CancellationToken)).NextCursor);
        var revision = await adapter.ResolveRevisionAsync("https://gitlab.com", credential, new() { ExternalRepositoryId = "13083", Name = "gitlab-org/gitlab-foss" }, "refs/tags/v1.1.0",
            TestContext.Current.CancellationToken);
        Assert.Equal("5937ac0a7beb003549fc5fd26fc247adbce4a52e", revision.Commit);
        var access = await adapter.IssueCloneAccessAsync("https://gitlab.com", credential, new() { ExternalRepositoryId = "13083", Name = "gitlab-org/gitlab-foss" }, TestContext.Current.CancellationToken);
        Assert.Equal(("oauth2", "glpat-secret", (DateTimeOffset?)null), (access.Credential!.Username, access.Credential.Password, access.Credential.ExpiresAt));
    }

    // A recorded gitlab.com answer: projects are addressed by global ID with their refs as variables, an annotated tag is peeled as on
    // REST, and a project left out of the answer or a missing ref is not found.
    [Fact]
    public async Task GitLab_resolves_a_batch_of_projects_in_one_graphql_query()
    {
        string? body = null;
        await using var forge = await Forge.StartAsync((target, request) => target switch
        {
            "/api/graphql" => (body = request) is not null ? Recorded("gitlab-graphql-projects.json") : null,
            _ => null
        });
        IForgeAdapter adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var results = await adapter.ResolveRevisionsAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat-secret" },
            [GitLabRequest(250833, "refs/tags/v17.0.0"), GitLabRequest(13083, "refs/tags/v1.1.0"), GitLabRequest(999999999, "HEAD"), GitLabRequest(250833, "refs/heads/does-not-exist")],
            RevisionResolution.GraphQL, () => true, TestContext.Current.CancellationToken);
        Assert.Equal("Bearer glpat-secret", forge.Authorization);
        using var request = JsonDocument.Parse(body!);
        var variables = request.RootElement.GetProperty("variables");
        Assert.Equal(("gid://gitlab/Project/250833", "refs/tags/v17.0.0"), (variables.GetProperty("i0").GetString(), variables.GetProperty("r0").GetString()));
        Assert.DoesNotContain("refs/tags", request.RootElement.GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Equal(("44feccdf3a5f65891017ef143a78c7a0d22bb63b", "gitlab-org/gitlab-runner", "https://gitlab.com/gitlab-org/gitlab-runner.git", "gid://gitlab/Project/250833"),
            (results[0].Revision!.Commit, results[0].Revision!.Repository.Name, results[0].Revision!.Repository.CloneUrl, results[0].Revision!.Repository.ExternalGlobalId));
        Assert.Equal("baedb24dacac6761f71d9bb732f3e5cdab0c28ca", results[1].Revision!.Commit);
        Assert.Equal([ForgeErrorCategory.NotFound, ForgeErrorCategory.NotFound], results.Skip(2).Select(x => x.Failure!.Value));
        Assert.Equal([true, false], results.Skip(2).Select(x => x.Missing));
    }

    // A project without a readable repository, an empty one, an internal one and one whose answer is off the origin each get their own
    // outcome; a stored global ID that does not name the project is not queried.
    [Fact]
    public async Task GitLab_graphql_outcomes_are_per_project()
    {
        static string Project(int id, string repository, string visibility = "public", string host = "gitlab.com") => $$$"""
            {"nodes":[{"id":"gid://gitlab/Project/{{{id}}}","fullPath":"group/project{{{id}}}","httpUrlToRepo":"https://{{{host}}}/group/project{{{id}}}.git",
            "archived":false,"isForked":true,"visibility":"{{{visibility}}}","repository":{{{repository}}} }]}
            """;
        string? body = null;
        await using var forge = await Forge.StartAsync((target, request) => target == "/api/graphql" && (body = request) is not null ? new(200, $$"""
            {"data":{"p0":{{Project(1, "null")}},"p1":{{Project(2, """{"empty":true,"commit":null}""")}},
            "p2":{{Project(3, """{"empty":false,"commit":{"sha":"0123456789abcdef0123456789abcdef01234567"}}""", "internal")}},
            "p3":{{Project(4, """{"empty":false,"commit":{"sha":"0123456789abcdef0123456789abcdef01234567"}}""", host: "foreign.invalid")}} } }
            """) : null);
        IForgeAdapter adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var results = await adapter.ResolveRevisionsAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat" },
            [GitLabRequest(1), GitLabRequest(2), GitLabRequest(3), GitLabRequest(4), GitLabRequest(5) with { Repository = GitLabRequest(5).Repository with { ExternalGlobalId = "gid://gitlab/Project/6" } }],
            RevisionResolution.GraphQL, () => true, TestContext.Current.CancellationToken);
        Assert.Equal(ForgeErrorCategory.InsufficientAccess, results[0].Failure); Assert.True(results[1].Empty);
        Assert.Equal((RepositoryVisibility.Private, true), (results[2].Revision!.Repository.Visibility, results[2].Revision!.Repository.Fork));
        Assert.Equal([ForgeErrorCategory.InvalidResponse, ForgeErrorCategory.NotFound], results.Skip(3).Select(x => x.Failure!.Value));
        Assert.False(JsonDocument.Parse(body!).RootElement.GetProperty("variables").TryGetProperty("i4", out _));
    }

    // Errors of the query fail every project of the batch with the query's category.
    [Theory]
    [InlineData(200, """{"data":null,"errors":[{"message":"Query has complexity of 238, which exceeds max complexity of 200"}]}""", ForgeErrorCategory.InvalidResponse)]
    [InlineData(401, """{"errors":[{"message":"Invalid token"}]}""", ForgeErrorCategory.CredentialRejected)]
    [InlineData(401, """{"error":"invalid_token","error_description":"Token is expired. You can either do re-authorization or token refresh."}""", ForgeErrorCategory.CredentialExpired)]
    [InlineData(429, "Retry later", ForgeErrorCategory.RateLimited)]
    public async Task GitLab_graphql_query_failures_fail_the_batch(int status, string body, ForgeErrorCategory expected)
    {
        await using var forge = await Forge.StartAsync(target => target == "/api/graphql" ? new(status, body) : null);
        IForgeAdapter adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var results = await adapter.ResolveRevisionsAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat" }, [GitLabRequest(1), GitLabRequest(2)],
            RevisionResolution.GraphQL, () => true, TestContext.Current.CancellationToken);
        Assert.Equal([expected, expected], results.Select(x => x.Failure!.Value));
    }

    // Batches hold at most 16 projects, which GitLab's authenticated complexity limit of 250 allows.
    [Fact]
    public async Task GitLab_resolves_in_batches_within_the_complexity_limit()
    {
        var sizes = new List<int>();
        await using var forge = await Forge.StartAsync((target, request) =>
        {
            if (target != "/api/graphql") return null;
            var ids = JsonDocument.Parse(request).RootElement.GetProperty("variables").EnumerateObject().Where(x => x.Name[0] == 'i').Select(x => x.Value.GetString()!).ToArray();
            lock (sizes) sizes.Add(ids.Length);
            var data = new JsonObject();
            for (var index = 0; index < ids.Length; index++)
            {
                var id = ids[index]["gid://gitlab/Project/".Length..];
                data["p" + index] = JsonNode.Parse($$$"""{"nodes":[{"id":"{{{ids[index]}}}","fullPath":"group/project{{{id}}}","httpUrlToRepo":"https://gitlab.com/group/project{{{id}}}.git","archived":false,"isForked":false,"visibility":"private","repository":{"empty":false,"commit":{"sha":"0123456789abcdef0123456789abcdef01234567"} } }]}""");
            }
            return new(200, new JsonObject { ["data"] = data }.ToJsonString());
        });
        IForgeAdapter adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var results = await adapter.ResolveRevisionsAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat" },
            [.. Enumerable.Range(1, 20).Select(id => GitLabRequest(id))], RevisionResolution.GraphQL, () => true, TestContext.Current.CancellationToken);
        Assert.Equal([16, 4], sizes);
        Assert.Equal(Enumerable.Range(1, 20).Select(id => "group/project" + id), results.Select(x => x.Revision!.Repository.Name));
    }

    private static ForgeRevisionRequest GitLabRequest(int id, string reference = "HEAD") => new()
    {
        Repository = new() { ExternalRepositoryId = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ExternalGlobalId = "gid://gitlab/Project/" + id, Name = "group/project" + id },
        Reference = reference
    };

    // A GitLab connection test resolves HEAD of the token's first project with the batch query. An answer records GraphQL; a
    // self-managed server without the endpoint or whose schema lacks a field the query uses records REST, and fails the test on
    // gitlab.com.
    [Theory]
    [InlineData("https://gitlab.com", "answer", RevisionResolution.GraphQL)]
    [InlineData("https://gitlab.example.com", "missing", RevisionResolution.Rest)]
    [InlineData("https://gitlab.example.com", "schema", RevisionResolution.Rest)]
    [InlineData("https://gitlab.com", "schema", null)]
    public async Task GitLab_connection_test_records_the_resolution_path_its_probe_finds(string origin, string graphql, RevisionResolution? expected)
    {
        string? probed = null;
        Reply Probe(string body)
        {
            probed = JsonDocument.Parse(body).RootElement.GetProperty("variables").GetProperty("r0").GetString();
            return graphql switch
            {
                "missing" => new(404, """{"message":"404 Not Found"}"""),
                "schema" => new(200, """{"errors":[{"message":"Field 'empty' doesn't exist on type 'Repository'","extensions":{"code":"undefinedField","typeName":"Repository","fieldName":"empty"}}]}"""),
                _ => new(200, JsonSerializer.Serialize(new { data = new { p0 = new { nodes = new[] { new { id = "gid://gitlab/Project/1", fullPath = "group/project1",
                    httpUrlToRepo = origin + "/group/project1.git", archived = false, isForked = false, visibility = "private",
                    repository = new { empty = false, commit = new { sha = new string('a', 40) } } } } } } }))
            };
        }
        await using var forge = await Forge.StartAsync((target, body) => target switch
        {
            "/api/v4/personal_access_tokens/self" => new(200, """{"active":true,"revoked":false,"scopes":["api"],"expires_at":null,"user_id":7}"""),
            "/api/v4/projects?membership=true&order_by=id&sort=asc&per_page=100" => new(200, JsonSerializer.Serialize(new[] { new { id = 1,
                path_with_namespace = "group/project1", http_url_to_repo = origin + "/group/project1.git", archived = false, visibility = "private" } })),
            "/api/graphql" => Probe(body),
            _ => null
        });
        var check = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System).TestAsync(origin, new GitLabTokenCredential { Token = "glpat" },
            TestContext.Current.CancellationToken);
        if (expected is null) Assert.Equal(ForgeErrorCategory.InvalidResponse, (await Assert.ThrowsAsync<ForgeFailure>(() => check)).Category);
        else Assert.Equal(expected, (await check).Resolution);
        Assert.Equal("HEAD", probed);
    }

    // A GitLab connection on a server without a usable GraphQL API resolves each project through REST.
    [Fact]
    public async Task GitLab_resolves_through_rest_when_the_connection_records_it()
    {
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v4/projects/1" => new(200, """{"id":1,"path_with_namespace":"group/project1","http_url_to_repo":"https://gitlab.example.com/group/project1.git","archived":false,"visibility":"private","default_branch":"main"}"""),
            "/api/v4/projects/1/repository/commits/main" => new(200, $$"""{"id":"{{new string('b', 40)}}"}"""),
            _ => null
        });
        IForgeAdapter adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var result = Assert.Single(await adapter.ResolveRevisionsAsync("https://gitlab.example.com", new GitLabTokenCredential { Token = "glpat" }, [GitLabRequest(1)],
            RevisionResolution.Rest, () => true, TestContext.Current.CancellationToken));
        Assert.Equal(new string('b', 40), result.Revision!.Commit);
    }

    [Theory]
    [InlineData(200, """{"active":true,"revoked":false,"scopes":["read_api","read_repository"],"expires_at":"2027-01-31","user_id":7}""", null)]
    [InlineData(200, """{"active":true,"revoked":false,"scopes":["api"],"expires_at":null,"user_id":7}""", null)]
    [InlineData(200, """{"active":true,"revoked":false,"scopes":["read_api"],"expires_at":null,"user_id":7}""", ForgeErrorCategory.InsufficientAccess)]
    [InlineData(200, """{"active":true,"revoked":false,"scopes":[],"granular_scopes":[{"access":"all_memberships","permissions":["read_code"]}],"expires_at":null,"user_id":7}""", null)]
    [InlineData(200, """{"active":false,"revoked":true,"scopes":["api"],"expires_at":null,"user_id":7}""", ForgeErrorCategory.CredentialRejected)]
    [InlineData(401, """{"error":"invalid_token","error_description":"Token is expired. You can either do re-authorization or token refresh."}""", ForgeErrorCategory.CredentialExpired)]
    [InlineData(401, """{"message":"401 Unauthorized"}""", ForgeErrorCategory.CredentialRejected)]
    public async Task GitLab_token_check_reads_expiry_scopes_and_state(int status, string body, ForgeErrorCategory? failure)
    {
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v4/personal_access_tokens/self" => new(status, body),
            "/api/v4/projects?membership=true&order_by=id&sort=asc&per_page=100" => new(200, "[]"),
            _ => null
        });
        var adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var check = adapter.TestAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat-secret" }, TestContext.Current.CancellationToken);
        if (failure is { } category) { Assert.Equal(category, (await Assert.ThrowsAsync<ForgeFailure>(() => check)).Category); return; }
        var expected = body.Contains("2027-01-31", StringComparison.Ordinal) ? new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero) : (DateTimeOffset?)null;
        Assert.Equal(expected, (await check).CredentialExpiresAt);
        Assert.Equal("https://gitlab.com gitlab-user:7", (await check).BudgetScope);
        Assert.Null((await check).Resolution);
    }

    [Fact]
    public async Task Gitea_lists_a_user_after_an_organization_miss_and_resolves_and_clones_with_the_account_name()
    {
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v1/orgs/forgejo/repos?limit=50&page=1" => new(404, "{}"),
            "/api/v1/users/forgejo/repos?limit=50&page=1" => Recorded("forgejo-user-repos.json"),
            "/api/v1/repositories/73144" => Recorded("forgejo-repository.json"),
            "/api/v1/repos/forgejo/forgejo/commits?sha=refs%2Ftags%2Fv16.0.6&limit=1&stat=false&verification=false&files=false" => Recorded("forgejo-commits.json"),
            "/api/v1/user" => new(200, """{"login":"another","id":5}"""),
            _ => null
        });
        var adapter = new GiteaTokenAdapter(forge.Http, forge.Origins("/api/v1/"));
        var credential = new GiteaTokenCredential { Username = "Robot", Token = "gitea-secret" };
        var page = await adapter.DiscoverAsync("https://codeberg.org", credential, "forgejo", null, TestContext.Current.CancellationToken);
        Assert.Equal(["forgejo/gitea-open-letter", "forgejo/forgejo"], page.Repositories.Select(x => x.Name));
        Assert.Null(page.NextCursor);
        Assert.Equal("token gitea-secret", forge.Authorization);
        var revision = await adapter.ResolveRevisionAsync("https://codeberg.org", credential, new() { ExternalRepositoryId = "73144", Name = "forgejo/forgejo" }, "refs/tags/v16.0.6",
            TestContext.Current.CancellationToken);
        Assert.Equal("1aa13944143b3bc4312607239a68da23512d5ce3", revision.Commit);
        var access = await adapter.IssueCloneAccessAsync("https://codeberg.org", credential, new() { ExternalRepositoryId = "73144", Name = "forgejo/forgejo" }, TestContext.Current.CancellationToken);
        Assert.Equal(("Robot", "https://codeberg.org/forgejo/forgejo.git"), (access.Credential!.Username, access.Repository.CloneUrl));
        // A token of another account is rejected: Git would authenticate as the configured account name.
        Assert.Equal(ForgeErrorCategory.CredentialRejected, (await Assert.ThrowsAsync<ForgeFailure>(() =>
            adapter.TestAsync("https://codeberg.org", credential, TestContext.Current.CancellationToken))).Category);
    }

    [Fact]
    public async Task Gerrit_lists_code_projects_by_name_prefix_and_resolves_branches_tags_and_commits_by_project_name()
    {
        const string project = "/a/projects/opendev%2Fbindep";
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/a/projects/?d&type=CODE&n=100&S=0&p=opendev%2F" => Recorded("gerrit-projects.json"),
            project => Recorded("gerrit-project.json"),
            project + "/HEAD" => Recorded("gerrit-head.json"),
            project + "/branches/refs%2Fheads%2Fmaster" => Recorded("gerrit-branch.json"),
            project + "/tags/refs%2Ftags%2F0.0.1" => Recorded("gerrit-tag.json"),
            project + "/commits/9a97635911ca700790518f59620c55a4939901bd" => Recorded("gerrit-commit.json"),
            "/a/accounts/self" => new(200, ")]}'\n" + """{"_account_id":1000096,"name":"Robot","username":"robot"}"""),
            _ => null
        });
        var adapter = new GerritTokenAdapter(forge.Http, forge.Origins("/a/"));
        var credential = new GerritTokenCredential { Username = "robot", Token = "gerrit-secret" };
        const string origin = "https://review.opendev.org";
        var page = await adapter.DiscoverAsync(origin, credential, "opendev", null, TestContext.Current.CancellationToken);
        Assert.Equal(["opendev/afsmon", "opendev/ansible-role-cloud-launcher"], page.Repositories.Select(x => x.Name));
        Assert.Equal(("opendev/afsmon", "https://review.opendev.org/a/opendev/afsmon", RepositoryVisibility.Private, false),
            (page.Repositories[0].ExternalRepositoryId, page.Repositories[0].CloneUrl, page.Repositories[0].Visibility, page.Repositories[0].Archived));
        Assert.Equal("2", page.NextCursor);
        Assert.Equal("Basic " + Convert.ToBase64String("robot:gerrit-secret"u8.ToArray()), forge.Authorization);
        var key = new ForgeRepositoryKey { ExternalRepositoryId = "opendev/bindep", Name = "opendev/bindep" };
        Assert.Equal("9a97635911ca700790518f59620c55a4939901bd", (await adapter.ResolveRevisionAsync(origin, credential, key, "HEAD", TestContext.Current.CancellationToken)).Commit);
        // An annotated tag resolves to the commit it points at, not to the tag object.
        Assert.Equal("decf073166b7a4c547f41683d632fadc429af5ff", (await adapter.ResolveRevisionAsync(origin, credential, key, "refs/tags/0.0.1", TestContext.Current.CancellationToken)).Commit);
        Assert.Equal("9a97635911ca700790518f59620c55a4939901bd", (await adapter.ResolveRevisionAsync(origin, credential, key,
            "9a97635911ca700790518f59620c55a4939901bd", TestContext.Current.CancellationToken)).Commit);
        var access = await adapter.IssueCloneAccessAsync(origin, credential, key, TestContext.Current.CancellationToken);
        Assert.Equal(("robot", "gerrit-secret", "https://review.opendev.org/a/opendev/bindep"), (access.Credential!.Username, access.Credential.Password, access.Repository.CloneUrl));
        Assert.Equal("https://review.opendev.org gerrit-account:1000096", (await adapter.TestAsync(origin, credential, TestContext.Current.CancellationToken)).BudgetScope);
    }

    // Read-only projects are archived and hidden ones disabled; a default branch that does not exist is NotFound unless the project has
    // no branch at all, a body without the JSON prefix (a sign-in page) is not a Gerrit answer, and discovery pages by window.
    [Fact]
    public async Task Gerrit_maps_project_states_tells_a_missing_default_branch_from_an_empty_project_and_pages_past_empty_windows()
    {
        static string Project(string name, string state) => $$"""
            )]}'
            {"id":"{{Uri.EscapeDataString(name)}}","name":"{{name}}","parent":"All-Projects","state":"{{state}}"}
            """;
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/a/projects/frozen" => new(200, Project("frozen", "READ_ONLY")),
            "/a/projects/hidden" => new(200, Project("hidden", "HIDDEN")),
            "/a/projects/empty" => new(200, Project("empty", "ACTIVE")),
            "/a/projects/moved" => new(200, Project("moved", "ACTIVE")),
            "/a/projects/empty/HEAD" or "/a/projects/moved/HEAD" => new(200, ")]}'\n\"refs/heads/master\""),
            "/a/projects/empty/branches/refs%2Fheads%2Fmaster" or "/a/projects/moved/branches/refs%2Fheads%2Fmaster" => new(404, "Not found: master"),
            "/a/projects/empty/branches/?n=3" => new(200, ")]}'\n" + """[{"ref":"HEAD","revision":"master"},{"ref":"refs/meta/config","revision":"1111111111111111111111111111111111111111"}]"""),
            "/a/projects/moved/branches/?n=3" => new(200, ")]}'\n" + """[{"ref":"HEAD","revision":"master"},{"ref":"refs/heads/main","revision":"2222222222222222222222222222222222222222"}]"""),
            "/a/accounts/self" => new(200, """<html>Sign in</html>"""),
            "/a/projects/?d&type=CODE&n=100&S=0" or "/a/projects/?d&type=CODE&n=100&S=100" or "/a/projects/?n=1&S=200" => new(200, ")]}'\n{}"),
            "/a/projects/?n=1&S=100" => new(200, ")]}'\n" + """{"All-Users":{"id":"All-Users","state":"ACTIVE"}}"""),
            _ => null
        });
        IForgeAdapter adapter = new GerritTokenAdapter(forge.Http, forge.Origins("/a/"));
        var credential = new GerritTokenCredential { Username = "robot", Token = "gerrit-secret" };
        const string origin = "https://gerrit.example.com";
        ForgeRepositoryKey Key(string name) => new() { ExternalRepositoryId = name, Name = name };
        var looked = await adapter.LookupAsync(origin, credential, ["frozen", "hidden"], () => true, TestContext.Current.CancellationToken);
        Assert.Equal([(true, false), (false, true)], looked.Select(x => (x.Repository!.Archived, x.Repository.Disabled)));
        Assert.True(ForgeHttp.IsRepositoryDisabled(await Assert.ThrowsAsync<OperationFailure>(() =>
            adapter.ResolveRevisionAsync(origin, credential, Key("hidden"), "HEAD", TestContext.Current.CancellationToken))));
        var results = await adapter.ResolveRevisionsAsync(origin, credential, [new() { Repository = Key("empty"), Reference = "HEAD" },
            new() { Repository = Key("moved"), Reference = "HEAD" }], RevisionResolution.Rest, () => true, TestContext.Current.CancellationToken);
        Assert.Equal([(true, (ForgeErrorCategory?)null), (false, ForgeErrorCategory.NotFound)], results.Select(x => (x.Empty, x.Failure)));
        Assert.Equal(ForgeErrorCategory.InvalidResponse, (await Assert.ThrowsAsync<ForgeFailure>(() =>
            adapter.TestAsync(origin, credential, TestContext.Current.CancellationToken))).Category);
        // A window of only permission projects lists nothing; the listing continues while any project follows it.
        var first = await adapter.DiscoverAsync(origin, credential, null, null, TestContext.Current.CancellationToken);
        Assert.Equal((0, "2"), (first.Repositories.Count, first.NextCursor));
        var last = await adapter.DiscoverAsync(origin, credential, null, "2", TestContext.Current.CancellationToken);
        Assert.Equal((0, (string?)null), (last.Repositories.Count, last.NextCursor));
    }

    [Fact]
    public async Task Bitbucket_strips_clone_userinfo_and_resolves_the_main_branch_of_a_repository_addressed_by_uuid()
    {
        var listing = JsonNode.Parse(File.ReadAllText(RecordedPath("bitbucket-repositories.json")))!;
        listing["values"]![0]!["links"]!["clone"]![0]!["href"] = "https://someone@bitbucket.org/atlassian/atlassian-event.git";
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/2.0/repositories/atlassian?pagelen=100&page=1&sort=full_name" => new(200, listing.ToJsonString()),
            "/2.0/repositories/%7B%7D/%7B3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2%7D" => Recorded("bitbucket-repository.json"),
            "/2.0/repositories/atlassian/%7B3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2%7D/refs/branches/master" => Recorded("bitbucket-branch.json"),
            _ => null
        });
        var adapter = new BitbucketCloudTokenAdapter(forge.Http, forge.Origins("/2.0/"));
        var credential = new BitbucketCloudTokenCredential { Workspace = "atlassian", Token = "ATCTT-secret" };
        var page = await adapter.DiscoverAsync("https://bitbucket.org", credential, null, null, TestContext.Current.CancellationToken);
        Assert.Equal("https://bitbucket.org/atlassian/atlassian-event.git", page.Repositories[0].CloneUrl);
        Assert.Equal(("{3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2}", "atlassian/atlassian-event"), (page.Repositories[0].ExternalRepositoryId, page.Repositories[0].Name));
        Assert.Equal("2", page.NextCursor);
        Assert.Equal("Bearer ATCTT-secret", forge.Authorization);
        var key = new ForgeRepositoryKey { ExternalRepositoryId = "{3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2}", Name = "atlassian/atlassian-event" };
        Assert.Equal("8047fe879513ff5a470b7994aedef94fdcab9b72",
            (await adapter.ResolveRevisionAsync("https://bitbucket.org", credential, key, "HEAD", TestContext.Current.CancellationToken)).Commit);
        Assert.Equal("x-token-auth", (await adapter.IssueCloneAccessAsync("https://bitbucket.org", credential, key, TestContext.Current.CancellationToken)).Credential!.Username);
    }

    [Fact]
    public async Task Azure_DevOps_strips_the_organization_userinfo_matches_exact_refs_and_rejects_sign_in_answers()
    {
        const string id = "2459d599-fdb2-4d28-9810-daeec061cf90";
        // The ref filter is a prefix match; a longer branch name and a peeled annotated tag are added to the recorded answer.
        var refs = JsonNode.Parse(File.ReadAllText(RecordedPath("azure-refs.json")))!;
        refs["value"]!.AsArray().Insert(0, JsonNode.Parse("""{"name":"refs/heads/main-old","objectId":"1111111111111111111111111111111111111111"}"""));
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/dnceng-public/_apis/git/repositories?api-version=7.1" => Recorded("azure-repositories.json"),
            "/dnceng-public/_apis/git/repositories/" + id + "?api-version=7.1" => Recorded("azure-repository.json"),
            "/dnceng-public/_apis/git/repositories/" + id + "/refs?peelTags=true&filter=heads%2Fmain&api-version=7.1" => new(200, refs.ToJsonString()),
            "/dnceng-public/_apis/git/repositories/" + id + "/refs?peelTags=true&filter=tags%2Fv1&api-version=7.1" => new(200,
                """{"value":[{"name":"refs/tags/v1","objectId":"2222222222222222222222222222222222222222","peeledObjectId":"af56d96fdbd7c26e9fc94336b6f50dcc6ceff484"}],"count":1}"""),
            "/dnceng-public/_apis/projects?$top=1&api-version=7.1" => new(203, "<html>sign in</html>"),
            _ => null
        });
        var adapter = new AzureDevOpsTokenAdapter(forge.Http, forge.Origins("/"));
        var credential = new AzureDevOpsTokenCredential { Organization = "dnceng-public", Token = "azure-pat-secret" };
        var repository = Assert.Single((await adapter.DiscoverAsync("https://dev.azure.com", credential, null, null, TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal(("dnceng-public/public/dotnet-public-wiki", "https://dev.azure.com/dnceng-public/public/_git/dotnet-public-wiki", RepositoryVisibility.Public),
            (repository.Name, repository.CloneUrl, repository.Visibility));
        Assert.Equal("Basic " + Convert.ToBase64String(":azure-pat-secret"u8.ToArray()), forge.Authorization);
        var key = new ForgeRepositoryKey { ExternalRepositoryId = id, Name = repository.Name };
        Assert.Equal("af56d96fdbd7c26e9fc94336b6f50dcc6ceff484", (await adapter.ResolveRevisionAsync("https://dev.azure.com", credential, key, "HEAD", TestContext.Current.CancellationToken)).Commit);
        Assert.Equal("af56d96fdbd7c26e9fc94336b6f50dcc6ceff484", (await adapter.ResolveRevisionAsync("https://dev.azure.com", credential, key, "refs/tags/v1", TestContext.Current.CancellationToken)).Commit);
        Assert.Equal("pat", (await adapter.IssueCloneAccessAsync("https://dev.azure.com", credential, key, TestContext.Current.CancellationToken)).Credential!.Username);
        Assert.Equal(ForgeErrorCategory.CredentialRejected, (await Assert.ThrowsAsync<ForgeFailure>(() =>
            adapter.TestAsync("https://dev.azure.com", credential, TestContext.Current.CancellationToken))).Category);
    }

    // Limit headers are read from every response, successful or not: allowances, Retry-After on a 200 (Azure DevOps) and
    // secondary or primary limits, each by its provider's convention. Only calls made inside a scope are collected and counted.
    [Fact]
    public async Task Rate_limit_headers_are_observed_on_every_response()
    {
        var reset = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v3/repositories/1296269" => Recorded("github-repository.json") with { Headers = new() { ["x-ratelimit-limit"] = "5000",
                ["x-ratelimit-remaining"] = "812", ["x-ratelimit-reset"] = reset, ["x-ratelimit-resource"] = "core" } },
            "/api/v3/repositories/1" => new(403, """{"message":"You have exceeded a secondary rate limit."}""", Headers: new() { ["retry-after"] = "120",
                ["x-ratelimit-remaining"] = "4000" }),
            "/api/v4/projects/13083" => new(429, "{}", Headers: new() { ["RateLimit-Limit"] = "2000", ["RateLimit-Remaining"] = "0", ["RateLimit-Reset"] = reset }),
            "/dnceng-public/_apis/projects?$top=1&api-version=7.1" => new(200, """{"value":[]}""", Headers: new() { ["Retry-After"] = "30",
                ["X-RateLimit-Resource"] = "Core", ["X-RateLimit-Limit"] = "200", ["X-RateLimit-Remaining"] = "12", ["X-RateLimit-Reset"] = reset }),
            _ => null
        });
        var github = new GitHubForgeClient(forge.Http, forge.Origins("/api/v3/"), TimeProvider.System);
        await github.GetRepositoryAsync("https://github.com", "token", 1296269, TestContext.Current.CancellationToken);
        using var limits = ForgeLimitScope.Begin();
        await github.GetRepositoryAsync("https://github.com", "token", 1296269, TestContext.Current.CancellationToken);
        Assert.Equal(ForgeErrorCategory.RateLimited, (await Assert.ThrowsAsync<ForgeFailure>(() =>
            github.GetRepositoryAsync("https://github.com", "token", 1, TestContext.Current.CancellationToken))).Category);
        Assert.Equal(ForgeErrorCategory.RateLimited, (await Assert.ThrowsAsync<ForgeFailure>(() => new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System)
            .ResolveRevisionAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat" }, new() { ExternalRepositoryId = "13083", Name = "g/p" }, "HEAD",
                TestContext.Current.CancellationToken))).Category);
        var azure = await new AzureDevOpsTokenAdapter(forge.Http, forge.Origins("/")).TestAsync("https://dev.azure.com",
            new AzureDevOpsTokenCredential { Organization = "dnceng-public", Token = "azure-pat" }, TestContext.Current.CancellationToken);
        Assert.StartsWith("https://dev.azure.com token:dnceng-public/", azure.BudgetScope, StringComparison.Ordinal);
        Assert.DoesNotContain("azure-pat", azure.BudgetScope, StringComparison.Ordinal);
        var observed = limits.Observations;
        Assert.Equal(4, observed.Count);
        var resetAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(reset, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(("core", 812L, 5000L, resetAt, (DateTimeOffset?)null), (observed[0].Bucket, observed[0].Remaining!.Value, observed[0].Limit!.Value, observed[0].ResetAt!.Value, observed[0].BlockedUntil));
        Assert.InRange(observed[1].BlockedUntil!.Value - observed[1].ObservedAt, TimeSpan.FromSeconds(119), TimeSpan.FromSeconds(121));
        // An exhausted allowance is recorded as the bucket's numbers, without a scope-wide block.
        Assert.Equal(("api", 0L, resetAt, (DateTimeOffset?)null), (observed[2].Bucket, observed[2].Remaining!.Value, observed[2].ResetAt!.Value, observed[2].BlockedUntil));
        // Azure DevOps names its threshold for display only; the adapter declares one api bucket.
        Assert.Equal(("api", 12L), (observed[3].Bucket, observed[3].Remaining!.Value));
        Assert.InRange(observed[3].BlockedUntil!.Value - observed[3].ObservedAt, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(31));
        // A request counts once per bucket in every enclosing scope, failed ones included; its observation stays in the innermost scope.
        using (var inner = ForgeLimitScope.Begin())
        {
            await github.GetRepositoryAsync("https://github.com", "token", 1296269, TestContext.Current.CancellationToken);
            Assert.Equal(("core=1", 1), (inner.Requests, inner.Observations.Count));
        }
        Assert.Equal(("api=2 core=3", 4), (limits.Requests, limits.Observations.Count));
    }

    // Batch resolution keeps per-repository outcomes: a commit (with the current name), not found, disabled; a rejected credential
    // ends the calls and is reported for the rest.
    [Fact]
    public async Task Batch_resolution_reports_partial_failures_per_repository()
    {
        var project = JsonNode.Parse(File.ReadAllText(RecordedPath("gitlab-group-projects.json")))![0]!;
        var disabled = project.DeepClone(); disabled["id"] = 3; disabled["repository_access_level"] = "disabled";
        var calls = new System.Collections.Concurrent.ConcurrentBag<string>();
        await using var forge = await Forge.StartAsync(target =>
        {
            calls.Add(target);
            return target switch
            {
                "/api/v4/projects/13083" => new(200, project.ToJsonString()),
                "/api/v4/projects/13083/repository/commits/refs%2Ftags%2Fv1.1.0" => Recorded("gitlab-commit.json"),
                "/api/v4/projects/2" => new(404, """{"message":"404 Project Not Found"}"""),
                "/api/v4/projects/3" => new(200, disabled.ToJsonString()),
                "/api/v4/projects/4" => new(401, """{"message":"401 Unauthorized"}"""),
                _ => null
            };
        });
        IForgeAdapter adapter = new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System);
        var results = await adapter.ResolveRevisionsAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat" },
            [.. new[] { "13083", "2", "3", "4", "5" }.Select(id => new ForgeRevisionRequest { Repository = new() { ExternalRepositoryId = id, Name = "old/name" + id },
                Reference = "refs/tags/v1.1.0" })], RevisionResolution.GraphQL, () => true, TestContext.Current.CancellationToken);
        Assert.Equal(("5937ac0a7beb003549fc5fd26fc247adbce4a52e", "gitlab-org/gitlab-foss"), (results[0].Revision!.Commit, results[0].Revision!.Repository.Name));
        Assert.Equal([null, ForgeErrorCategory.NotFound, null, ForgeErrorCategory.CredentialRejected, ForgeErrorCategory.CredentialRejected], results.Select(x => x.Failure));
        Assert.True(results[2].Disabled);
        Assert.DoesNotContain("/api/v4/projects/5", calls);

        // Told to stop, a batch or a lookup still handles its first repository and starts no other.
        calls.Clear();
        var first = await adapter.ResolveRevisionsAsync("https://gitlab.com", new GitLabTokenCredential { Token = "glpat" },
            [.. new[] { "13083", "2" }.Select(id => new ForgeRevisionRequest { Repository = new() { ExternalRepositoryId = id, Name = "old/name" + id },
                Reference = "refs/tags/v1.1.0" })], RevisionResolution.GraphQL, () => false, TestContext.Current.CancellationToken);
        Assert.Equal("5937ac0a7beb003549fc5fd26fc247adbce4a52e", Assert.Single(first).Revision!.Commit);
        Assert.DoesNotContain("/api/v4/projects/2", calls);
        var lookups = await ForgeLookup.RunAsync(["a/1", "a/2", "a/3", "a/4", "a/5"], () => false,
            (name, _) => Task.FromResult(new ForgeRepository { ExternalRepositoryId = name, Name = name, CloneUrl = "https://forge.example/" + name + ".git",
                Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private }), TestContext.Current.CancellationToken);
        Assert.Equal(["a/1"], lookups.Select(x => x.Name));
    }

    // Failures about one repository are its outcome and later names continue; credential, limit and transport failures, cancellation
    // and unexpected errors fail the whole lookup.
    [Fact]
    public async Task Lookups_record_repository_failures_per_name_and_propagate_the_rest()
    {
        static ForgeRepository Found(string name) => new() { ExternalRepositoryId = name, Name = name, CloneUrl = "https://forge.example/" + name + ".git",
            Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private };
        Task<IReadOnlyList<ForgeLookup>> Run(Func<string, ForgeRepository> lookup, CancellationToken? cancellation = null) =>
            ForgeLookup.RunAsync(["a/1", "a/2", "a/3", "a/4", "a/5"], () => true, (name, _) => Task.FromResult(lookup(name)),
                cancellation ?? TestContext.Current.CancellationToken);
        var lookups = await Run(name => name switch
        {
            "a/2" => throw ForgeFailure.Of(ForgeErrorCategory.NotFound), "a/3" => throw ForgeFailure.Of(ForgeErrorCategory.InsufficientAccess),
            "a/4" => throw ForgeHttp.InvalidResponse(), _ => Found(name)
        });
        Assert.Equal([null, ForgeErrorCategory.NotFound, ForgeErrorCategory.InsufficientAccess, ForgeErrorCategory.InvalidResponse, null], lookups.Select(x => x.Failure));
        Assert.Equal(["a/1", "a/5"], lookups.Where(x => x.Repository is not null).Select(x => x.Repository!.Name));
        foreach (var category in new[] { ForgeErrorCategory.CredentialRejected, ForgeErrorCategory.CredentialExpired, ForgeErrorCategory.RateLimited, ForgeErrorCategory.Unreachable })
            Assert.Equal(category, (await Assert.ThrowsAsync<ForgeFailure>(() => Run(name => name == "a/3" ? throw ForgeFailure.Of(category) : Found(name)))).Category);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(name => name == "a/3" ? throw new InvalidOperationException() : Found(name)));
        using var cancelled = new CancellationTokenSource(); await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Found, cancelled.Token));
    }

    // A repository without commits is empty for any reference on every forge, by the provider's own signal: GitHub's 409 Conflict,
    // GitLab's empty_repo, Gitea's empty, no main or default branch on Bitbucket and Azure DevOps, and no branch on Gerrit. A batch reports it
    // as empty.
    [Fact]
    public async Task Repositories_without_commits_are_empty_for_any_reference_on_every_forge()
    {
        const string azureId = "2459d599-fdb2-4d28-9810-daeec061cf90";
        var gitlab = JsonNode.Parse(File.ReadAllText(RecordedPath("gitlab-group-projects.json")))![0]!;
        gitlab["empty_repo"] = true; gitlab["default_branch"] = null;
        var gitea = JsonNode.Parse(File.ReadAllText(RecordedPath("forgejo-repository.json")))!;
        gitea["empty"] = true;
        var bitbucket = JsonNode.Parse(File.ReadAllText(RecordedPath("bitbucket-repository.json")))!;
        bitbucket["mainbranch"] = null;
        var azure = JsonNode.Parse(File.ReadAllText(RecordedPath("azure-repository.json")))!.AsObject();
        azure.Remove("defaultBranch");
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v3/repositories/1296269" => Recorded("github-repository.json"),
            _ when target.StartsWith("/api/v3/repos/octocat/Hello-World/commits/", StringComparison.Ordinal) => new(409, """{"message":"Git Repository is empty."}"""),
            "/api/v4/projects/13083" => new(200, gitlab.ToJsonString()),
            "/api/v1/repositories/73144" => new(200, gitea.ToJsonString()),
            "/2.0/repositories/%7B%7D/%7B3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2%7D" => new(200, bitbucket.ToJsonString()),
            "/dnceng-public/_apis/git/repositories/" + azureId + "?api-version=7.1" => new(200, azure.ToJsonString()),
            "/a/projects/opendev%2Fbindep" => Recorded("gerrit-project.json"),
            "/a/projects/opendev%2Fbindep/HEAD" => Recorded("gerrit-head.json"),
            "/a/projects/opendev%2Fbindep/branches/refs%2Fheads%2Fmaster" or "/a/projects/opendev%2Fbindep/branches/refs%2Fheads%2Fmain" => new(404, "Not found"),
            "/a/projects/opendev%2Fbindep/branches/?n=3" => new(200, ")]}'\n" + """[{"ref":"HEAD","revision":"master"}]"""),
            _ => null
        });
        (IForgeAdapter Adapter, ForgeCredential Credential, string Origin, ForgeRepositoryKey Key)[] forges =
        [
            (new GitHubTokenAdapter(new GitHubForgeClient(forge.Http, forge.Origins("/api/v3/"), TimeProvider.System)), new GitHubTokenCredential { Token = "github_pat" },
                "https://github.com", new() { ExternalRepositoryId = "1296269", Name = "octocat/Hello-World" }),
            (new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System), new GitLabTokenCredential { Token = "glpat" },
                "https://gitlab.com", new() { ExternalRepositoryId = "13083", Name = "gitlab-org/gitlab-foss" }),
            (new GiteaTokenAdapter(forge.Http, forge.Origins("/api/v1/")), new GiteaTokenCredential { Username = "Robot", Token = "gitea" },
                "https://codeberg.org", new() { ExternalRepositoryId = "73144", Name = "forgejo/forgejo" }),
            (new BitbucketCloudTokenAdapter(forge.Http, forge.Origins("/2.0/")), new BitbucketCloudTokenCredential { Workspace = "atlassian", Token = "ATCTT" },
                "https://bitbucket.org", new() { ExternalRepositoryId = "{3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2}", Name = "atlassian/atlassian-event" }),
            (new AzureDevOpsTokenAdapter(forge.Http, forge.Origins("/")), new AzureDevOpsTokenCredential { Organization = "dnceng-public", Token = "azure" },
                "https://dev.azure.com", new() { ExternalRepositoryId = azureId, Name = "dnceng-public/public/dotnet-public-wiki" }),
            (new GerritTokenAdapter(forge.Http, forge.Origins("/a/")), new GerritTokenCredential { Username = "robot", Token = "gerrit" },
                "https://review.opendev.org", new() { ExternalRepositoryId = "opendev/bindep", Name = "opendev/bindep" }),
        ];
        foreach (var (adapter, credential, origin, key) in forges)
        {
            foreach (var reference in new[] { "HEAD", "refs/heads/main" })
                Assert.True(ForgeHttp.IsRepositoryEmpty(await Assert.ThrowsAsync<OperationFailure>(() =>
                    adapter.ResolveRevisionAsync(origin, credential, key, reference, TestContext.Current.CancellationToken))), $"{adapter.Kind} {reference}");
            var result = Assert.Single(await adapter.ResolveRevisionsAsync(origin, credential, [new() { Repository = key, Reference = "HEAD" }], RevisionResolution.GraphQL, () => true,
                TestContext.Current.CancellationToken));
            Assert.Equal((true, (ForgeErrorCategory?)null, (ForgeRevision?)null, false), (result.Empty, result.Failure, result.Revision, result.Disabled));
        }
    }

    // A lookup by forge ID answered with 404 is a missing repository on every forge; a reference the forge does not know is not.
    [Fact]
    public async Task A_repository_not_found_by_its_forge_id_is_missing_on_every_forge()
    {
        const string azureId = "2459d599-fdb2-4d28-9810-daeec061cf90";
        var project = JsonNode.Parse(File.ReadAllText(RecordedPath("gitlab-group-projects.json")))![0]!;
        project["id"] = 2;
        await using var forge = await Forge.StartAsync(target => target switch
        {
            "/api/v3/repositories/1296269" => new(404, """{"message":"Not Found"}"""),
            "/api/v4/projects/13083" => new(404, """{"message":"404 Project Not Found"}"""),
            "/api/v4/projects/2" => new(200, project.ToJsonString()),
            "/api/v4/projects/2/repository/commits/missing" => new(404, """{"message":"404 Commit Not Found"}"""),
            "/api/v1/repositories/73144" => new(404, """{"message":"not found"}"""),
            "/2.0/repositories/%7B%7D/%7B3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2%7D" => new(404, """{"type":"error"}"""),
            "/dnceng-public/_apis/git/repositories/" + azureId + "?api-version=7.1" => new(404, """{"message":"TF401019"}"""),
            "/a/projects/opendev%2Fbindep" => new(404, "Not found: opendev/bindep"),
            _ => null
        });
        (IForgeAdapter Adapter, ForgeCredential Credential, string Origin, ForgeRepositoryKey Key)[] forges =
        [
            (new GitHubTokenAdapter(new GitHubForgeClient(forge.Http, forge.Origins("/api/v3/"), TimeProvider.System)), new GitHubTokenCredential { Token = "github_pat" },
                "https://github.com", new() { ExternalRepositoryId = "1296269", Name = "octocat/Hello-World" }),
            (new GitLabTokenAdapter(forge.Http, forge.Origins("/api/v4/"), TimeProvider.System), new GitLabTokenCredential { Token = "glpat" },
                "https://gitlab.com", new() { ExternalRepositoryId = "13083", Name = "gitlab-org/gitlab-foss" }),
            (new GiteaTokenAdapter(forge.Http, forge.Origins("/api/v1/")), new GiteaTokenCredential { Username = "Robot", Token = "gitea" },
                "https://codeberg.org", new() { ExternalRepositoryId = "73144", Name = "forgejo/forgejo" }),
            (new BitbucketCloudTokenAdapter(forge.Http, forge.Origins("/2.0/")), new BitbucketCloudTokenCredential { Workspace = "atlassian", Token = "ATCTT" },
                "https://bitbucket.org", new() { ExternalRepositoryId = "{3d76c1e2-d4bb-4baf-a957-ad7ba71f88c2}", Name = "atlassian/atlassian-event" }),
            (new AzureDevOpsTokenAdapter(forge.Http, forge.Origins("/")), new AzureDevOpsTokenCredential { Organization = "dnceng-public", Token = "azure" },
                "https://dev.azure.com", new() { ExternalRepositoryId = azureId, Name = "dnceng-public/public/dotnet-public-wiki" }),
            (new GerritTokenAdapter(forge.Http, forge.Origins("/a/")), new GerritTokenCredential { Username = "robot", Token = "gerrit" },
                "https://review.opendev.org", new() { ExternalRepositoryId = "opendev/bindep", Name = "opendev/bindep" }),
        ];
        foreach (var (adapter, credential, origin, key) in forges)
        {
            var result = Assert.Single(await adapter.ResolveRevisionsAsync(origin, credential, [new() { Repository = key, Reference = "HEAD" }], RevisionResolution.GraphQL, () => true,
                TestContext.Current.CancellationToken));
            Assert.Equal((ForgeErrorCategory.NotFound, true), (result.Failure, result.Missing));
        }
        var gitlab = forges[1].Adapter;
        var unknownRef = Assert.Single(await gitlab.ResolveRevisionsAsync("https://gitlab.com", forges[1].Credential,
            [new() { Repository = new() { ExternalRepositoryId = "2", Name = "gitlab-org/gitlab-foss" }, Reference = "missing" }], RevisionResolution.GraphQL, () => true,
            TestContext.Current.CancellationToken));
        Assert.Equal((ForgeErrorCategory.NotFound, false), (unknownRef.Failure, unknownRef.Missing));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("5000", "false", false)]
    [InlineData("5000", "true", true)]
    public void Bitbucket_near_limit_is_below_the_sync_reserve(string? limit, string? near, bool below)
    {
        using var message = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        if (limit is not null) message.Headers.Add("X-RateLimit-Limit", limit);
        if (near is not null) message.Headers.Add("X-RateLimit-NearLimit", near);
        var observation = ForgeLimitReaders.Bitbucket(new() { Status = message.StatusCode, Headers = message.Headers, Now = DateTimeOffset.UtcNow });
        Assert.Equal(limit is null, observation is null);
        Assert.Equal(below, observation?.Remaining < observation?.Limit * 0.2);
        Assert.Null(observation?.BlockedUntil);
    }

    // Provider clone URLs are reduced to a credential-free https URL on the connection's origin; anything else is rejected.
    [Theory]
    [InlineData("https://forge.example/team/repo.git", "https://forge.example/team/repo.git")]
    [InlineData("https://user@forge.example/team/repo.git", "https://forge.example/team/repo.git")]
    [InlineData("https://user:secret@forge.example/team/repo.git", "https://forge.example/team/repo.git")]
    [InlineData("https://us%40er:se%3Acret@forge.example/team/repo.git", "https://forge.example/team/repo.git")]
    [InlineData("HTTPS://FORGE.EXAMPLE/team/My%20Repo", "https://forge.example/team/My%20Repo")]
    [InlineData("https://forge.example:443/team/repo.git", "https://forge.example/team/repo.git")]
    [InlineData("https://forge.example@evil.example/team/repo.git", null)]
    [InlineData("https://evil.example/forge.example/repo.git", null)]
    [InlineData("https://forge.example.evil.example/team/repo.git", null)]
    [InlineData("https://forge.example:8443/team/repo.git", null)]
    [InlineData("http://forge.example/team/repo.git", null)]
    [InlineData("ssh://git@forge.example/team/repo.git", null)]
    [InlineData("https://forge.example/team/repo.git?token=secret", null)]
    [InlineData("https://forge.example/team/repo.git#secret", null)]
    [InlineData("https://forge.example/team/../../repo.git", null)]
    [InlineData("https://forge.example\\@evil.example/repo.git", null)]
    [InlineData("https://forge.example/team/repo .git", null)]
    [InlineData("https://forge.example/team/repo.git\n", null)]
    [InlineData("https://forge.example/", null)]
    public void Clone_urls_never_keep_userinfo_or_leave_the_origin(string value, string? expected)
    {
        var origin = new ForgeOrigin(ForgeProvider.GitLab, "https://forge.example", "https://forge.example/api/v4/");
        if (expected is null) { Assert.Equal(ForgeErrorCategory.InvalidResponse, Assert.Throws<ForgeFailure>(() => ForgeHttp.CloneUrl(value, origin)).Category); return; }
        Assert.Equal(expected, ForgeHttp.CloneUrl(value, origin));
    }

    // A repository name is an index build input, so its UTF-8 encoding is bounded by the engine's limit, not its character count.
    [Theory]
    [InlineData(254, 'b', true)]
    [InlineData(255, 'b', false)]
    [InlineData(198, 'ł', false)]
    public void Repository_names_are_at_most_the_engine_limit_in_utf8_bytes(int length, char character, bool accepted)
    {
        var name = "a/" + new string(character, length);
        if (accepted) { Assert.Equal(name, ForgeHttp.Name(name, 2, 2)); return; }
        Assert.Equal(ForgeErrorCategory.InvalidResponse, Assert.Throws<ForgeFailure>(() => ForgeHttp.Name(name, 2, 2)).Category);
    }

    // One-segment names (a Gerrit project named "go") are as short as one character.
    [Theory]
    [InlineData("g", 1, true)]
    [InlineData("", 1, false)]
    [InlineData("a/b", 2, true)]
    [InlineData("a/", 2, false)]
    public void Repository_names_are_bounded_by_their_segments(string name, int segments, bool accepted)
    {
        if (accepted) { Assert.Equal(name, ForgeHttp.Name(name, segments, segments)); return; }
        Assert.Equal(ForgeErrorCategory.InvalidResponse, Assert.Throws<ForgeFailure>(() => ForgeHttp.Name(name, segments, segments)).Category);
    }

    [Theory]
    [InlineData("GitHubToken", "https://github.com", "octocat/Hello-World", "octocat/Hello-World")]
    [InlineData("GitHubToken", "https://github.com", " github.com/octocat/Hello-World.git/ ", "octocat/Hello-World")]
    [InlineData("GitHubToken", "https://github.com", "https://github.com/octocat/Hello-World", "octocat/Hello-World")]
    [InlineData("GitHubToken", "https://github.com", "https://gitlab.com/octocat/Hello-World", null)]
    [InlineData("GitHubToken", "https://github.com", "gitlab.com/octocat/Hello-World", null)]
    [InlineData("GitHubToken", "https://github.com", "https://user@github.com/octocat/Hello-World", null)]
    [InlineData("GitHubToken", "https://github.com", "octocat/Hello-World/tree/main", null)]
    [InlineData("GitLabToken", "https://gitlab.example", "https://gitlab.example/group/sub/project.git", "group/sub/project")]
    [InlineData("GitLabToken", "https://gitlab.example", "group/project", "group/project")]
    [InlineData("AzureDevOpsToken", "https://dev.azure.com", "https://dev.azure.com/org/My%20Project/_git/My%20Repo", "org/My Project/My Repo")]
    [InlineData("AzureDevOpsToken", "https://dev.azure.com", "org/My Project/My Repo", "org/My Project/My Repo")]
    [InlineData("AzureDevOpsToken", "https://dev.azure.com", "org/project/_git", null)]
    [InlineData("BitbucketCloudToken", "https://bitbucket.org", "bitbucket.org/workspace/repo", "workspace/repo")]
    [InlineData("BitbucketCloudToken", "https://bitbucket.org", "workspace/repo/extra", null)]
    [InlineData("GerritToken", "https://gerrit.example", "go", "go")]
    [InlineData("GerritToken", "https://gerrit.example", "platform/frameworks/base", "platform/frameworks/base")]
    [InlineData("GerritToken", "https://gerrit.example", "a/tools", "a/tools")]
    [InlineData("GerritToken", "https://gerrit.example", "https://gerrit.example/a/platform/frameworks/base", "platform/frameworks/base")]
    [InlineData("GerritToken", "https://gerrit.example", "https://gerrit.example/platform/build.git", "platform/build")]
    [InlineData("GerritToken", "https://gerrit.example", "gerrit.example/platform/build", "platform/build")]
    [InlineData("GerritToken", "https://gerrit.example", "https://other.example/platform/build", null)]
    public void Pasted_references_are_full_names_on_the_connection_origin(string kind, string origin, string text, string? expected)
    {
        var http = new ForgeHttp(new HttpClient(), new());
        var origins = new ForgeOrigins();
        IForgeAdapter adapter = Enum.Parse<ForgeCredentialKind>(kind) switch
        {
            ForgeCredentialKind.GitHubToken => new GitHubTokenAdapter(new GitHubForgeClient(http, origins, TimeProvider.System)),
            ForgeCredentialKind.GitLabToken => new GitLabTokenAdapter(http, origins, TimeProvider.System),
            ForgeCredentialKind.AzureDevOpsToken => new AzureDevOpsTokenAdapter(http, origins),
            ForgeCredentialKind.GerritToken => new GerritTokenAdapter(http, origins),
            _ => new BitbucketCloudTokenAdapter(http, origins)
        };
        if (expected is null) { Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => adapter.ParseReference(origin, text)).Code); return; }
        Assert.Equal(expected, adapter.ParseReference(origin, text));
    }

    private static string RecordedPath(string name) => Path.Combine(AppContext.BaseDirectory, "Sources", "Forge", "Recorded", name);
    private static Reply Recorded(string name) => new(200, File.ReadAllText(RecordedPath(name)));

    private sealed record Reply(int Status, string Body, bool Next = false, Dictionary<string, string>? Headers = null);

    // A provider stub routed by the raw request target; unknown targets answer 418 so unexpected requests fail the test.
    private sealed class Forge : IAsyncDisposable
    {
        private readonly TestCertificates _certificates = new();
        private HttpsTestServer? _server;
        private HttpClient? _client;
        public ForgeHttp Http { get; private set; } = null!;
        public string? Authorization { get; private set; }
        public string? PrivateToken { get; private set; }

        public static Task<Forge> StartAsync(Func<string, Reply?> route) => StartAsync((target, _) => route(target));
        public static async Task<Forge> StartAsync(Func<string, string, Reply?> route)
        {
            var forge = new Forge();
            forge._server = await HttpsTestServer.StartAsync(forge._certificates, null, _ => { }, app => app.Run(async context =>
            {
                var target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
                using var reader = new StreamReader(context.Request.Body);
                var reply = route(target, await reader.ReadToEndAsync());
                forge.Authorization = context.Request.Headers.Authorization; forge.PrivateToken = context.Request.Headers["PRIVATE-TOKEN"];
                if (reply is null) { context.Response.StatusCode = 418; return; }
                context.Response.StatusCode = reply.Status; context.Response.ContentType = "application/json";
                if (reply.Next) context.Response.Headers.Link = "<https://untrusted.invalid/next>; rel=\"next\"";
                foreach (var (name, value) in reply.Headers ?? []) context.Response.Headers[name] = value;
                await context.Response.WriteAsync(reply.Body);
            }));
            forge._client = new HttpClient(forge._certificates.HttpHandler());
            forge.Http = new ForgeHttp(forge._client, new());
            return forge;
        }

        public ForgeOrigins Origins(string apiPath) => new((_, _) => new Uri(_server!.Address, apiPath).AbsoluteUri);

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_server is not null) await _server.DisposeAsync();
            _certificates.Dispose();
        }
    }
}
