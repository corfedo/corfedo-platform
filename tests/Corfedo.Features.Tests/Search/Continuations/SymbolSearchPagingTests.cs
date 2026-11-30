using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using static Corfedo.Features.Tests.Search.Symbols.SymbolLookupFixture;

namespace Corfedo.Features.Tests.Search.Continuations;

[Trait("Category", "Integration")]
public sealed class SymbolSearchPagingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Two groups page through a type:symbol search with signed continuations: each page continues after the order key of its last hit,
    // which every group receives, and following the continuations delivers every declaration once, in order.
    [Fact]
    public async Task Two_groups_page_through_symbol_continuations()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var other = await f.TwoGroupsAsync();
        var served = (ulong)f.Serving.RepositoryId;
        var relevances = new Dictionary<ulong, uint[]> { [served] = [9, 7, 5], [(ulong)other] = [8, 6, 4] };
        f.First.OnLookup = f.Second.OnLookup = (request, _) => Task.FromResult(Lookup(request, relevances));
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { PageSize = 2 } };
        var delivered = new List<(long, uint)>(); string? continuation = null; var pages = 0;
        do
        {
            foreach (var state in new[] { f.First, f.Second }) state.LookupRequests.Clear();
            var page = (await gateway.InvokeAsync(request with { Continuation = continuation }, f.Authority, Ct)).Page;
            var sent = f.First.LookupRequests.Concat(f.Second.LookupRequests).ToArray();
            Assert.Equal(2, sent.Select(x => x.Builds.RepositoryIds[0]).Distinct().Count());
            Assert.All(sent, x => Assert.Equal(continuation is null ? ByteString.Empty : ByteString.CopyFrom(Decode(f, continuation).Position), x.After));
            Assert.Equal(CodeSearchStatus.Complete, page.Status);
            var symbols = page.Results.Cast<CodeSymbolSearchResult>().ToArray();
            delivered.AddRange(symbols.Select(x => (x.Source.RepositoryId, x.Symbol!.Id)));
            if (page.Continuation is { } next)
            {
                var value = Decode(f, next);
                Assert.Equal(Corfedo.Runtime.Security.ReadContinuationKind.Search, value.Kind);
                Assert.Equal(Key((ulong)symbols[^1].Source.RepositoryId, symbols[^1].Symbol!.Id).ToByteArray(), value.Position);
            }
            continuation = page.Continuation; pages++;
        } while (continuation is not null && pages < 10);
        Assert.Null(continuation);
        Assert.Equal([((long)served, 9u), (other, 8u), ((long)served, 7u), (other, 6u), ((long)served, 5u), (other, 4u)], delivered);
        Assert.Equal(3, pages);
    }

    // A page that a group's stop cut short keeps its hits and has no continuation, also when the other group has more. A group that
    // is unavailable does not hold the continuation: the page is partial, and the next page continues past the hits it may have.
    [Fact]
    public async Task A_stopped_group_ends_the_pages_and_an_unavailable_one_does_not()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var other = (ulong)await f.TwoGroupsAsync();
        var relevances = new Dictionary<ulong, uint[]> { [(ulong)f.Serving.RepositoryId] = [9, 7, 5], [other] = [8, 6, 4] };
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { PageSize = 2 } };

        f.First.OnLookup = f.Second.OnLookup = (input, _) => Task.FromResult(input.Builds.RepositoryIds[0] == other
            ? Lookup(input, relevances, PartialReason.WorkLimit) : Lookup(input, relevances));
        var stopped = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page;
        Assert.Equal(CodeSearchStatus.Partial, stopped.Status);
        Assert.Equal([9u, 8u], stopped.Results.Cast<CodeSymbolSearchResult>().Select(x => x.Symbol!.Id));
        Assert.Null(stopped.Continuation);

        f.First.OnLookup = f.Second.OnLookup = (input, _) => input.Builds.RepositoryIds[0] == other
            ? throw new RpcException(new(StatusCode.Internal, "Controlled engine failure.")) : Task.FromResult(Lookup(input, relevances));
        var unavailable = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page;
        Assert.Equal(CodeSearchStatus.Partial, unavailable.Status);
        Assert.Equal([9u, 7u], unavailable.Results.Cast<CodeSymbolSearchResult>().Select(x => x.Symbol!.Id));
        Assert.Equal(SearchCoverageState.Unavailable, Assert.Single(unavailable.Repositories).State);
        Assert.NotNull(unavailable.Continuation);

        f.First.OnLookup = f.Second.OnLookup = (input, _) => Task.FromResult(Lookup(input, relevances));
        var next = (await gateway.InvokeAsync(request with { Continuation = unavailable.Continuation }, f.Authority, Ct)).Page;
        Assert.Equal(CodeSearchStatus.Complete, next.Status);
        Assert.Equal([6u, 5u], next.Results.Cast<CodeSymbolSearchResult>().Select(x => x.Symbol!.Id));
    }

    // A skipped file or an unavailable artifact does not stop a lookup: a group's page with the gap and has_more is partial, and its
    // continuation leads through the rest of the declarations.
    [Theory]
    [InlineData(PartialReason.FilePolicySkip)]
    [InlineData(PartialReason.UnavailableArtifact)]
    public async Task A_gap_keeps_the_pages_going(PartialReason gap)
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var other = (ulong)await f.TwoGroupsAsync();
        var relevances = new Dictionary<ulong, uint[]> { [(ulong)f.Serving.RepositoryId] = [9, 7, 5], [other] = [8, 6, 4] };
        f.First.OnLookup = f.Second.OnLookup = (input, _) => Task.FromResult(input.Builds.RepositoryIds[0] == other
            ? Lookup(input, relevances, gap) : Lookup(input, relevances));
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { PageSize = 2 } };
        var delivered = new List<uint>(); string? continuation = null; var pages = 0;
        do
        {
            var page = (await gateway.InvokeAsync(request with { Continuation = continuation }, f.Authority, Ct)).Page;
            Assert.Equal(CodeSearchStatus.Partial, page.Status);
            delivered.AddRange(page.Results.Cast<CodeSymbolSearchResult>().Select(x => x.Symbol!.Id));
            continuation = page.Continuation; pages++;
        } while (continuation is not null && pages < 10);
        Assert.Equal([9u, 8u, 7u, 6u, 5u, 4u], delivered);
        Assert.Equal(3, pages);
    }

    // The groups' hits are kept until access is confirmed: when the repository of the merge's best hit is lost during the lookup, the
    // page delivers the other repository's hit and continues after it, and the next pages read the rest of that repository.
    [Fact]
    public async Task A_repository_lost_during_the_lookup_leaves_the_page_to_the_authorized_hits()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var other = await f.TwoGroupsAsync();
        var served = (ulong)f.Serving.RepositoryId;
        var relevances = new Dictionary<ulong, uint[]> { [served] = [9, 7, 5], [(ulong)other] = [8, 6, 4] };
        var revoked = 0;
        f.First.OnLookup = f.Second.OnLookup = async (input, _) =>
        {
            if (input.Builds.RepositoryIds[0] == served && Interlocked.Exchange(ref revoked, 1) == 0)
            {
                var identity = f.Serving.Forge.Identity;
                await using (var db = identity.TenantDb())
                {
                    (await db.Memberships.SingleAsync(x => x.ActorId == identity.Actor)).Role = MembershipRole.Member;
                    db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = other });
                    (await db.TenantAccessStates.SingleAsync()).Revision++;
                    await db.SaveAuthorityAsync();
                }
                await f.Serving.Forge.WaitForFeedAsync();
            }
            return Lookup(input, relevances);
        };
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { PageSize = 1 } };
        var first = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page;
        Assert.True(first.ScopeReduced);
        var hit = Assert.IsType<CodeSymbolSearchResult>(Assert.Single(first.Results));
        Assert.Equal((other, 8u), (hit.Source.RepositoryId, hit.Symbol!.Id));
        Assert.Equal(Key((ulong)other, 8).ToByteArray(), Decode(f, first.Continuation!).Position);
        var delivered = new List<uint>(); var continuation = first.Continuation; var pages = 0;
        while (continuation is not null && pages++ < 10)
        {
            var page = (await gateway.InvokeAsync(request with { Continuation = continuation }, f.Authority, Ct)).Page;
            Assert.All(page.Results.Cast<CodeSymbolSearchResult>(), x => Assert.Equal(other, x.Source.RepositoryId));
            delivered.AddRange(page.Results.Cast<CodeSymbolSearchResult>().Select(x => x.Symbol!.Id));
            continuation = page.Continuation;
        }
        Assert.Equal([6u, 4u], delivered);
    }

    // A symbol continuation is checked before any lookup: a tampered token or one of another continuity is an invalid argument, a token
    // of another symbol query is an invalid argument, and a file search's token for a symbol search, or a symbol search's for a file
    // search, has another key layout and answers as expired.
    [Fact]
    public async Task Tampered_and_foreign_continuations_are_rejected_before_any_lookup()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var relevances = new Dictionary<ulong, uint[]> { [(ulong)f.Serving.RepositoryId] = [9, 7] };
        f.First.OnLookup = f.Second.OnLookup = (request, _) => Task.FromResult(Lookup(request, relevances));
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { PageSize = 1 } };
        var token = (await gateway.InvokeAsync(request, f.Authority, Ct)).Page.Continuation!;
        var files = new SearchCodeRequest { Query = "needle" };
        var fileToken = (await gateway.InvokeAsync(files, f.Authority, Ct)).Page.Continuation!;
        var lookups = f.First.LookupRequests.Count + f.Second.LookupRequests.Count;
        var searches = f.First.Requests.Count + f.Second.Requests.Count;
        var tampered = token[..(token.Length / 2)] + (token[token.Length / 2] == 'A' ? "B" : "A") + token[(token.Length / 2 + 1)..];
        foreach (var (input, caller, code) in new[]
        {
            (request with { Continuation = tampered }, f.Authority, FailureCode.InvalidArgument),
            (request with { Continuation = token }, f.Authority with { ContinuityId = Guid.NewGuid() }, FailureCode.InvalidArgument),
            (request with { Query = "Other type:symbol", Continuation = token }, f.Authority, FailureCode.InvalidArgument),
            (request with { Options = new() { PageSize = 2 }, Continuation = token }, f.Authority, FailureCode.InvalidArgument),
            (request with { Continuation = fileToken }, f.Authority, FailureCode.ContinuationExpired),
            (files with { Continuation = token }, f.Authority, FailureCode.ContinuationExpired)
        })
            Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(input, caller, Ct).AsTask())).Code);
        Assert.Equal(lookups, f.First.LookupRequests.Count + f.Second.LookupRequests.Count);
        Assert.Equal(searches, f.First.Requests.Count + f.Second.Requests.Count);
        var next = (await gateway.InvokeAsync(request with { Continuation = token }, f.Authority, Ct)).Page;
        Assert.Equal(7u, Assert.IsType<CodeSymbolSearchResult>(Assert.Single(next.Results)).Symbol!.Id);
        Assert.Null(next.Continuation);
    }

    // One group's lookup: its repository's declarations after the position, a page at most, with has_more while more follow and no
    // reason stopped the page (a skipped file or an unavailable artifact does not). A declaration's relevance is its symbol ordinal.
    private static SymbolLookupResponse Lookup(SymbolLookupRequest request, Dictionary<ulong, uint[]> relevances, params PartialReason[] reasons)
    {
        var repository = request.Builds.RepositoryIds[0];
        var rest = relevances[repository].Select(ordinal => new SymbolLookupHit { Order = Key(repository, ordinal), Target = new()
            { File = new() { RepositoryId = repository, FileOrdinal = 7 }, Range = new() { Start = 3, End = 8 }, SymbolOrdinal = ordinal } })
            .Where(x => request.After.IsEmpty || x.Order.Span.SequenceCompareTo(request.After.Span) > 0).ToArray();
        var stopped = reasons.Any(x => x is not (PartialReason.FilePolicySkip or PartialReason.UnavailableArtifact));
        var page = new SymbolLookupPage { Totals = Totals((repository, (ulong)relevances[repository].Length)),
            Execution = new() { WorkUnits = 10, PartialReasons = { reasons } }, HasMore = !stopped && rest.Length > request.PageSize };
        page.Hits.Add(rest.Take((int)request.PageSize));
        return new() { Page = page };
    }
    private static ByteString Key(ulong repository, uint ordinal) => EngineOrderKeys.Declaration(ordinal, new() { RepositoryId = repository, FileOrdinal = 7 }, ordinal);
}
