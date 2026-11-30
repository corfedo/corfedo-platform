using Corfedo.Testing.Application.Engine;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Channel.Mcp.Tests.Tools;

[Trait("Category", "Integration")]
public sealed class McpPaginationTests
{
    [Fact]
    public async Task Search_and_tree_pages_forward_limits_preserve_all_results_and_reject_changed_intent()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.First.OnCall = f.Second.OnCall = (input, _) =>
        {
            var start = input.After.IsEmpty ? 0 : input.After[^1] + 1;
            var count = Math.Min((int)input.Options.PageSize, 5 - start);
            return Task.FromResult(new SearchResponse { Page = new()
            {
                Execution = new() { WorkUnits = 5 },
                Next = start + count < 5 ? EngineOrderKeys.File(1, new() { RepositoryId = input.Scope.RepositoryIds[0], FileOrdinal = (uint)(start + count - 1) })
                    : Google.Protobuf.ByteString.Empty,
                ResultType = input.Options.ResultType,
                Results = { Enumerable.Range(start, count).Select(i => new Corfedo.Engine.Protocol.V1.SearchResult { File = new()
                { FileLength = 12, File = new() { Build = input.Builds.Pins()[0], Path = "src/file" + i + ".cs" },
                    ContentMatch = new() { Ranges = { new ByteRange { Start = (ulong)i, End = (ulong)i + 1 } } },
                    Position = new() { RepositoryId = input.Scope.RepositoryIds[0], FileOrdinal = (uint)i },
                    Order = EngineOrderKeys.File(1, new() { RepositoryId = input.Scope.RepositoryIds[0], FileOrdinal = (uint)i }) } }) }
            } });
        };
        f.First.OnListTree = f.Second.OnListTree = (input, _) =>
        {
            var start = input.HasContinuation ? input.Continuation[0] : 0;
            var count = Math.Min((int)input.PageSize, 5 - start);
            var page = new ListTreeResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 5 },
                Entries = { Enumerable.Range(start, count).Select(i => new TreeEntry { Path = "file" + i + ".cs", SizeBytes = 10 }) } };
            if (start + count < 5) page.Continuation = ByteString.CopyFrom([(byte)(start + count)]);
            return Task.FromResult(page);
        };
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-pages");
        var issuer = await world.StartIssuerAsync();
        var token = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-pages"));
        var server = await McpTestServer.StartAsync(world, f, true);
        using var client = McpHttp.Client(server, token.AccessToken);
        string? continuation = null;
        var paths = new List<string>();
        string? repository = null;
        do
        {
            var page = McpHttp.Text(await McpHttp.CallAsync(client, "search_code", new { query = "\"needle\"", limit = 2, continuation }));
            repository ??= Assert.Single(McpText.Headers(page)).Repository;
            var hits = McpText.Paths(page); Assert.InRange(hits.Length, 1, 2);
            paths.AddRange(hits); continuation = McpText.Continuation(page);
            if (continuation is not null)
                Assert.Equal("invalid_argument", McpHttp.Failure(await McpHttp.CallAsync(client, "search_code", new { query = "\"needle\"", limit = 3, continuation })).Code);
        } while (continuation is not null);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => "src/file" + i + ".cs"), paths);
        Assert.All(f.First.Requests.Concat(f.Second.Requests), request => Assert.Equal(2u, request.Options.PageSize));
        var names = new List<string>();
        do
        {
            var page = McpHttp.Text(await McpHttp.CallAsync(client, "list_tree", new { repository, limit = 2, continuation }));
            var entries = McpText.Names(page); Assert.InRange(entries.Length, 1, 2); names.AddRange(entries); continuation = McpText.Continuation(page);
            if (continuation is not null)
                Assert.Equal("invalid_argument", McpHttp.Failure(await McpHttp.CallAsync(client, "list_tree", new { repository, limit = 3, continuation })).Code);
        } while (continuation is not null);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => "file" + i + ".cs"), names);
        Assert.All(f.First.TreeRequests.Concat(f.Second.TreeRequests), request => Assert.Equal(2u, request.PageSize));
    }
}
