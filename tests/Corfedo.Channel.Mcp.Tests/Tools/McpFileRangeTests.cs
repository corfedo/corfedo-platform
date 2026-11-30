namespace Corfedo.Channel.Mcp.Tests.Tools;

[Trait("Category", "Integration")]
public sealed class McpFileRangeTests
{
    // read_file sends a one-based line range (from line 1 when only end_line is given, to the file end when end_line is omitted) with the
    // fixed 64 KiB bound; without a range it reads the whole file.
    [Fact]
    public async Task Line_ranges_map_to_engine_line_reads()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(EngineReadResponses.Found(request, "one\ntwo\nthree\n"));
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-file-ranges");
        var issuer = await world.StartIssuerAsync();
        var token = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-file-ranges"));
        var server = await McpTestServer.StartAsync(world, f, true);
        using var client = McpHttp.Client(server, token.AccessToken);
        var page = McpHttp.Text(await McpHttp.CallAsync(client, "search_code", new { query = "\"needle\"" }));
        var repository = McpText.Headers(page)[0].Repository; var path = McpText.Paths(page)[0];
        async Task<string> Read(object arguments) => McpHttp.Text(await McpHttp.CallAsync(client, "read_file", arguments));
        Assert.EndsWith("lines 1-3 of 3)\n1\tone\n2\ttwo\n3\tthree\n", await Read(new { repository, path }));
        Assert.EndsWith("lines 2-3 of 3)\n2\ttwo\n3\tthree\n", await Read(new { repository, path, start_line = 2 }));
        Assert.EndsWith("lines 2-2 of 3)\n2\ttwo\n", await Read(new { repository, path, start_line = 2, end_line = 2 }));
        Assert.EndsWith("lines 1-1 of 3)\n1\tone\n", await Read(new { repository, path, end_line = 1 }));
        var calls = f.First.FileRequests.Concat(f.Second.FileRequests).ToArray();
        Assert.Equal([(1u, (uint?)1u, 65536u), (2u, null, 65536u), (2u, 2u, 65536u)],
            calls.Where(x => x.RangeCase == Corfedo.Engine.Protocol.V1.ReadFileRequest.RangeOneofCase.Lines)
                .Select(x => (x.Lines.Start, x.Lines.HasEnd ? x.Lines.End : (uint?)null, x.MaxBytes)).Order());
        foreach (var invalid in new object[] { new { repository, path, max_bytes = 100 }, new { repository, path, start_line = 0 }, new { repository, path, start_line = 3, end_line = 1 } })
            Assert.Equal("invalid_argument", McpHttp.Failure(await McpHttp.CallAsync(client, "read_file", invalid)).Code);
        Assert.Equal(calls.Length, f.First.FileRequests.Count + f.Second.FileRequests.Count);
    }
}
