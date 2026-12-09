using System.Text.Json;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Features.Tests.Search.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class ClassicSubstringSearchTests
{
    [Fact(Explicit = true)]
    public async Task Canonical_queries_use_real_Rust_matching_through_local_and_remote_Gateways()
    {
        await using var fixture = await ClassicEngineFixture.CreateAsync();
        var calls = fixture.Calls;
        var goldens = new (string Query, string[] Files)[]
        {
            ("\"client\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt", "1:tests/Case.cs", "2:src/client.cs"]),
            ("\"ichatclient\"", ["1:src/IChatClient.cs"]), ("\"chat\"", ["1:src/IChatClient.cs"]),
            ("\"lient\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt", "1:tests/Case.cs", "2:src/client.cs"]),
            ("\"client\" \"call\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt"]),
            ("\"client call\"", ["1:src/space.txt"]), ("\"client.call()\"", ["1:src/IChatClient.cs"]),
            ("\"Client\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt", "1:tests/Case.cs", "2:src/client.cs"]), ("\"Client\" \"call\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt"]),
            ("case:yes \"Client\"", ["1:src/IChatClient.cs"]), ("case:yes \"Client\" \"call\"", ["1:src/IChatClient.cs"]),
            ("case:no \"Client\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt", "1:tests/Case.cs", "2:src/client.cs"]),
            ("case:yes \"client\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt", "2:src/client.cs"]),
            ("file:client", ["1:src/IChatClient.cs", "1:src/client_empty.cs", "2:src/client.cs"]),
            ("f:client", ["1:src/IChatClient.cs", "1:src/client_empty.cs", "2:src/client.cs"]),
            ("file:^src/.*\\.cs$", ["1:src/IChatClient.cs", "1:src/client_empty.cs", "1:src/separate.cs", "2:src/call.cs", "2:src/client.cs"]),
            ("/client\\.call\\(\\)/", ["1:src/IChatClient.cs"]), ("/client\\.call\\(\\)/ -file:separate", ["1:src/IChatClient.cs"]),
            ("\"client\" NOT \"call\"", ["1:tests/Case.cs", "2:src/client.cs"]), ("\"client\" OR \"call\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:src/space.txt", "1:tests/Case.cs", "2:src/call.cs", "2:src/client.cs"]),
            ("\"client\" -f:^src/", ["1:tests/Case.cs"]), ("lang:c# \"client\"", ["1:src/IChatClient.cs", "1:src/separate.cs", "1:tests/Case.cs", "2:src/client.cs"]),
            ("type:path", ["1:src/IChatClient.cs", "1:src/client_empty.cs", "1:src/separate.cs", "1:src/space.txt", "1:src/trigrams.txt", "1:tests/Case.cs", "2:src/call.cs", "2:src/client.cs", "3:src/empty.txt"])
        };
        var assertions = 0;
        foreach (var remote in new[] { false, true })
        {
            var gateway = calls.Serving.Forge.Search(remote);
            foreach (var (query, expected) in goldens)
            {
                var rows = await PagesAsync(gateway, new SearchCodeRequest { Query = query,
                    Options = new() { PageSize = 2, SnippetBytes = 0 } }, calls.Authority, TestContext.Current.CancellationToken);
                Assert.Equal(expected.Order(), rows.Cast<CodeFileSearchResult>().Select(f => Key(fixture, f)).Order());
                if (query.StartsWith("file:", StringComparison.Ordinal) || query.StartsWith("f:", StringComparison.Ordinal) || query == "type:path")
                    Assert.All(rows.Cast<CodeFileSearchResult>(), f => Assert.Null(f.ContentMatch));
                assertions++;
            }
            foreach (var pageSize in new[] { 1, 2, 100 })
            {
                // type:path matches pattern terms against paths, not content.
                var paths = await PagesAsync(gateway, new() { Query = "client type:path",
                    Options = new() { PageSize = pageSize } }, calls.Authority, TestContext.Current.CancellationToken);
                Assert.Equal(new[] { "1:src/IChatClient.cs", "1:src/client_empty.cs", "2:src/client.cs" }.Order(), paths.Cast<CodeFileSearchResult>().Select(f => Key(fixture, f)).Order());
                Assert.All(paths.Cast<CodeFileSearchResult>(), f => Assert.Null(f.ContentMatch));
                // select:repo gives repositories containing matches; type:repo matches repository names (repositories 2–4 are corfedo/repo43–45).
                foreach (var (query, expected) in new (string, int[])[]
                    { ("\"client\" select:repo", [1, 2]), ("\"client\" \"call\" select:repo", [1]), ("select:repo", [1, 2, 3]),
                      ("type:repo /repo4[34]$/", [2, 3]), ("type:repo REPO45", [4]), ("type:repo /repo4[345]$/ -repo:45$", [2, 3]) })
                {
                    var repositories = await PagesAsync(gateway, new() { Query = query,
                        Options = new() { PageSize = pageSize } }, calls.Authority, TestContext.Current.CancellationToken);
                    Assert.Equal(expected.Select(id => fixture.Repositories[id]).Order(), repositories.Cast<CodeRepositorySearchResult>().Select(r => r.RepositoryId).Order());
                    Assert.All(repositories.Cast<CodeRepositorySearchResult>(), r => Assert.Equal(fixture.Names[r.RepositoryId], r.Repository));
                    assertions++;
                }
            }
            foreach (var (query, expected) in new (string, CodeByteRange[])[]
                { ("\"client\"", [new() { Start = 5, End = 11 }, new() { Start = 12, End = 18 }]), ("\"client.call()\"", [new() { Start = 12, End = 25 }]) })
            {
                var page = (await gateway.InvokeAsync(new SearchCodeRequest { Query = query, Options = new() { SnippetBytes = 0 } }, calls.Authority, TestContext.Current.CancellationToken)).Page;
                var file = page.Results.Cast<CodeFileSearchResult>().Single(f => f.Path == "src/IChatClient.cs");
                Assert.Equal(expected, file.ContentMatch!.Ranges); Assert.Empty(file.ContentMatch.Chunks);
                Assert.False(file.ContentMatch.RangesTruncated);
                var capped = (await gateway.InvokeAsync(new SearchCodeRequest { Query = query,
                    Options = new() { SnippetBytes = 0, MaxRangesPerHit = 1 } }, calls.Authority, TestContext.Current.CancellationToken)).Page;
                var cap = capped.Results.Cast<CodeFileSearchResult>().Single(f => f.Path == file.Path).ContentMatch!;
                Assert.Equal(expected.Take(1), cap.Ranges); Assert.Equal(expected.Length > 1, cap.RangesTruncated);
                Assert.Equal(CodeSearchStatus.Complete, capped.Status);
                assertions++;
            }
            var narrowed = calls.Authority with { Selection = new() { Repositories = new() { Mode = ResourceSelectionMode.Only,
                Ids = [fixture.Repositories[2]] } } };
            var protectedFiles = await PagesAsync(gateway, new() { Query = "file:client type:path" }, narrowed, TestContext.Current.CancellationToken);
            Assert.Equal("2:src/client.cs", Key(fixture, Assert.IsType<CodeFileSearchResult>(Assert.Single(protectedFiles))));
            var protectedNames = await PagesAsync(gateway, new() { Query = "type:repo" }, narrowed, TestContext.Current.CancellationToken);
            Assert.Equal(fixture.Repositories[2], Assert.IsType<CodeRepositorySearchResult>(Assert.Single(protectedNames)).RepositoryId);
            var protectedRepositories = await PagesAsync(gateway, new() { Query = "select:repo" }, narrowed, TestContext.Current.CancellationToken);
            Assert.Equal(fixture.Repositories[2], Assert.IsType<CodeRepositorySearchResult>(Assert.Single(protectedRepositories)).RepositoryId);
            var request = new SearchCodeRequest { Query = "\"client\"", Options = new() { PageSize = 1 } };
            var first = (await gateway.InvokeAsync(request, calls.Authority, TestContext.Current.CancellationToken)).Page;
            Assert.NotNull(first.Continuation);
            // A request of another projection reads keys of another layout and answers as expired; one changed within its projection
            // is an invalid argument.
            foreach (var (changed, code) in new[]
                { (request with { Query = "\"client\" select:repo" }, FailureCode.ContinuationExpired),
                  (request with { Options = request.Options! with { MaxRangesPerHit = 1 } }, FailureCode.InvalidArgument),
                  (request with { Query = "case:yes \"client\"" }, FailureCode.InvalidArgument) })
                Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(changed with { Continuation = first.Continuation }, calls.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        Assert.Empty(calls.First.HydrateRequests); Assert.Empty(calls.Second.HydrateRequests);
        Assert.Empty(calls.First.FileRequests); Assert.Empty(calls.Second.FileRequests);
        Assert.Empty(calls.First.ChunkRequests); Assert.Empty(calls.Second.ChunkRequests);
        if (Environment.GetEnvironmentVariable("CORFEDO_TEST_CLASSIC_EVIDENCE") is { } output)
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { fixture.BinarySha256, fixture.CorpusSha256,
                assertions, localAndRemote = true, realRustNode = true, authenticatedTlsGateway = true,
                implicitHydrations = 0, repositories = fixture.Repositories }, new JsonSerializerOptions { WriteIndented = true }), TestContext.Current.CancellationToken);
    }
    // file: values map to path literals only where the engine's literal and regex select the same paths: case-insensitive literals fold
    // ASCII only, while case-insensitive regexes also fold k to U+212A, s to U+017F and non-ASCII letters.
    [Fact(Explicit = true)]
    public async Task Path_literal_fast_path_selects_the_same_paths_as_the_regex()
    {
        string[] corpus = ["docs/Kit.md", "docs/kit.md", "docs/\u212Ait.md", "src/Sync.cs", "src/sync.cs", "src/\u017Fync.cs"];
        await using var fixture = await ClassicEngineFixture.CreateAsync(
            [.. corpus.Select(path => (1, path, "x\n")),
             .. new[] { "lib/Doc.txt", "lib/DOC.txt", "lib/\u00C4rger.txt", "lib/\u00E4rger.txt" }.Select(path => (2, path, "x\n")), (3, "README", "x\n")]);
        var calls = fixture.Calls;
        foreach (var remote in new[] { false, true })
        {
            var gateway = calls.Serving.Forge.Search(remote);
            async Task<string[]> Paths(string query) =>
                [.. (await PagesAsync(gateway, new() { Query = query }, calls.Authority, TestContext.Current.CancellationToken))
                    .Cast<CodeFileSearchResult>().Select(f => Key(fixture, f)).Order(StringComparer.Ordinal)];
            Task<string[]> Text(string text) => Paths(text);
            // type:path words are case-insensitive path literals.
            Task<string[]> Literal(string text) => Paths("type:path " + text);

            // Literal-eligible values: the mapped literal equals the same value kept as a regex by a non-capturing group.
            foreach (var (query, expected) in new (string, string[])[]
            {
                ("doc", ["1:docs/Kit.md", "1:docs/kit.md", "1:docs/\u212Ait.md", "2:lib/DOC.txt", "2:lib/Doc.txt"]),
                ("readme", ["3:README"]), ("rger", ["2:lib/\u00C4rger.txt", "2:lib/\u00E4rger.txt"]),
                ("case:yes Kit", ["1:docs/Kit.md"]), ("case:yes kit", ["1:docs/kit.md"]), ("case:yes ync", ["1:src/Sync.cs", "1:src/sync.cs", "1:src/\u017Fync.cs"]),
                ("case:yes \u00E4rger", ["2:lib/\u00E4rger.txt"]), ("case:yes \u212Ait", ["1:docs/\u212Ait.md"])
            })
            {
                var (prefix, value) = query.StartsWith("case:yes ", StringComparison.Ordinal) ? ("case:yes ", query[9..]) : ("", query);
                Assert.Equal(expected.Order(StringComparer.Ordinal), await Text(prefix + "file:" + value));
                Assert.Equal(expected.Order(StringComparer.Ordinal), await Text(prefix + "file:(?:" + value + ")"));
            }

            // Case-insensitive values with k, s or non-ASCII letters stay regexes, which match more paths than the literal would.
            foreach (var (value, regex, literal) in new (string, string[], string[])[]
            {
                ("kit", ["1:docs/Kit.md", "1:docs/kit.md", "1:docs/\u212Ait.md"], ["1:docs/Kit.md", "1:docs/kit.md"]),
                ("sync", ["1:src/Sync.cs", "1:src/sync.cs", "1:src/\u017Fync.cs"], ["1:src/Sync.cs", "1:src/sync.cs"]),
                ("\u00E4rger", ["2:lib/\u00C4rger.txt", "2:lib/\u00E4rger.txt"], ["2:lib/\u00E4rger.txt"])
            })
            {
                Assert.Equal(regex.Order(StringComparer.Ordinal), await Text("file:" + value));
                Assert.Equal(literal.Order(StringComparer.Ordinal), await Literal(value));
            }
        }
    }
    private static string Key(ClassicEngineFixture fixture, CodeFileSearchResult file) =>
        fixture.Repositories.Single(r => r.Value == file.Source.RepositoryId).Key + ":" + file.Path;
    private static async Task<List<CodeSearchResult>> PagesAsync(IGateway gateway, SearchCodeRequest request, InvocationAuthority authority, CancellationToken cancellationToken = default)
    {
        var rows = new List<CodeSearchResult>(); var tokens = new HashSet<string>();
        string? continuation = null;
        do
        {
            var page = (await gateway.InvokeAsync(request with { Continuation = continuation }, authority, cancellationToken)).Page;
            Assert.Equal(CodeSearchStatus.Complete, page.Status);
            rows.AddRange(page.Results); continuation = page.Continuation;
            if (continuation is not null) Assert.True(tokens.Add(continuation), "Pagination must advance.");
            Assert.True(tokens.Count < 32, "Canonical pagination must stay bounded.");
        } while (continuation is not null);
        Assert.Equal(rows.Count, rows.Select(r => r is CodeFileSearchResult f ? JsonSerializer.Serialize(new { f.Source, f.Path }) : JsonSerializer.Serialize(r)).Distinct().Count());
        return rows;
    }
}
