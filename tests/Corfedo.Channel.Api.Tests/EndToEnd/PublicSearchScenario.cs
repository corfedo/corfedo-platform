using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Api.Tests.EndToEnd;

// Real public HTTP reads over accepted artifacts and published Rust processes; evidence contains identities and outcomes only.
internal sealed class PublicSearchScenario(ForgeTestFixture forge, long repository) : IAsyncDisposable
{
    private OAuthWorld? _world;
    private IssuerServer? _issuer;
    private IssuedConnection? _issued;
    private IssuedConnection? _independent;
    private IssuedConnection? _foreign;
    private readonly List<ApiServer> _servers = [];
    private string? _name;
    private string? _revision;
    private string? _path;
    private byte[]? _bytes;
    private int _operations;
    private Api.SearchScope Scope => new() { Repositories = [new Api.RepositoryIdSelector { RepositoryId = repository.ToString(System.Globalization.CultureInfo.InvariantCulture) }] };
    private Api.SearchCode Query(string? continuation = null) => new()
    {
        Query = "kind:class",
        Scope = Scope, Options = new() { PageSize = 3, SnippetBytes = 128 }, Continuation = continuation
    };
    private HttpClient Client(ApiServer server, string? token = null)
    {
        token ??= _issued!.AccessToken;
        var client = server.Client(host: OAuthClient.Host(token)); client.DefaultRequestHeaders.Authorization = new("Bearer", token); return client;
    }
    private async Task<T> PostAsync<T>(HttpClient client, string path, object request)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/" + path, request, ApiJson.Options);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); _operations++;
        return (await response.Content.ReadFromJsonAsync<T>(ApiJson.Options))!;
    }
    private async Task ErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiFailure>(ApiJson.Options))!;
        Assert.Equal(code, error.Code); Assert.Equal(error.CorrelationId, response.Headers.GetValues("X-Correlation-ID").Single()); _operations++;
    }
    public async Task FirstPublicationAsync(Guid build)
    {
        _world = await OAuthWorld.CreateAsync(forge.Identity);
        await _world.RegisterClientAsync();
        _issuer = await _world.StartIssuerAsync();
        _issued = await Flows.AuthorizeAsync(_world, _issuer, forge.Identity.Tenant);
        _independent = await Flows.AuthorizeAsync(_world, _issuer, forge.Identity.Tenant);
        _foreign = await Flows.AuthorizeAsync(_world, _issuer, forge.Identity.OtherTenant);
        Guid[] browserSessions = [_issued.Session, _independent.Session, _foreign.Session];
        await using (var db = forge.Identity.SystemDb())
        {
            foreach (var session in await db.AuthenticationSessions.Where(item => browserSessions.Contains(item.SessionId)).ToArrayAsync())
                session.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        foreach (var remote in new[] { false, true })
        {
            var server = await _world.StartApiAsync(
                overrides: builder => builder.ReplaceGateway(PlatformRole.Api, forge.Gateway(remote, InvocationChannel.Api)));
            _servers.Add(server);
            using var client = Client(server);
            var info = (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options))!;
            Assert.Equal(_issued.Connection, info.ClientConnectionId); Assert.Equal(forge.Identity.Tenant, info.TenantId);
            Assert.Equal(["MetadataRead", "CodeRead"], info.Permissions.Repository); Assert.Equal(Api.ConnectionSelectionMode.All, info.RepositorySelection.Mode); Assert.Equal(0, info.RepositorySelection.Count);
            var listed = Assert.Single((await client.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories", ApiJson.Options))!.Repositories,
                item => item.RepositoryId == Scope.Repositories!.OfType<Api.RepositoryIdSelector>().Single().RepositoryId);
            _name = await NameAsync(); _revision = await RevisionAsync(build); Assert.Equal((_name, _revision), (listed.Name, listed.Revision));
            Assert.NotEmpty((await PostAsync<Api.ScopeNameSuggestions>(client, "scope/lookup", new Api.LookupScopeNames())).Matches);
            var page = await PostAsync<Api.CodeSearchPage>(client, "search", Query());
            Assert.Equal(Api.CodeSearchStatus.Complete, page.Status); Assert.Equal(3, page.Results.Count); Assert.NotNull(page.Continuation);
            Assert.All(page.Results, hit => Assert.Equal((_name, _revision), Source(hit)));
            var next = await PostAsync<Api.CodeSearchPage>(client, "search", Query(page.Continuation));
            Assert.Equal(3, next.Results.Count); Assert.Empty(page.Results.Select(Identity).Intersect(next.Results.Select(Identity)));
            foreach (var text in new[] { "class", "/namespace\\s+Octokit/" })
            {
                var textPage = await PostAsync<Api.CodeSearchPage>(client, "search", Query() with { Query = text });
                Assert.Equal(Api.CodeSearchStatus.Complete, textPage.Status); Assert.NotEmpty(textPage.Results);
            }
            var path = Assert.IsType<Api.CodeFileSearchResult>(page.Results[0]).Path;
            var file = new Api.ReadCodeFile { Repository = _name, Path = path, MaximumBytes = 1048576 };
            var content = await PostAsync<Api.CodeFileResult>(client, "code/file", file);
            Assert.Equal(Api.CodeReadStatus.Found, content.Status); Assert.Equal((_name, path, _revision), (content.Repository, content.Path, content.Revision)); Assert.NotEmpty(content.Content);
            var shortName = await PostAsync<Api.CodeFileResult>(client, "code/file", file with { Repository = _name[(_name.IndexOf('/') + 1)..], Revision = _revision[..7] });
            Assert.Equal((Api.CodeReadStatus.Found, _name, _revision), (shortName.Status, shortName.Repository, shortName.Revision)); Assert.Equal(content.Content, shortName.Content);
            var lines = await PostAsync<Api.CodeFileResult>(client, "code/file", file with { Lines = new() { Start = 2, End = 3 } });
            Assert.Equal(new Api.CodeLineRange { Start = 2, End = 3 }, lines.Lines);
            Assert.True(content.Content.AsSpan(int.Parse(lines.Bytes!.Start), lines.Content.Length).SequenceEqual(lines.Content), "Line reads must match the file bytes.");
            _path ??= path; _bytes ??= content.Content;
            var symbols = await PostAsync<Api.CodeSymbolPage>(client, "code/symbols", new Api.ListCodeSymbols { Repository = _name, Path = path, PageSize = 1000 });
            Assert.Equal(Api.CodeReadStatus.Found, symbols.Status); Assert.Equal(_revision, symbols.Revision);
            var target = symbols.Symbols.First(symbol => symbol.Kind == Api.CodeSymbolKind.Class);
            var tree = await PostAsync<Api.CodeTreePage>(client, "code/tree", new Api.ListCodeTree { Repository = _name, PageSize = 1 });
            Assert.Equal(Api.CodeReadStatus.Found, tree.Status); Assert.Single(tree.Entries); Assert.NotNull(tree.Continuation);
            var treeNext = await PostAsync<Api.CodeTreePage>(client, "code/tree", new Api.ListCodeTree { Repository = _name, PageSize = 1, Continuation = tree.Continuation });
            Assert.NotEqual(tree.Entries[0].Path, Assert.Single(treeNext.Entries).Path);
            var chunks = await PostAsync<Api.CodeChunkResult>(client, "code/chunks", new Api.ReadCodeChunks { Repository = _name, Path = path,
                Spans = [target.Bytes] });
            Assert.Equal(Api.CodeReadStatus.Found, chunks.Status); Assert.NotEmpty(chunks.Chunks);
            foreach (var chunk in chunks.Chunks)
                Assert.True(content.Content.AsSpan(int.Parse(chunk.Bytes.Start), int.Parse(chunk.Bytes.End) - int.Parse(chunk.Bytes.Start))
                    .SequenceEqual(System.Text.Encoding.UTF8.GetBytes(chunk.Content)), "Chunk bytes must match the file.");
            var lookup = await PostAsync<Api.CodeSymbolLookupPage>(client, "symbols/lookup", new Api.LookupCodeSymbols { Name = target.Name, Kind = Api.CodeDeclarationKind.Class, Scope = Scope });
            Assert.Contains(lookup.Matches, item => item.Path == path && item.Revision == _revision && item.Symbol?.Id == target.Id && item.Symbol.Name == target.Name);
            var prefix = target.Name[..Math.Min(3, target.Name.Length)];
            var complete = await PostAsync<Api.CodeCompletions>(client, "completions", new Api.CompleteCode { Field = Api.CodeCompletionField.Symbol, Prefix = prefix, Scope = Scope });
            Assert.NotEmpty(complete.Suggestions); Assert.All(complete.Suggestions, item => Assert.StartsWith(prefix, item, StringComparison.Ordinal));
            var partial = await PostAsync<Api.CodeSearchPage>(client, "search", Query() with { Options = new() { PageSize = 3, MaximumWorkUnits = "1" } });
            Assert.Equal(Api.CodeSearchStatus.Partial, partial.Status); Assert.Contains(Api.SearchPartialReason.WorkLimit, partial.Execution!.PartialReasons);
            using var independent = Client(server, _independent.AccessToken);
            using (var response = await independent.PostAsJsonAsync("/api/v1/search", Query(page.Continuation), ApiJson.Options))
                await ErrorAsync(response, HttpStatusCode.BadRequest, "invalid_argument");
            Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeFileResult>(independent, "code/file", file)).Status);
            using var foreign = Client(server, _foreign.AccessToken); foreign.DefaultRequestHeaders.Add("X-Tenant-Id", forge.Identity.Tenant.ToString());
            Assert.Empty((await foreign.GetFromJsonAsync<Api.RepositoryPage>("/api/v1/repositories", ApiJson.Options))!.Repositories);
            // Another tenant's repository name is indistinguishable from an unknown one.
            using (var response = await foreign.PostAsJsonAsync("/api/v1/code/file", file, ApiJson.Options))
                await ErrorAsync(response, HttpStatusCode.NotFound, "repository_not_found");
            // Another tenant's repository ID selects nothing, as an unknown ID does: an empty page that reports the selector as ignored.
            var foreignPage = await PostAsync<Api.CodeSearchPage>(foreign, "search", Query());
            Assert.Equal(Api.CodeSearchStatus.Complete, foreignPage.Status); Assert.Empty(foreignPage.Results);
            Assert.Equal(Scope.Repositories![0], Assert.IsType<Api.IgnoredRepositorySelection>(Assert.Single(foreignPage.Scope!.Ignored)).Selector);
            using var refreshClient = _issuer.Client();
            var refresh = await OAuthClient.RefreshAsync(refreshClient, _issued.RefreshToken);
            Assert.True(refresh.Succeeded, refresh.Error);
            client.DefaultRequestHeaders.Authorization = new("Bearer", refresh.AccessToken);
            Assert.Equal(info.ClientConnectionId, (await client.GetFromJsonAsync<Api.ConnectionInfo>("/api/v1/connection", ApiJson.Options))!.ClientConnectionId);
            Assert.Equal(3, (await PostAsync<Api.CodeSearchPage>(client, "search", Query(page.Continuation))).Results.Count);
            _issued = _issued with { AccessToken = refresh.AccessToken ?? throw new InvalidOperationException("Refresh access token is required."),
                RefreshToken = refresh.RefreshToken ?? throw new InvalidOperationException("Refresh rotation is required.") };
        }
    }
    public async Task ReplacementAsync(Guid build)
    {
        foreach (var server in _servers)
        {
            using var client = Client(server);
            var page = await PostAsync<Api.CodeSearchPage>(client, "search", Query());
            // The replacement build has the same commit, so a read of the original revision resolves to the serving build.
            Assert.Equal(_revision, await RevisionAsync(build));
            Assert.All(page.Results, hit => Assert.Equal((_name, _revision), Source(hit)));
            var old = await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = _name!, Path = _path!, Revision = _revision, MaximumBytes = 1048576 });
            Assert.Equal((Api.CodeReadStatus.Found, _revision), (old.Status, old.Revision));
            Assert.True(_bytes!.AsSpan().SequenceEqual(old.Content), "A read of the same revision must return the original file bytes.");
        }
    }
    public async Task DeletionAsync(string root)
    {
        foreach (var server in _servers)
        {
            using var client = Client(server);
            using var response = await client.PostAsJsonAsync("/api/v1/code/file", new Api.ReadCodeFile { Repository = _name!, Path = _path! }, ApiJson.Options);
            await ErrorAsync(response, HttpStatusCode.NotFound, "repository_not_found");
        }
        await File.WriteAllTextAsync(Path.Combine(root, "public-api-result.json"), JsonSerializer.Serialize(new
        {
            real_public_http = true, local_and_grpc = true, browser_session_required = false, catalogue_operations = 13,
            search_continuation = true, refresh_same_connection = true, revoked_browser_sessions = true, text_and_regex_queries = true, addressed_reads = true, same_revision_after_replacement = true,
            partial_work_limit = true, tenant_isolation = true, independent_reference_reuse = true, deletion_denied = true,
            requests = _operations, engine_results = "published engine; no controlled results"
        }));
    }
    public async ValueTask DisposeAsync() { if (_world is not null) await _world.DisposeAsync(); }
    private static (string, string) Source(Api.CodeSearchResult result)
    { var hit = Assert.IsType<Api.CodeFileSearchResult>(result); return (hit.Repository, hit.Revision); }
    private static string Identity(Api.CodeSearchResult result)
    { var hit = Assert.IsType<Api.CodeFileSearchResult>(result); return $"{hit.Repository}@{hit.Revision}:{hit.Path}"; }
    private async Task<string> NameAsync()
    {
        await using var db = forge.Identity.SystemDb();
        var item = await db.Repositories.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == repository);
        return Corfedo.Contracts.Search.CodeRepositoryName.Canonical(item.ForgeOrigin, item.CurrentName);
    }
    private async Task<string> RevisionAsync(Guid build)
    {
        await using var db = forge.Identity.SystemDb();
        return await db.IndexBuilds.IgnoreQueryFilters().Where(x => x.BuildId == build).Select(x => x.PinnedCommit).SingleAsync();
    }
}
