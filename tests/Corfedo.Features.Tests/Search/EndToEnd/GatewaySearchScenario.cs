using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.State;
using Microsoft.Extensions.DependencyInjection;
using EngineProtocol = Corfedo.Engine.Protocol.V1;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.EndToEnd;

// Uses accepted artifacts from the pinned public repository, production Gateway handlers and authenticated Rust endpoints; no result content enters the evidence.
internal sealed class GatewaySearchScenario(ForgeTestFixture forge, EngineControlFixture control, long repository) : IAsyncDisposable
{
    private string? _name;
    private Guid _originalBuild;
    private string? _originalRevision;
    private string? _originalPath;
    private byte[]? _originalBytes;
    private readonly Dictionary<bool, (string Tree, string Symbols)> _originalPages = [];
    private CodeSearchPage? _portable;
    private string? _firstExecutor;
    private int _portablePages;
    private int _operations;
    public object? MultiRepositoryQualification { get; set; }
    private SearchCodeRequest Query() => new()
    {
        Query = "kind:class",
        Scope = new() { Repositories = [new RepositoryIdSelector { RepositoryId = repository }] },
        Options = new() { PageSize = 3, SnippetBytes = 128 }
    };

    // Exact READY/publication must yield authorized search hits whose repository, path and revision address file, line, symbol, tree,
    // chunk and context reads of the same build through both local and mTLS paths.
    public async Task FirstPublicationAsync(Guid build)
    {
        await ReadyAsync(build);
        var name = _name = await NameAsync(); var revision = await RevisionAsync(build);
        _originalBuild = build; _originalRevision = revision;
        foreach (var remote in new[] { false, true })
        {
            var gateway = forge.Search(remote);
            var page = (await gateway.InvokeAsync(Query(), forge.Identity.Authority)).Page;
            Assert.Equal(CodeSearchStatus.Complete, page.Status); Assert.Equal(3, page.Results.Count); Assert.NotNull(page.Continuation);
            Assert.Equal(1, page.Scope!.IncludedCount);
            Assert.All(page.Results, hit => Assert.Equal((name, repository, revision), Source(hit)));
            var next = (await gateway.InvokeAsync(Query() with { Continuation = page.Continuation }, forge.Identity.Authority)).Page;
            Assert.Equal(CodeSearchStatus.Complete, next.Status); Assert.Equal(3, next.Results.Count);
            Assert.Empty(page.Results.Select(Identity).Intersect(next.Results.Select(Identity)));
            var hit = Assert.IsType<CodeFileSearchResult>(page.Results[0]);
            var file = new CodeFileAddress { Repository = name, Path = hit.Path };
            var content = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file, MaximumBytes = 1048576 }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, content.Status); Assert.Equal((name, hit.Path, revision), (content.Repository, content.Path, content.Revision));
            Assert.NotEmpty(content.Content); Assert.False(content.Truncated); Assert.Equal(1u, content.Lines!.Start); Assert.Equal(content.LineCount, content.Lines.End);
            var lines = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file with { Revision = revision[..7] }, Lines = new() { Start = 2, End = 3 } }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, lines.Status); Assert.Equal(revision, lines.Revision); Assert.Equal(new CodeLineRange { Start = 2, End = 3 }, lines.Lines);
            Assert.Equal(content.Content.AsSpan((int)lines.Bytes!.Start, lines.Content.Length).ToArray(), lines.Content);
            var shortName = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file with { Repository = name[(name.IndexOf('/') + 1)..] }, MaximumBytes = 1048576 }, forge.Identity.Authority);
            Assert.Equal((CodeReadStatus.Found, name), (shortName.Status, shortName.Repository)); Assert.Equal(content.Content, shortName.Content);
            Assert.Equal(CodeReadStatus.NotFound, (await gateway.InvokeAsync(new ReadCodeFileRequest { File = file with { Path = hit.Path + ".missing" } }, forge.Identity.Authority)).Status);
            _originalPath ??= hit.Path; _originalBytes ??= content.Content;
            var symbols = await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file, PageSize = 1000 }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, symbols.Status); Assert.Contains(symbols.Symbols, symbol => symbol.Kind == CodeSymbolKind.Class);
            Assert.All(symbols.Symbols, symbol => Assert.InRange(symbol.Lines.Start, 1u, content.LineCount));
            var small = await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file, PageSize = 1 }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, small.Status); Assert.Single(small.Symbols); Assert.NotNull(small.Continuation);
            var following = await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file, PageSize = 1, Continuation = small.Continuation }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, following.Status); Assert.True(Assert.Single(following.Symbols).Id > small.Symbols[0].Id);
            var tree = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { Repository = name }, PageSize = 1 }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, tree.Status); Assert.Equal(revision, tree.Revision); Assert.Single(tree.Entries); Assert.NotNull(tree.Continuation);
            var treeNext = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { Repository = name }, PageSize = 1, Continuation = tree.Continuation }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, treeNext.Status); Assert.NotEqual(tree.Entries[0].Path, Assert.Single(treeNext.Entries).Path);
            _originalPages[remote] = (tree.Continuation!, small.Continuation!);
            var span = symbols.Symbols.First(symbol => symbol.Kind == CodeSymbolKind.Class).Bytes;
            var chunks = await gateway.InvokeAsync(new ReadCodeChunksRequest { File = file, Spans = Enumerable.Repeat(span, 1000).ToArray(),
                ContextLines = 1000, MaximumChunks = 100, MaximumBytes = 1048576 }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, chunks.Status); Assert.Equal((name, hit.Path, revision), (chunks.Repository, chunks.Path, chunks.Revision));
            Assert.NotEmpty(chunks.Chunks); Assert.Empty(chunks.Execution!.PartialReasons); Assert.False(chunks.Truncated);
            Assert.All(chunks.Chunks, chunk => Assert.Equal(content.Content.AsSpan((int)chunk.Bytes.Start, (int)(chunk.Bytes.End - chunk.Bytes.Start)).ToArray(),
                System.Text.Encoding.UTF8.GetBytes(chunk.Content)));
            var target = symbols.Symbols.First(x => x.Kind == CodeSymbolKind.Class);
            var lookup = await gateway.InvokeAsync(new LookupCodeSymbolsRequest { Name = target.Name, Kind = target.Kind, Scope = Query().Scope,
                Options = new() { PageSize = 100, SnippetBytes = 128 } }, forge.Identity.Authority);
            Assert.Equal(CodeSearchStatus.Complete, lookup.Status);
            Assert.Contains(lookup.Matches, x => x.Path == file.Path && x.Symbol?.Id == target.Id && x.Symbol.Name == target.Name && x.Symbol.Lines == target.Lines);
            Assert.All(lookup.Matches, x => { Assert.Equal((name, repository, revision), (x.Source.Repository, x.Source.RepositoryId, x.Source.Revision));
                Assert.Equal(CodeReadStatus.Found, x.Status); });
            foreach (var field in Enum.GetValues<CodeCompletionField>())
            {
                var prefix = field == CodeCompletionField.Symbol ? target.Name[..Math.Min(3, target.Name.Length)]
                    : field == CodeCompletionField.Path ? content.Path[..Math.Min(3, content.Path.Length)]
                    : Path.GetFileName(content.Path)[..Math.Min(3, Path.GetFileName(content.Path).Length)];
                var suggestions = await gateway.InvokeAsync(new CompleteCodeRequest { Field = field, Prefix = prefix, Scope = Query().Scope, Limit = 20 }, forge.Identity.Authority);
                Assert.Equal(CodeSearchStatus.Complete, suggestions.Status); Assert.NotEmpty(suggestions.Suggestions);
                Assert.All(suggestions.Suggestions, x => Assert.StartsWith(prefix, x, StringComparison.Ordinal));
                Assert.Equal(suggestions.Suggestions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), suggestions.Suggestions);
            }
            await AdaptiveAsync(gateway, name, revision);
            _operations += 16;
        }
    }

    // Queries of words run on the real node and return content matches of their terms.
    private async Task AdaptiveAsync(IGateway gateway, string name, string revision)
    {
        SearchCodeRequest Adaptive(string text) => new() { Query = text, Scope = Query().Scope, Options = new() { PageSize = 3, SnippetBytes = 128 } };
        void Hits(IEnumerable<CodeSearchResult> results) => Assert.All(results, x => { var hit = Assert.IsType<CodeFileSearchResult>(x);
            Assert.Equal((name, repository, revision), Source(hit)); Assert.NotNull(hit.ContentMatch); });
        var exact = (await gateway.InvokeAsync(Adaptive("IGitHubClient"), forge.Identity.Authority)).Page;
        Assert.Equal(CodeSearchStatus.Complete, exact.Status); Assert.NotEmpty(exact.Results); Hits(exact.Results);
        var restricted = (await gateway.InvokeAsync(Adaptive("`Connection` for http requests"), forge.Identity.Authority)).Page;
        Assert.Equal(CodeSearchStatus.Complete, restricted.Status); Assert.NotEmpty(restricted.Results); Hits(restricted.Results);
        var concept = (await gateway.InvokeAsync(Adaptive("where is the http connection handled"), forge.Identity.Authority)).Page;
        Assert.Equal(CodeSearchStatus.Complete, concept.Status); Assert.Equal(3, concept.Results.Count); Assert.NotNull(concept.Continuation);
        var next = (await gateway.InvokeAsync(Adaptive("where is the http connection handled") with { Continuation = concept.Continuation }, forge.Identity.Authority)).Page;
        Assert.Equal(CodeSearchStatus.Complete, next.Status); Assert.NotEmpty(next.Results);
        Assert.Empty(concept.Results.Select(Identity).Intersect(next.Results.Select(Identity)));
        Hits(concept.Results.Concat(next.Results));
        _operations += 4;
    }

    // Publication changes search to the new build. The replacement has the same commit, so a read of the original revision resolves
    // to the serving build with identical bytes, while tree and symbol pages started before the cutover continue on the retained build.
    public async Task ReplacementAsync(Guid build)
    {
        await ReadyAsync(build); await ReadyAsync(_originalBuild);
        Assert.Equal(_originalRevision, await RevisionAsync(build));
        var file = new CodeFileAddress { Repository = _name!, Path = _originalPath!, Revision = _originalRevision };
        foreach (var remote in new[] { false, true })
        {
            var gateway = forge.Search(remote);
            var current = (await gateway.InvokeAsync(Query(), forge.Identity.Authority)).Page;
            Assert.Equal(CodeSearchStatus.Complete, current.Status); Assert.Equal(3, current.Results.Count);
            Assert.All(current.Results, x => Assert.Equal((_name, repository, _originalRevision), Source(x)));
            var content = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file, MaximumBytes = 1048576 }, forge.Identity.Authority);
            Assert.Equal(CodeReadStatus.Found, content.Status); Assert.Equal(_originalBytes, content.Content); Assert.Equal(_originalRevision, content.Revision);
            Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file, PageSize = 1000 }, forge.Identity.Authority)).Status);
            Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { Repository = _name!, Revision = _originalRevision }, PageSize = 1000 },
                forge.Identity.Authority)).Status);
            Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ReadCodeChunksRequest { File = file }, forge.Identity.Authority)).Status);
            var (treeToken, symbolToken) = _originalPages[remote];
            var tree = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { Repository = _name! }, PageSize = 1, Continuation = treeToken }, forge.Identity.Authority);
            Assert.Equal((CodeReadStatus.Found, _originalRevision), (tree.Status, tree.Revision)); Assert.Single(tree.Entries);
            var symbols = await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file with { Revision = null }, PageSize = 1, Continuation = symbolToken }, forge.Identity.Authority);
            Assert.Equal((CodeReadStatus.Found, _originalRevision), (symbols.Status, symbols.Revision)); Assert.Single(symbols.Symbols);
            _operations += 7;
        }
    }

    // A stale placement sends exact current pins to an empty real node. Its in-band rejection refunds the full primary share for a covering
    // replica of the captured read.
    public async Task MissingBuildsAsync(Guid build, string emptyNode)
    {
        var call = forge.ReadServices().GetRequiredService<SearchGroupCall>();
        await ReadyAsync(build);
        await forge.WaitForReadStateAsync();
        var current = await forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [repository] });
        var route = Assert.Single(current.Repositories);
        Assert.Equal(build, route.BuildId);
        Assert.DoesNotContain(route.Replicas, replica => replica.Node.NodeId == emptyNode);
        var authority = forge.GatewayServices.GetRequiredService<NodeStore>().Nodes[emptyNode];
        var node = new EngineReadNode
        {
            NodeId = emptyNode, Incarnation = authority.Incarnation, Endpoint = authority.Endpoint,
            AuthorityRevision = authority.AuthorityRevision, RevokedBefore = authority.RevokedBefore
        };
        var stale = current with { Repositories = [route with { Replicas = [new() { Node = node, Shards = route.Shards }, .. route.Replicas] }] };
        var selector = forge.GatewayServices.GetRequiredService<ReplicaSelector>();
        // Busy covering replicas make the empty node the primary.
        var busy = route.Replicas.Select(x => selector.Acquire([x.Node])!).ToArray();
        using var budget = new ReadBudget(new(), null, null, default);
        using var admission = await new ReadAdmission(new()).EnterAsync(forge.Identity.Tenant, forge.Identity.Actor, budget);
        var query = new EngineProtocol.SearchAst { Filter = new() { SymbolKind = EngineProtocol.SymbolKind.Class } };
        var options = SearchFlow.EffectiveOptions(new() { PageSize = 3, SnippetBytes = 128 }, new());
        var strategy = new TreeSearch(query, options);
        var plan = SearchExecutionGroups.Create(stale, selector, budget, strategy);
        var work = Assert.Single(plan.Work);
        Assert.Contains(emptyNode, work.Nodes);
        var engine = forge.GatewayServices.GetRequiredService<EngineSearchCall>();
        var missing = await engine.ExecuteAsync(node, strategy.Request(work.Group, stale,
            new() { DeadlineMs = 5000, MaxWorkUnits = budget.MaximumWorkUnits }, null, roundsMode: false), DateTime.UtcNow.AddSeconds(5), () => { }, default);
        Assert.Equal(EngineProtocol.SearchResponse.ResultOneofCase.MissingBuilds, missing.ResultCase);
        using var response = await call.ExecuteAsync(work, stale, budget, admission, budget.Allocate(budget.MaximumWorkUnits), searchAfter: null, ranking: null);
        foreach (var lease in busy) lease.Dispose();
        Assert.NotNull(response.RefreshedAuthority);
        Assert.Equal(SearchCallFailure.None, response.Failure);
        Assert.NotNull(response.Page);
        Assert.Equal(3, response.Page.Results.Count);
        var merge = new SearchMerge(plan, 2 * 1024 * 1024);
        merge.Add(work.Group, response.Page);
        var used = response.Page.Execution.WorkUnits;
        response.AccountValidatedPage();
        Assert.Equal(budget.MaximumWorkUnits - used, budget.RemainingWorkUnits);
        response.ConfirmReplica(await forge.GatewayReads.ConfirmAsync(new() { Snapshot = current }));
        _operations += 2;
    }

    // Each rolling outage leaves exactly one READY executor. The same signed keyset token must resume on the other real process with identical build pins and no duplicate hits.
    public async Task SurvivingReplicaAsync(Guid build, string survivor)
    {
        // The stopped node triggers the repository's reconciliation. Wait for its committed evaluation before measuring portable execution.
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            var code = db.RepositoryReconciliations.Where(r => r.RepositoryId == repository && r.ServingReadyReplicaCount == 1);
            return await code.AnyAsync() && EngineControlFixture.Settled(await control.RepositoryRecordAsync(forge.Identity.Tenant, repository));
        }, "Control evaluated the stopped replica", TimeSpan.FromSeconds(15));
        await forge.WaitForReadStateAsync();
        var read = await forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [repository] });
        var route = Assert.Single(read.Repositories); Assert.Equal(build, route.BuildId);
        Assert.Equal(survivor, Assert.Single(route.Replicas).Node.NodeId); var revision = route.Revision;
        if (_portable is null)
        {
            _portable = (await forge.Search(true).InvokeAsync(Query(), forge.Identity.Authority)).Page; _firstExecutor = survivor;
            Assert.Equal(CodeSearchStatus.Complete, _portable.Status); Assert.NotNull(_portable.Continuation); Assert.Equal(3, _portable.Results.Count);
            Assert.All(_portable.Results, hit => Assert.Equal(revision, Source(hit).Item3));
        }
        else
        {
            Assert.NotEqual(_firstExecutor, survivor);
            var page = (await forge.Search(true).InvokeAsync(Query() with { Continuation = _portable.Continuation }, forge.Identity.Authority)).Page;
            Assert.Equal(CodeSearchStatus.Complete, page.Status); Assert.Equal(3, page.Results.Count);
            Assert.All(page.Results, hit => Assert.Equal(revision, Source(hit).Item3));
            Assert.Empty(_portable.Results.Select(Identity).Intersect(page.Results.Select(Identity)));
        }
        _portablePages++; _operations++;
    }

    // After the canonical deletion fence a search scoped to the repository is empty and reports the ignored selector, and file/symbol/tree/chunk
    // reads no longer resolve the repository, through both transports without waiting for physical unload.
    public async Task DeletionAsync(string root)
    {
        await forge.WaitForFeedAsync();
        foreach (var remote in new[] { false, true })
        {
            var gateway = forge.Search(remote);
            var file = new CodeFileAddress { Repository = _name!, Path = _originalPath!, Revision = _originalRevision };
            var page = (await gateway.InvokeAsync(Query(), forge.Identity.Authority)).Page;
            Assert.Equal(CodeSearchStatus.Complete, page.Status); Assert.Empty(page.Results); Assert.Equal(0, page.Scope!.IncludedCount);
            Assert.Equal(repository, Assert.IsType<RepositoryIdSelector>(Assert.IsType<IgnoredRepositorySelection>(Assert.Single(page.Scope.Ignored)).Selector).RepositoryId);
            foreach (var call in new Func<Task>[] {
                async () => { await gateway.InvokeAsync(new ReadCodeFileRequest { File = file }, forge.Identity.Authority); },
                async () => { await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file }, forge.Identity.Authority); },
                async () => { await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { Repository = _name! } }, forge.Identity.Authority); },
                async () => { await gateway.InvokeAsync(new ReadCodeChunksRequest { File = file }, forge.Identity.Authority); } })
                Assert.Equal(FailureCode.RepositoryNotFound, (await Assert.ThrowsAsync<OperationFailure>(call)).Code);
            _operations += 5;
        }
        Assert.Equal(2, _portablePages);
        await File.WriteAllTextAsync(Path.Combine(root, "search-result.json"), JsonSerializer.Serialize(new
        {
            authenticated_gateway = true, local_and_grpc = true, addressed_reads = true, same_commit_replacement = true, retained_continuations = true, deletion_denied = true,
            portable_keyset_token_between_real_replicas = true, real_missing_pin_failover = true, operations = _operations,
            current_manifest_ready_before_reads = true,
            slices = new[] { "search", "file", "symbols", "tree", "chunks", "lookup/hydration", "completion", "derived checkpoint" },
            multi_repository = MultiRepositoryQualification,
            internal_pin_snapshot_limit = "blocked: pinned builds do not exercise the engine serialized snapshot bound"
        }));
    }
    // Publication advances assignment authority. Loaded artifact bytes alone are not current READY: wait for the full manifest acknowledgement before qualifying reads.
    private Task ReadyAsync(Guid build) => Eventual.UntilAsync(async () =>
    {
        var read = await forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Address = new() { Repository = await NameAsync() }, ContinuedBuild = build });
        return !read.Address!.Stale && read.Repositories.Single().Replicas.Count != 0;
    }, "current complete READY for the exact published or retained build", TimeSpan.FromSeconds(15));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    private async Task<string> NameAsync()
    {
        await using var db = forge.Identity.SystemDb();
        var item = await db.Repositories.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == repository);
        return CodeRepositoryName.Canonical(item.ForgeOrigin, item.CurrentName);
    }
    private async Task<string> RevisionAsync(Guid build)
    {
        await using var db = forge.Identity.SystemDb();
        return await db.IndexBuilds.IgnoreQueryFilters().Where(x => x.BuildId == build).Select(x => x.PinnedCommit).SingleAsync();
    }
    private static (string, long, string) Source(CodeSearchResult result)
    { var hit = Assert.IsType<CodeFileSearchResult>(result); return (hit.Source.Repository, hit.Source.RepositoryId, hit.Source.Revision); }
    private static string Identity(CodeSearchResult result)
    { var hit = Assert.IsType<CodeFileSearchResult>(result); return $"{hit.Source.Repository}@{hit.Source.Revision}:{hit.Path}"; }
}
