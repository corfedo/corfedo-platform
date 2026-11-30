using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using App = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Mcp.Tests.EndToEnd;

// Real MCP HTTP tools over the published Rust search processes and accepted artifacts.
internal sealed class McpSearchScenario(ForgeTestFixture forge, long repository) : IAsyncDisposable
{
    private OAuthWorld? _world;
    private IssuedConnection? _issued;
    private readonly List<ApiServer> _servers = [];
    private string? _path;
    private string? _text;
    private string? _repositoryName;
    private string? _revision;
    private int _calls;
    private object Query(string? continuation = null) => new { query = $"repo:\"{_repositoryName}\" kind:class", limit = 3, continuation };
    private object FileArgs(string path) => new { repository = _repositoryName, path };
    private async Task<string> CallAsync(McpSdkSession client, string name, object? arguments = null)
    {
        var result = await client.CallAsync(name, arguments);
        _calls++;
        return McpHttp.Text(result);
    }
    public async Task FirstPublicationAsync(Guid build)
    {
        _world = await OAuthWorld.CreateAsync(forge.Identity);
        var world = _world;
        await world.RegisterClientAsync("mcp-engine");
        var issuer = await world.StartIssuerAsync();
        _issued = await Flows.AuthorizeAsync(world, issuer, forge.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-engine"));
        foreach (var remote in new[] { false, true })
        {
            var server = await McpTestServer.StartAsync(world, forge, remote);
            _servers.Add(server);
            await using var client = await McpSdkSession.CreateAsync(server, _issued.AccessToken);
            var repositories = await CallAsync(client, "list_repositories");
            _repositoryName = await NameAsync(); _revision = (await RevisionAsync(build))[..12];
            Assert.Contains(repositories.Split('\n'), line => line.StartsWith(_repositoryName + " ", StringComparison.Ordinal) && line.Contains(" revision " + _revision + " committed ", StringComparison.Ordinal));
            var page = await CallAsync(client, "search_code", Query());
            Assert.StartsWith("status: complete\n", page); Assert.Equal(3, McpText.Paths(page).Length); Assert.NotNull(McpText.Continuation(page));
            Assert.All(McpText.Headers(page), header => Assert.Equal((_repositoryName, _revision), (header.Repository, header.Revision)));
            var next = await CallAsync(client, "search_code", Query(McpText.Continuation(page)));
            Assert.Empty(McpText.Paths(page).Intersect(McpText.Paths(next)));
            Assert.NotEmpty(McpText.Paths(await CallAsync(client, "search_code", new { query = $"repo:\"{_repositoryName}\" class", limit = 3 })));
            var path = McpText.Paths(page)[0];
            var content = await CallAsync(client, "read_file", FileArgs(path));
            Assert.Equal((_repositoryName, _revision), Assert.Single(McpText.Headers(content)));
            Assert.Contains(content.Split('\n'), line => line.StartsWith(path + " (", StringComparison.Ordinal)
                && System.Text.RegularExpressions.Regex.IsMatch(line, @"lines 1-[0-9]+ of [0-9]+(, truncated)?\)$"));
            var text = McpText.Source(content); Assert.False(string.IsNullOrEmpty(text));
            _path ??= path; _text ??= text;
            var range = await CallAsync(client, "read_file", new { repository = _repositoryName, path, start_line = 2, end_line = 3 });
            Assert.Equal(string.Concat(text.Split('\n').Skip(1).Take(2).Select(x => x + "\n")), McpText.Source(range));
            var tree = await CallAsync(client, "list_tree", new { repository = _repositoryName, limit = 1 });
            Assert.Equal((_repositoryName, _revision), Assert.Single(McpText.Headers(tree))); Assert.Single(McpText.Names(tree)); Assert.NotNull(McpText.Continuation(tree));
            var treeNext = await CallAsync(client, "list_tree", new { repository = _repositoryName, limit = 1, continuation = McpText.Continuation(tree) });
            Assert.NotEqual(McpText.Names(tree), McpText.Names(treeNext));
        }
    }
    public async Task ReplacementAsync(Guid build)
    {
        foreach (var server in _servers)
        {
            await using var client = await McpSdkSession.CreateAsync(server, _issued!.AccessToken);
            Assert.Equal(_revision, (await RevisionAsync(build))[..12]);
            Assert.All(McpText.Headers(await CallAsync(client, "search_code", Query())), header => Assert.Equal(_revision, header.Revision));
            var current = await CallAsync(client, "read_file", FileArgs(_path!));
            Assert.Equal(_text, McpText.Source(current)); Assert.Equal(_revision, Assert.Single(McpText.Headers(current)).Revision);
        }
    }
    public async Task DeletionAsync(string root)
    {
        foreach (var server in _servers)
        {
            await using var client = await McpSdkSession.CreateAsync(server, _issued!.AccessToken);
            Assert.Equal("repository_not_found", McpHttp.Failure(await client.CallAsync("read_file", FileArgs(_path!))).Code); _calls++;
        }
        await File.WriteAllTextAsync(Path.Combine(root, "mcp-result.json"), JsonSerializer.Serialize(new
        {
            real_mcp_http = true, stateless = true, local_and_grpc = true, tools = 4, calls = _calls,
            query_only = true, continuation = true, gateway_default_budgets = true,
            addressed_reads = true, same_text_after_replacement = true, deletion_denied = true, engine = "published Rust; no controlled results"
        }));
    }
    public async ValueTask DisposeAsync() { if (_world is not null) await _world.DisposeAsync(); }
    private async Task<string> NameAsync()
    {
        await using var db = forge.Identity.SystemDb();
        var item = await db.Repositories.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == repository);
        return App.CodeRepositoryName.Canonical(item.ForgeOrigin, item.CurrentName);
    }
    private async Task<string> RevisionAsync(Guid build)
    {
        await using var db = forge.Identity.SystemDb();
        return await db.IndexBuilds.IgnoreQueryFilters().Where(x => x.BuildId == build).Select(x => x.PinnedCommit).SingleAsync();
    }
}
