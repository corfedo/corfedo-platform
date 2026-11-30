using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Sources;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
// Each test takes a workspace of its own on hosts the class shares.
public sealed class SourceWebApiTests(BrowserHosts hosts) : IClassFixture<BrowserHosts>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A repository without a forge connection: source routes dispatch the Gateway operations, map revisions as decimal strings and
    // reject credential kinds without an adapter and credentials that do not match the kind.
    [Fact]
    public async Task Source_routes_dispatch_the_gateway_operations_and_return_browser_shapes()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        long alpha;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "corfedo/alpha",
                ExternalRepositoryId = "corfedo/alpha", CloneUrl = "https://github.com/corfedo/alpha.git", IndexingEnabled = true,
                LastCheckedAt = DateTimeOffset.UnixEpoch.AddDays(1), LastSeenCommit = new string('a', 40), LastCheckFailure = ForgeErrorCategory.Unreachable,
                LastCheckFailedAt = DateTimeOffset.UnixEpoch.AddDays(1) };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync(Ct);
            alpha = repository.RepositoryId;
            var defaults = new Corfedo.Contracts.Repositories.RepositoryIndexSettings();
            db.RepositoryIndexConfigurations.Add(new() { TenantId = f.Tenant, RepositoryId = alpha, Settings = IndexConfigurationValues.Store(defaults),
                SettingsHash = BuildInputs.Settings(defaults) });
            await db.SaveChangesAsync(Ct);
        }
        var tenant = f.TenantPath;
        var repositoryPath = $"{tenant}/repositories/{alpha}";
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;

        Assert.Empty((await ReadAsync<BrowserForgeConnections>(await f.Get(tenant + "/forge-connections"))).Connections);
        using (var removed = await f.Get(tenant + "/forge-origins")) Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        var github = new BrowserForgeConnectionSave { Provider = BrowserForgeProvider.GitHub, CredentialKind = BrowserForgeCredentialKind.GitHubApp, Name = "GitHub",
            ForgeOrigin = "https://github.com", ExpectedRevision = "0",
            Credential = new() { GitHubApp = new() { AppId = "app", InstallationId = "2", PrivateKeyPem = "key" } } };
        await FailsAsync(await f.Post(tenant + "/forge-connections", github, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Post(tenant + "/forge-connections", github with { Provider = BrowserForgeProvider.GitLab }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Post(tenant + "/forge-connections", github with { Credential = new() }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        var token = github with { CredentialKind = BrowserForgeCredentialKind.GitHubToken, Credential = new() { GitHubToken = new() { Token = "token" } } };
        await FailsAsync(await f.Post(tenant + "/forge-connections", token with { ForgeOrigin = "https://10.0.0.1" }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Post(tenant + "/forge-connections", token with { ForgeOrigin = "https://git.example/path" }, csrf), HttpStatusCode.BadRequest, "invalid_argument");

        await FailsAsync(await f.Post(tenant + "/discovery-rules", new BrowserDiscoveryRuleSave { ForgeConnectionId = Guid.NewGuid(), Name = "All", Owner = "corfedo",
            ExpectedRevision = "0" }, csrf), HttpStatusCode.Forbidden, "permission_denied");
        Assert.Empty((await ReadAsync<BrowserDiscoveryRules>(await f.Get(tenant + "/discovery-rules"))).Rules);
        await FailsAsync(await f.Post(tenant + "/discovery-rules", new BrowserDiscoveryRuleSave { ForgeConnectionId = Guid.NewGuid(), Name = "Listed",
            Repositories = ["corfedo/alpha"], Include = ["corfedo/*"], ExpectedRevision = "0" }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Post($"{tenant}/discovery-rules/preview", new BrowserDiscoveryRulePreviewRequest { ForgeConnectionId = Guid.NewGuid(),
            Exclude = [new string('a', 257)] }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        var mapped = BrowserSourceMapping.Rule(new() { RuleId = Guid.NewGuid(), Revision = 2, ForgeConnectionId = Guid.NewGuid(), Name = "Patterns",
            IncludeArchived = false, Enabled = true, Include = ["corfedo/*"], Exclude = ["*-search"], IndexAutomatically = true, NeverIndexedRepositories = 3 });
        Assert.Equal(["corfedo/*"], mapped.Include); Assert.Equal(["*-search"], mapped.Exclude);
        Assert.Equal((true, 3), (mapped.IndexAutomatically, mapped.NeverIndexedRepositories));
        await FailsAsync(await f.Get($"{tenant}/sync-activity/{Guid.NewGuid()}"), HttpStatusCode.Forbidden, "permission_denied");
        var history = await ReadAsync<BrowserSyncActivity>(await f.Get($"{tenant}/sync-activity?connectionId={Guid.NewGuid()}&kind=ChangeCheck&limit=5"));
        Assert.Empty(history.Runs); Assert.Null(history.NextCursor);
        await FailsAsync(await f.Get($"{tenant}/sync-activity?cursor=invalid"), HttpStatusCode.BadRequest, "invalid_argument");
        var unknown = Guid.NewGuid();
        await FailsAsync(await f.Post($"{tenant}/forge-connections/{unknown}/sync", new BrowserForgeSyncSave { ChangeCheckMinutes = 60, ExpectedRevision = "1" }, csrf),
            HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Post($"{tenant}/forge-connections/{unknown}/sync", new BrowserForgeSyncSave { ChangeCheckMinutes = 5, ExpectedRevision = "1" }, csrf),
            HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Post($"{tenant}/forge-connections/{unknown}/sync/requests", new BrowserForgeSyncRequest { Kind = BrowserSyncKind.ChangeCheck }, csrf),
            HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Get($"{tenant}/forge-connections/{unknown}"), HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Post($"{tenant}/forge-connections/{unknown}/test", new { }, csrf), HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Post($"{tenant}/forge-connections/{unknown}/delete", new BrowserForgeConnectionDelete { ExpectedRevision = "1" }, csrf),
            HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Post($"{tenant}/discovery-rules/{unknown}/delete", new BrowserDiscoveryRuleDelete { ExpectedRevision = "1" }, csrf),
            HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Post($"{tenant}/discovery-rules/preview", new BrowserDiscoveryRulePreviewRequest { ForgeConnectionId = unknown }, csrf),
            HttpStatusCode.Forbidden, "permission_denied");

        var entry = await ReadAsync<BrowserRepository>(await f.Get(repositoryPath));
        Assert.Equal((alpha.ToString(System.Globalization.CultureInfo.InvariantCulture), BrowserForgeProvider.GitHub, "corfedo/alpha", "1", true),
            (entry.RepositoryId, entry.Provider, entry.Name, entry.Revision, entry.IndexingEnabled));
        Assert.Equal((DateTimeOffset.UnixEpoch.AddDays(1), new string('a', 40), BrowserForgeErrorCategory.Unreachable, DateTimeOffset.UnixEpoch.AddDays(1), false),
            (entry.LastCheckedAt, entry.LastSeenCommit, entry.LastCheckFailure, entry.LastCheckFailedAt, entry.FailedAtLatestCommit));
        await FailsAsync(await f.Get($"{tenant}/repositories/alpha"), HttpStatusCode.BadRequest, "invalid_argument");

        var configuration = await ReadAsync<BrowserIndexConfiguration>(await f.Get(repositoryPath + "/index-configuration"));
        Assert.Equal((alpha.ToString(System.Globalization.CultureInfo.InvariantCulture), "1", "HEAD"),
            (configuration.RepositoryId, configuration.Revision, configuration.RefSelector));
        var save = new BrowserIndexConfigurationSave { ExpectedRevision = "1", RefSelector = "refs/heads/main",
            Settings = configuration.Settings with { MaxFileBytes = 512 * 1024 } };
        var changed = await ReadAsync<BrowserIndexConfiguration>(await f.Post(repositoryPath + "/index-configuration", save, csrf));
        Assert.Equal(("2", "refs/heads/main", 512 * 1024), (changed.Revision, changed.RefSelector, changed.Settings.MaxFileBytes));
        await FailsAsync(await f.Post(repositoryPath + "/index-configuration", save, csrf), HttpStatusCode.Conflict, "revision_changed");
        using (var unmapped = await f.Post(repositoryPath + "/index-configuration", new { save.ExpectedRevision, save.RefSelector, save.Settings, Extra = 1 }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, unmapped.StatusCode);

        await FailsAsync(await f.Post(repositoryPath + "/builds", new BrowserIndexBuildRequest { ExpectedConfigurationRevision = "2", IdempotencyKey = Guid.NewGuid() }, csrf),
            HttpStatusCode.Conflict, "conflict");
        await FailsAsync(await f.Get($"{repositoryPath}/builds/{Guid.NewGuid()}"), HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Get($"{tenant}/repositories/alpha/index-configuration"), HttpStatusCode.BadRequest, "invalid_argument");

        var builds = await ReadAsync<BrowserIndexBuildPage>(await f.Get(repositoryPath + "/builds?limit=5"));
        Assert.Empty(builds.Builds); Assert.Null(builds.NextCursor);
        await FailsAsync(await f.Get(repositoryPath + "/builds?cursor=x"), HttpStatusCode.BadRequest, "invalid_argument");
        Assert.Empty((await ReadAsync<BrowserRepositoryConnections>(await f.Get(repositoryPath + "/connections"))).Connections);
        var paused = await ReadAsync<BrowserRepositoryIndexing>(await f.Post(repositoryPath + "/indexing",
            new BrowserRepositoryIndexingSave { ExpectedRevision = "1", Enabled = false }, csrf));
        Assert.Equal((false, "2"), (paused.IndexingEnabled, paused.Revision));
        var pausedRead = await ReadAsync<BrowserRepository>(await f.Get(repositoryPath));
        Assert.Equal((BrowserRepositoryStatus.NotIndexed, false), (pausedRead.Status, pausedRead.IndexingEnabled));
        await FailsAsync(await f.Post(repositoryPath + "/indexing", new BrowserRepositoryIndexingSave { ExpectedRevision = "1", Enabled = true }, csrf),
            HttpStatusCode.Conflict, "revision_changed");
        await FailsAsync(await f.Post(repositoryPath + "/delete", new BrowserRepositoryDeletion { ExpectedRevision = "1" }, csrf), HttpStatusCode.Conflict, "revision_changed");
        using (var deleted = await f.Post(repositoryPath + "/delete", new BrowserRepositoryDeletion { ExpectedRevision = "2" }, csrf))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await FailsAsync(await f.Get(repositoryPath), HttpStatusCode.Forbidden, "permission_denied");
    }

    // A list rule at the contract's bounds, every character JSON-escaped, passes the Web API's body limit and reaches the operation, which
    // refuses the unknown connection; one entry more fails the contract's validation. Other routes keep the default limit.
    [Fact]
    public async Task Discovery_rules_admit_a_list_at_the_contract_bounds()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var rules = f.TenantPath + "/discovery-rules";
        var largest = Enumerable.Range(0, SaveDiscoveryRuleRequest.MaximumListedRepositories)
            .Select(i => $"corfedo/{i}-".PadRight(SaveDiscoveryRuleRequest.MaximumRepositoryLength, '€')).ToArray();
        var save = new BrowserDiscoveryRuleSave { ForgeConnectionId = Guid.NewGuid(), Name = "Listed", Repositories = largest, ExpectedRevision = "0" };
        await FailsAsync(await f.Post(rules, save, csrf), HttpStatusCode.Forbidden, "permission_denied");
        await FailsAsync(await f.Post($"{rules}/{Guid.NewGuid()}", save with { ExpectedRevision = "1" }, csrf), HttpStatusCode.Forbidden, "permission_denied");
        var tooMany = Enumerable.Range(0, SaveDiscoveryRuleRequest.MaximumListedRepositories + 1).Select(i => $"corfedo/{i}").ToArray();
        await FailsAsync(await f.Post(rules, save with { Repositories = tooMany }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        using var preview = await f.Post(rules + "/preview", new BrowserDiscoveryRulePreviewRequest { ForgeConnectionId = Guid.NewGuid(),
            Include = [new string('a', 32 * 1024)] }, csrf);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, preview.StatusCode);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
            return (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;
        }
    }

    private static async Task FailsAsync(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
            Assert.Equal(error, JsonSerializer.Deserialize<BrowserFailure>(body, Json)!.Error);
        }
    }
}
