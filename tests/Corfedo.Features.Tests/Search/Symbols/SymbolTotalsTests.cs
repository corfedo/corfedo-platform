using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Symbols;
using Grpc.Core;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using static Corfedo.Features.Tests.Search.Symbols.SymbolLookupFixture;

namespace Corfedo.Features.Tests.Search.Symbols;

[Trait("Category", "Integration")]
public sealed class SymbolTotalsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every page of a symbol search carries the groups' declaration totals added up, in total, per repository and per language, the
    // same on a later page. A group that stopped keeps its counts as lower bounds; a group that did not answer counts nothing; either
    // leaves the totals incomplete.
    [Fact]
    public async Task Symbol_pages_add_up_the_groups_totals_on_every_page()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var other = await f.TwoGroupsAsync();
        var served = f.Serving.RepositoryId;
        var answer = (string mode) => (Func<SymbolLookupRequest, ServerCallContext, Task<SymbolLookupResponse>>)((request, _) =>
        {
            var repository = request.Builds.RepositoryIds[0];
            if (repository == (ulong)other && mode == "unavailable") throw new RpcException(new(StatusCode.Internal, "Controlled engine failure."));
            var response = Page(request, repository == (ulong)served ? [("csharp", 2), ("rust", 1)] : [("csharp", 4)]);
            if (repository == (ulong)other && mode == "stopped") response.Page.Execution.PartialReasons.Add(PartialReason.Deadline);
            return Task.FromResult(response);
        });
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { PageSize = 1 } };

        f.First.OnLookup = f.Second.OnLookup = answer("complete");
        var first = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page;
        var totals = first.DeclarationTotals!;
        Assert.True(totals.Complete); Assert.Equal(7UL, totals.Declarations);
        Assert.Equal([(other, 4UL), (served, 3UL)], totals.Repositories.Select(x => (x.RepositoryId, x.Declarations)));
        Assert.Equal(await f.RepositoryNameAsync(), totals.Repositories[1].Repository);
        Assert.Equal([("csharp", 6UL), ("rust", 1UL)], totals.Languages.Select(x => (x.Language, x.Declarations)));
        // The page delivers one repository's hit; the repository table has a row for every repository the totals name.
        Assert.Single(first.Results);
        Assert.Equal(new[] { other, served }.Order(), first.RepositoryTable.Select(x => x.RepositoryId).Order());
        var second = (await gateway.InvokeAsync(request with { Continuation = first.Continuation! }, f.Authority, Ct)).Page;
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(totals), System.Text.Json.JsonSerializer.Serialize(second.DeclarationTotals));

        f.First.OnLookup = f.Second.OnLookup = answer("stopped");
        var stopped = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page.DeclarationTotals!;
        Assert.False(stopped.Complete); Assert.Equal(7UL, stopped.Declarations);

        f.First.OnLookup = f.Second.OnLookup = answer("unavailable");
        var unavailable = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page.DeclarationTotals!;
        Assert.False(unavailable.Complete); Assert.Equal(3UL, unavailable.Declarations);
        Assert.Equal([(served, 3UL)], unavailable.Repositories.Select(x => (x.RepositoryId, x.Declarations)));
        Assert.Equal([("csharp", 2UL), ("rust", 1UL)], unavailable.Languages.Select(x => (x.Language, x.Declarations)));
        Assert.Null((await gateway.InvokeAsync(new SearchCodeRequest { Query = "needle" }, f.Authority, Ct)).Page.DeclarationTotals);
    }

    // Totals of a repository that lost access are left out, and a group that held one keeps no language counts, which may count that
    // repository's declarations; the totals are incomplete. A group without a page or with an incomplete one leaves them incomplete too.
    [Fact]
    public async Task Access_reduction_leaves_out_the_lost_repository_and_its_groups_languages()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = new ReadBudget(new() { Deadline = TimeSpan.FromSeconds(10) }, null, null, Ct);
        var (snapshot, groups) = SearchGroups.Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001, 1002], [1003]], f.Selector, budget);
        var both = new DeclarationTotals { Declarations = 5, Repositories = { new RepositoryDeclarations { RepositoryId = 1001, Declarations = 2 },
            new RepositoryDeclarations { RepositoryId = 1002, Declarations = 3 } }, Languages = { new LanguageDeclarations { Language = "csharp", Declarations = 5 } } };
        var answered = new[] { new SymbolGroupTotals { Group = groups[0], Totals = both, Complete = true }, new SymbolGroupTotals { Group = groups[1], Totals = Totals((1003, 4)), Complete = true } };
        var complete = SymbolLookup.Totals(answered, snapshot);
        Assert.True(complete.Complete); Assert.Equal(9UL, complete.Declarations);
        Assert.Equal([(1003L, 4UL), (1002L, 3UL), (1001L, 2UL)], complete.Repositories.Select(x => (x.RepositoryId, x.Declarations)));
        Assert.EndsWith("/repo-1003", complete.Repositories[0].Repository);
        Assert.Equal([("csharp", 9UL)], complete.Languages.Select(x => (x.Language, x.Declarations)));
        var reduced = SymbolLookup.Totals(answered, snapshot with
        {
            Repositories = [.. snapshot.Repositories.Where(x => x.RepositoryId != 1001)], ScopeReduced = true,
            Selection = snapshot.Selection! with { View = snapshot.Selection.View with { Included = [.. snapshot.Selection.View.Included.Where(x => x.RepositoryId != 1001)] } }
        });
        Assert.False(reduced.Complete); Assert.Equal(7UL, reduced.Declarations);
        Assert.Equal([(1003L, 4UL), (1002L, 3UL)], reduced.Repositories.Select(x => (x.RepositoryId, x.Declarations)));
        Assert.Equal([("csharp", 4UL)], reduced.Languages.Select(x => (x.Language, x.Declarations)));
        Assert.False(SymbolLookup.Totals([answered[0], new SymbolGroupTotals { Group = groups[1] }], snapshot).Complete);
        Assert.False(SymbolLookup.Totals([answered[0], answered[1] with { Complete = false }], snapshot).Complete);
    }

    // Totals that do not add up, that name a repository outside the group, or that give a repository fewer declarations than the page's
    // hits in it, are inconsistent and fail the lookup; a page the response size stopped may give fewer.
    [Fact]
    public async Task Inconsistent_totals_fail_the_lookup()
    {
        await using var f = await CreateAsync(Capture());
        var fewer = (DeclarationTotals x) => { x.Declarations = 0; x.Repositories.Clear(); x.Languages.Clear(); };
        foreach (var fault in new Action<DeclarationTotals>[] { x => x.Declarations++, x => x.Repositories[0].RepositoryId = 999,
            x => x.Languages[0].Declarations++, x => x.Languages[0].Language = "", fewer })
        {
            f.First.OnLookup = f.Second.OnLookup = (input, _) =>
            {
                var output = LookupReply(input);
                fault(output.Page.Totals);
                return Task.FromResult(output);
            };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
                .InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, Ct).AsTask())).Code);
        }
        f.First.OnLookup = f.Second.OnLookup = (input, _) =>
        {
            var output = LookupReply(input);
            fewer(output.Page.Totals); output.Page.Execution.PartialReasons.Add(PartialReason.OutputTruncated);
            return Task.FromResult(output);
        };
        var truncated = await f.Serving.Forge.Search(false).InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, Ct);
        Assert.True(truncated.OutputTruncated); Assert.Single(truncated.Matches);
    }

    // The request's repository's one declaration when it lies after the position, with totals of the given declarations per language in
    // that repository.
    private static SymbolLookupResponse Page(SymbolLookupRequest request, (string Language, ulong Declarations)[] languages)
    {
        var response = LookupReply(request);
        var declarations = languages.Aggregate(0UL, (sum, x) => sum + x.Declarations);
        response.Page.Totals = new() { Declarations = declarations,
            Repositories = { new RepositoryDeclarations { RepositoryId = request.Builds.RepositoryIds[0], Declarations = declarations } },
            Languages = { languages.Select(x => new LanguageDeclarations { Language = x.Language, Declarations = x.Declarations }) } };
        if (!request.After.IsEmpty && response.Page.Hits[0].Order.Span.SequenceCompareTo(request.After.Span) <= 0) response.Page.Hits.Clear();
        return response;
    }
}
