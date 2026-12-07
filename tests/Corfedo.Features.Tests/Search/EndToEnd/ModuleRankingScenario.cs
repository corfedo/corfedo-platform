using System.Text.Json;
using Corfedo.Contracts.Search;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Hosting.EndToEnd;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Search.EndToEnd;

// A search whose builds lie on two real search nodes, one replica each, against the same search answered by one node that holds every
// build. Every repository has the same three directories with the same two files, so files differ only in their module factor: the
// module ranking alone orders them. The query's words name every directory and, in decreasing measure, the repositories, so the
// modules of one repository outrank those of the next. A node that ranked only its own builds would give its best module the first
// rank, which on the node without the best repository puts that module's files before files of the best repository's second module.
internal static class ModuleRankingScenario
{
    private const string Text = "ledger invoice tariff";
    private const int PageSize = 5;
    private static readonly string[] Directories = ["ledger_api", "ledger_cli", "ledger_web"];
    private static readonly Dictionary<string, string> Files = new()
    {
        ["entries.py"] = """
            "Ledger entries of an invoice under a tariff."


            def ledger_entries(invoice, tariff):
                return [line for line in invoice.lines if line.tariff == tariff]
            """,
        ["totals.py"] = """
            "Invoice totals of a ledger under a tariff."


            def invoice_total(ledger, tariff):
                return sum(entry.amount * tariff.rate for entry in ledger.entries)
            """
    };

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Repositories { get; } =
        new[] { "acme/invoice-tariff", "acme/tariff-tables", "acme/invoice-mail", "acme/archive" }.ToDictionary(name => name,
            IReadOnlyDictionary<string, string> (_) => Directories.SelectMany(directory => Files.Select(file => (Path: directory + "/" + file.Key, file.Value)))
                .ToDictionary(x => x.Path, x => x.Value));

    public static async Task RunAsync(EngineFleetFixture fleet)
    {
        var forge = fleet.Forge;
        long[] ids = [.. fleet.Repositories.Values.Order()];
        var names = fleet.Repositories.ToDictionary(x => x.Value, x => x.Key);
        string[] files = [.. Repositories.SelectMany(r => r.Value.Keys.Select(path => r.Key + ":" + path)).Order(StringComparer.Ordinal)];
        string Key(long repository, string path) => names[repository] + ":" + path;

        await fleet.AdminAsync(["serving-policy", "configure"], new ServingPolicyConfiguration { ExpectedRevision = 1, RetentionSeconds = 30 });
        await fleet.Nodes.StartAsync();
        // Each build is placed once both nodes report and the build before it is published, so placement by load spreads them.
        string[] nodes = ["fleet-0", "fleet-1"];
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.SystemDb();
            return await (from manifest in db.NodeManifests join node in db.EngineNodes on manifest.NodeId equals node.NodeId
                where nodes.Contains(node.NodeId) && manifest.ReadinessIncarnation == node.Incarnation && manifest.ReadinessRevision == manifest.Revision
                select node.NodeId).CountAsync() == nodes.Length;
        }, "both search nodes report their readiness", TimeSpan.FromSeconds(60));
        foreach (var name in fleet.Repositories.Keys)
        {
            var build = await fleet.BuildAsync(name);
            await Eventual.UntilAsync(async () =>
            {
                await using var db = forge.Identity.TenantDb();
                return await db.RepositoryPublications.AnyAsync(x => x.ServingBuildId == build);
            }, $"{name} published", TimeSpan.FromSeconds(60));
        }
        var spread = await PlacedAsync(forge, ids, replicas: 1);
        var placement = spread.Repositories.ToDictionary(x => names[x.RepositoryId], x => Assert.Single(x.Replicas).Node.NodeId);

        var two = await PagesAsync(forge, ids);
        foreach (var page in two)
        {
            Complete(page, ids.Length);
            var groups = page.Diagnostics!.Groups;
            Assert.Equal(2, groups.Count);
            Assert.All(groups, group =>
            {
                Assert.Equal([(ModuleRankingRound.Statistics, 1), (ModuleRankingRound.Rank, 1)], group.Rounds!.Select(x => (x.Round, x.Pass)));
                Assert.All(group.Rounds!, round => Assert.Equal(SearchAttemptOutcome.Ok, round.Attempts[^1].Outcome));
            });
        }
        string[] ranked = [.. two.SelectMany(x => x.Results).Cast<CodeFileSearchResult>().Select(x => Key(x.Source.RepositoryId, x.Path))];
        Assert.Equal(files, ranked.Order(StringComparer.Ordinal));
        var own = await OwnRankingsAsync(forge, ids);
        string[] separate = [.. own.Select(x => Key(x.Repository, x.Path))];
        // The nodes' own rankings order the same files differently, so the order of the ranked pages comes from the rounds.
        Assert.Equal(files, separate.Order(StringComparer.Ordinal));
        Assert.NotEqual(ranked, separate);

        await fleet.AdminAsync(["serving-policy", "configure"], new ServingPolicyConfiguration { ExpectedRevision = 2, RetentionSeconds = 30, ReplicaCount = 2 });
        await PlacedAsync(forge, ids, replicas: 2);
        var one = await PagesAsync(forge, ids);
        foreach (var page in one)
        {
            Complete(page, ids.Length);
            Assert.Null(Assert.Single(page.Diagnostics!.Groups).Rounds);
        }
        Assert.Equal(one.Select(x => x.Results.Count), two.Select(x => x.Results.Count));
        Assert.Equal(one.SelectMany(x => x.Results).Select(Json), two.SelectMany(x => x.Results).Select(Json));

        await File.WriteAllTextAsync(Path.Combine(fleet.Workspace, "module-ranking-result.json"), JsonSerializer.Serialize(new
        {
            query = Text, page_size = PageSize, pages = two.Count, files = ranked.Length, placement,
            first_difference = Enumerable.Range(0, ranked.Length).First(i => ranked[i] != separate[i]),
            ranked, own_rankings = separate, own_ranking_relevance = own.Select(x => x.Relevance).ToArray(), own_ranking_module_ranks = own.Select(x => x.ModuleRank).ToArray()
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    // Every page is complete over all repositories, with diagnostics.
    private static void Complete(CodeSearchPage page, int repositories)
    {
        Assert.Equal(CodeSearchStatus.Complete, page.Status);
        Assert.Equal((repositories, repositories, 0, 0), (page.Coverage.Total, page.Coverage.Complete, page.Coverage.Partial, page.Coverage.Unavailable));
        Assert.Empty(page.Repositories);
        Assert.NotNull(page.Diagnostics);
    }

    // Every repository published with the given number of replicas, over both nodes.
    private static async Task<PreparedCodeRead> PlacedAsync(ForgeTestFixture forge, long[] ids, int replicas)
    {
        PreparedCodeRead read = null!;
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            if (await db.RepositoryPublications.CountAsync(x => ids.Contains(x.RepositoryId) && x.ServingBuildId != null) != ids.Length) return false;
            read = await forge.GatewayReads.PrepareAsync(new() { RepositoryIds = ids });
            return read.Repositories.All(x => x.Replicas.Count == replicas)
                && read.Repositories.SelectMany(x => x.Replicas).Select(x => x.Node.NodeId).Distinct().Count() == 2;
        }, $"every repository served by {replicas} of two search nodes", TimeSpan.FromSeconds(120));
        return read;
    }

    // The search through the remote Gateway, page by page to the end of its continuation.
    private static async Task<IReadOnlyList<CodeSearchPage>> PagesAsync(ForgeTestFixture forge, long[] ids)
    {
        var request = new SearchCodeRequest
        {
            Query = Text, Scope = new() { Repositories = [.. ids.Select(id => (RepositorySelector)new RepositoryIdSelector { RepositoryId = id })] },
            Options = new() { PageSize = PageSize, SnippetBytes = 64, IncludeDiagnostics = true }
        };
        var pages = new List<CodeSearchPage>();
        string? continuation = null;
        do
        {
            var page = (await forge.Search(true).InvokeAsync(request with { Continuation = continuation }, forge.Identity.Authority)).Page;
            pages.Add(page);
            continuation = page.Continuation;
            Assert.True(pages.Count <= 20, "The search must end within 20 pages.");
        } while (continuation is not null);
        return pages;
    }

    // The files of one page of every match, each group searched without a supplied ranking, so each node ranks only its own builds,
    // merged as the Gateway merges groups.
    private static async Task<(long Repository, string Path, long Relevance, uint ModuleRank)[]> OwnRankingsAsync(ForgeTestFixture forge, long[] ids)
    {
        var read = await forge.GatewayReads.PrepareAsync(new() { RepositoryIds = ids });
        var call = forge.ReadServices().GetRequiredService<SearchGroupCall>();
        using var budget = new ReadBudget(new(), null, null, default);
        using var admission = await new ReadAdmission(new()).EnterAsync(forge.Identity.Tenant, forge.Identity.Actor, budget);
        var strategy = new TreeSearch(CodeQueryMapping.Map(CodeQueryParser.Parse(Text).Query), SearchFlow.EffectiveOptions(new() { PageSize = 100, SnippetBytes = 0 }, new()));
        var plan = SearchExecutionGroups.Create(read, forge.GatewayServices.GetRequiredService<ReplicaSelector>(), budget, strategy);
        Assert.Equal(2, plan.Work.Count);
        Assert.True(plan.RunsRankingRounds);
        var merge = new SearchMerge(plan, CodeReadLimits.MaximumHitBytes);
        foreach (var work in plan.Work)
        {
            using var response = await call.ExecuteAsync(work, read, budget, admission, budget.Allocate(budget.RemainingWorkUnits / 2), searchAfter: null, ranking: null);
            Assert.Equal(SearchCallFailure.None, response.Failure);
            Assert.Equal(Corfedo.Engine.Protocol.V1.ModuleRankingSource.Node, response.Page!.ModuleRanking);
            merge.Add(work.Group, response.Page);
            response.AccountValidatedPage();
        }
        var merged = merge.Finish(ids.ToHashSet(), scopeReduced: false);
        Assert.Null(merged.Next);
        // An order key holds i64::MAX minus the relevance in bytes 1 to 8 and the module rank in bytes 9 to 12, big-endian.
        return [.. merged.Results.Select(x => (checked((long)x.File.Position.RepositoryId), x.File.File.Path,
            long.MaxValue - System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(x.File.Order.Span[1..9]),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x.File.Order.Span[9..13])))];
    }

    private static string Json(CodeSearchResult result) => JsonSerializer.Serialize(result);
}
