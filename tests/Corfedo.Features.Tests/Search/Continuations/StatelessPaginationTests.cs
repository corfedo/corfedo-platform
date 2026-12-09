using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;

namespace Corfedo.Features.Tests.Search.Continuations;

[Trait("Category", "Integration")]
public sealed class StatelessPaginationTests
{
    [Fact]
    public async Task Ten_thousand_repository_pages_fit_output_bounds_and_have_zero_warm_commands()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var identity = f.Serving.Forge.Identity;
        await using (var db = identity.TenantDb())
        {
            db.Repositories.AddRange(Enumerable.Range(1, 9999).Select(i => CatalogTestData.NewRepository(identity.Tenant, $"large/{i}")));
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForFeedAsync();
        await WarmAsync(f);
        var request = new SearchCodeRequest { Query = "needle" };
        var gateway = f.Serving.Forge.Search(false);
        f.Commands.Reset();
        var first = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page;
        AssertWarm(f);
        Assert.Equal(10000, first.Coverage.Total);
        Assert.Equal(10000, first.Scope!.IncludedCount);
        Assert.Equal(9999, first.Repositories.Count);
        Assert.NotNull(first.Continuation);
        f.Commands.Reset();
        var next = (await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken)).Page;
        AssertWarm(f);
        Assert.Equal(10000, next.Scope!.IncludedCount);
        Assert.Equal(first.Coverage, next.Coverage);
        Assert.Equal(9999, next.Repositories.Count);
        Assert.Single(next.Results);
        Assert.False(next.OutputTruncated);
    }

    [Fact]
    public async Task Tampering_and_wrong_continuity_fail_before_engine_execution()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "needle" };
        var first = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page;
        var token = first.Continuation!;
        var calls = f.First.Requests.Count + f.Second.Requests.Count;
        var modified = token[..(token.Length / 2)] + (token[token.Length / 2] == 'A' ? "B" : "A") + token[(token.Length / 2 + 1)..];
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request with { Continuation = modified }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request with { Continuation = token }, f.Authority with { ContinuityId = Guid.NewGuid() }, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request with { Continuation = token, Scope = new() { Repositories = [new RepositoryNameSelector { Name = new string('x', 100000) }] } }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        var narrowed = f.Authority with { Selection = new()
        {
            Repositories = new() { Mode = Corfedo.Contracts.Authorization.ResourceSelectionMode.Only, Ids = [f.Serving.RepositoryId] }
        } };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request with { Continuation = token }, narrowed, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(calls, f.First.Requests.Count + f.Second.Requests.Count);
        var repeated = (await gateway.InvokeAsync(request with { Continuation = token }, f.Authority, TestContext.Current.CancellationToken)).Page;
        var again = (await gateway.InvokeAsync(request with { Continuation = token }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(repeated.Results), System.Text.Json.JsonSerializer.Serialize(again.Results));
        Assert.Equal(repeated.Continuation, again.Continuation);
        Assert.Equal(Decode(f, token).ExpiresAt, Decode(f, repeated.Continuation!).ExpiresAt);
    }

    [Fact]
    public async Task Every_page_uses_current_publications_and_current_permission_scope()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var identity = f.Serving.Forge.Identity;
        var other = await CatalogTestData.AddRepositoryAsync(identity, external: "later-grant");
        await using (var db = identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = f.Serving.RepositoryId, Role = RepositoryRole.Admin });
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForReadStateAsync();
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "needle" };
        var first = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(1, first.Coverage.Total);
        f.Serving.Forge.Commit = new('b', 40); await f.PublishReplacementAsync();
        await using (var db = identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = other });
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForReadStateAsync();
        var next = (await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(2, next.Coverage.Total);
        Assert.Equal(2, next.Scope!.IncludedCount);
        Assert.NotEqual(Assert.IsType<CodeFileSearchResult>(first.Results[0]).Source.Revision, Assert.IsType<CodeFileSearchResult>(next.Results[0]).Source.Revision);
        Assert.Equal(other, Assert.Single(next.Repositories).RepositoryId);
        await using (var db = identity.TenantDb())
        {
            db.RepositoryActorGrants.Remove(await db.RepositoryActorGrants.SingleAsync(x => x.RepositoryId == f.Serving.RepositoryId, cancellationToken: TestContext.Current.CancellationToken));
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForFeedAsync();
        var revoked = (await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Empty(revoked.Results);
        Assert.Equal(1, revoked.Coverage.Total);
        Assert.Equal(other, Assert.Single(revoked.Repositories).RepositoryId);
    }
    // A search continuation is one kind: an intent hash, an order key and an expiry. A token of a removed kind, or one whose key has the
    // layout of another projection or engine version, answers as expired without an engine call; a token of the kind and layout continues.
    [Fact]
    public async Task Tokens_of_a_removed_kind_or_another_key_layout_answer_as_expired()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "needle" };
        var first = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page;
        var value = Decode(f, first.Continuation!);
        Assert.Equal(Corfedo.Runtime.Security.ReadContinuationKind.Search, value.Kind); Assert.Equal(29, value.Position.Length);
        var tokens = new Corfedo.Runtime.Security.GatewayContinuationTokens(f.Serving.Forge.Encryption, Corfedo.Testing.Execution.ActorOperation.Context(f.Authority));
        // Signing the token again with its own kind reproduces it.
        Assert.Equal(first.Continuation, Corfedo.Testing.Search.ContinuationTokenKinds.WithKind(f.Serving.Forge.Encryption, f.Authority, first.Continuation!, 1));
        Assert.Single((await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken)).Page.Results);
        var calls = f.First.Requests.Count + f.Second.Requests.Count;
        // ReadContinuationKind defines neither 4 nor 5.
        var removed = new[] { 4, 5 }.Select(kind => Corfedo.Testing.Search.ContinuationTokenKinds.WithKind(f.Serving.Forge.Encryption, f.Authority,
            first.Continuation!, (byte)kind)).ToArray();
        var prefixed = tokens.Create(value with { Position = [.. new byte[8], .. value.Position] });
        var repository = tokens.Create(value with { Position = [3, .. new byte[8]] });
        foreach (var token in removed.Concat([prefixed, repository]))
            Assert.Equal(FailureCode.ContinuationExpired, (await Assert.ThrowsAsync<OperationFailure>(() =>
                gateway.InvokeAsync(request with { Continuation = token }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        // A key of another layout answers as expired also when the scope resolves to no repository.
        var nowhere = request with { Scope = new() { Repositories = [new RepositoryNameSelector { Name = "nomatch" }] } };
        foreach (var token in new[] { prefixed, repository })
            Assert.Equal(FailureCode.ContinuationExpired, (await Assert.ThrowsAsync<OperationFailure>(() =>
                gateway.InvokeAsync(nowhere with { Continuation = token }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(calls, f.First.Requests.Count + f.Second.Requests.Count);
    }

    // A continuation continues only the request that produced it, and a changed request fails without an engine call. A request of
    // another projection (select:repo, type:path) reads keys of another layout, so it answers as expired; a request changed within its
    // projection (text, the case of a phrase, range cap, page size) is an invalid argument.
    [Fact]
    public async Task A_changed_request_answers_as_expired_for_another_projection_and_as_invalid_within_its_own()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "\"needle\"" };
        var token = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page.Continuation!;
        var calls = f.First.Requests.Count + f.Second.Requests.Count;
        foreach (var (changed, code) in new[]
        {
            (request with { Query = "\"needle\" select:repo" }, FailureCode.ContinuationExpired),
            (request with { Query = "type:path \"needle\"" }, FailureCode.ContinuationExpired),
            (request with { Query = "\"other\"" }, FailureCode.InvalidArgument),
            (request with { Query = "case:yes \"needle\"" }, FailureCode.InvalidArgument),
            (request with { Options = new() { MaxRangesPerHit = 1 } }, FailureCode.InvalidArgument),
            (request with { Options = new() { PageSize = 1 } }, FailureCode.InvalidArgument)
        })
            Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() =>
                gateway.InvokeAsync(changed with { Continuation = token }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(calls, f.First.Requests.Count + f.Second.Requests.Count);
        Assert.Single((await gateway.InvokeAsync(request with { Continuation = token }, f.Authority, TestContext.Current.CancellationToken)).Page.Results);
    }

    // Two groups page through file names and through repositories with signed continuations: each page continues where the merged
    // page ended, and following the continuations delivers every result once, in order.
    [Theory]
    [InlineData("type:path needle", Corfedo.Engine.Protocol.V1.SearchResultType.FileName, 2)]
    [InlineData("select:repo needle", Corfedo.Engine.Protocol.V1.SearchResultType.Repository, 1)]
    public async Task Two_groups_page_through_signed_continuations(string text, Corfedo.Engine.Protocol.V1.SearchResultType type, int pageSize)
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var other = await f.TwoGroupsAsync();
        var relevances = new Dictionary<ulong, long[]> { [(ulong)f.Serving.RepositoryId] = [9, 7, 5], [(ulong)other] = [8, 6, 4] };
        f.First.OnCall = f.Second.OnCall = (request, _) => Task.FromResult(Step(request, relevances));
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = text, Options = new() { PageSize = pageSize } };
        var delivered = new List<string>(); string? continuation = null; var pages = 0;
        do
        {
            foreach (var state in new[] { f.First, f.Second }) state.Requests.Clear();
            var page = (await gateway.InvokeAsync(request with { Continuation = continuation }, f.Authority, TestContext.Current.CancellationToken)).Page;
            var sent = f.First.Requests.Concat(f.Second.Requests).ToArray();
            Assert.Equal(2, sent.Length); Assert.All(sent, x => Assert.Equal(type, x.Options.ResultType));
            Assert.Equal(2, sent.Select(x => x.Builds.RepositoryIds[0]).Distinct().Count());
            if (continuation is not null) Assert.All(sent, x => Assert.Equal(Google.Protobuf.ByteString.CopyFrom(Decode(f, continuation).Position), x.After));
            delivered.AddRange(page.Results.Select(x => x switch
            {
                CodeFileSearchResult file => file.Path, CodeRepositorySearchResult repository => repository.RepositoryId.ToString(), _ => "?"
            }));
            Assert.InRange(page.Results.Count, 1, pageSize);
            continuation = page.Continuation; pages++;
        } while (continuation is not null && pages < 10);
        Assert.Null(continuation);
        var ids = new[] { f.Serving.RepositoryId, other }.Order().Select(x => x.ToString());
        Assert.Equal(type == Corfedo.Engine.Protocol.V1.SearchResultType.Repository ? ids : ["src/f9.cs", "src/f8.cs", "src/f7.cs", "src/f6.cs", "src/f5.cs", "src/f4.cs"], delivered);
        Assert.Equal(type == Corfedo.Engine.Protocol.V1.SearchResultType.Repository ? 2 : 3, pages);
    }

    // A step that commits only rejections returns a page without hits and with a next: the page is signed, continues from that next and
    // the following page delivers the hit after it.
    [Fact]
    public async Task A_signed_page_without_hits_advances_to_the_next_page()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        var position = new Corfedo.Engine.Protocol.V1.FilePosition { RepositoryId = (ulong)f.Serving.RepositoryId, FileOrdinal = 4 };
        var frontier = EngineOrderKeys.File(9, position);
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        {
            var page = new Corfedo.Engine.Protocol.V1.SearchPage { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 } };
            if (request.After.IsEmpty) { page.Execution.PartialReasons.Add(Corfedo.Engine.Protocol.V1.PartialReason.WorkLimit); page.Next = frontier; }
            else page.Results.Add(FileResult(request, 2));
            return Task.FromResult(new Corfedo.Engine.Protocol.V1.SearchResponse { Page = page });
        };
        var gateway = f.Serving.Forge.Search(false);
        var request = new SearchCodeRequest { Query = "needle" };
        var empty = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Empty(empty.Results); Assert.Equal(CodeSearchStatus.Complete, empty.Status);
        Assert.Equal(frontier.ToByteArray(), Decode(f, empty.Continuation!).Position);
        // Either node may answer either page, so only the requests of the continued page are compared.
        foreach (var state in new[] { f.First, f.Second }) state.Requests.Clear();
        var next = (await gateway.InvokeAsync(request with { Continuation = empty.Continuation }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Single(next.Results); Assert.Null(next.Continuation);
        Assert.Equal(frontier, Assert.Single(f.First.Requests.Concat(f.Second.Requests)).After);
    }

    // One engine step of a group: its repository's results after the position, a page at most, with a next while more remain.
    private static Corfedo.Engine.Protocol.V1.SearchResponse Step(Corfedo.Engine.Protocol.V1.SearchRequest request, Dictionary<ulong, long[]> relevances)
    {
        var repository = request.Builds.RepositoryIds[0];
        var page = new Corfedo.Engine.Protocol.V1.SearchPage { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 } };
        bool After(Google.Protobuf.ByteString key) => request.After.IsEmpty || key.Span.SequenceCompareTo(request.After.Span) > 0;
        if (request.Options.ResultType == Corfedo.Engine.Protocol.V1.SearchResultType.Repository)
        {
            var key = EngineOrderKeys.Repositories(repository);
            if (After(key)) page.Results.Add(new Corfedo.Engine.Protocol.V1.SearchResult { Repository = new() { RepositoryId = repository, Order = key } });
            return new() { Page = page };
        }
        var rest = relevances[repository].Select(relevance =>
        {
            var position = new Corfedo.Engine.Protocol.V1.FilePosition { RepositoryId = repository, FileOrdinal = (uint)relevance };
            return new Corfedo.Engine.Protocol.V1.FileSearchResult { FileLength = 12, Position = position, Language = "csharp",
                File = new() { Build = request.Builds.Pins()[0], Path = $"src/f{relevance}.cs" }, Order = EngineOrderKeys.File(request.Options.ResultType, relevance, position) };
        }).Where(x => After(x.Order)).ToArray();
        foreach (var hit in rest.Take((int)request.Options.PageSize)) page.Results.Add(new Corfedo.Engine.Protocol.V1.SearchResult { File = hit });
        if (rest.Length > request.Options.PageSize) page.Next = page.Results[^1].File.Order;
        return new() { Page = page };
    }
}
