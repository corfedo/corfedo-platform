using Corfedo.Troupe.Testing;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Catalog;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class SearchCodeTests
{
    // A scope that matches no authorized repository is an empty, complete selection: no engine call, and the ignored selector is reported.
    [Fact]
    public async Task A_scope_matching_no_repository_returns_an_empty_page_with_its_ignored_entries()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        await WarmAsync(f);
        var search = f.Serving.Forge.Search(false); var ct = TestContext.Current.CancellationToken;
        var pages = new[]
        {
            (await search.InvokeAsync(new SearchCodeRequest { Query = "repo:^nomatch$ needle" }, f.Authority, ct)).Page,
            (await search.InvokeAsync(new SearchCodeRequest { Query = "repo:^nomatch$ where is the retry policy" }, f.Authority, ct)).Page,
        };
        foreach (var page in pages)
        {
            Assert.Equal(CodeSearchStatus.Complete, page.Status); Assert.Empty(page.Results); Assert.Empty(page.Repositories);
            Assert.Equal(0, page.Coverage.Total); Assert.Equal(0, page.Scope!.IncludedCount);
            Assert.Equal("^nomatch$", Assert.IsType<RepositoryRegexSelector>(Assert.IsType<IgnoredRepositorySelection>(Assert.Single(page.Scope.Ignored)).Selector).Pattern);
        }
        var nowhere = new SearchScope { Repositories = [new RepositoryNameSelector { Name = "nomatch" }] };
        var symbols = await search.InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example", Scope = nowhere }, f.Authority, ct);
        Assert.Equal(CodeSearchStatus.Complete, symbols.Status); Assert.Empty(symbols.Matches); Assert.Equal(0, symbols.Scope!.IncludedCount);
        var completions = await search.InvokeAsync(new CompleteCodeRequest { Field = CodeCompletionField.Filename, Prefix = "Ex", Scope = nowhere }, f.Authority, ct);
        Assert.Equal(CodeSearchStatus.Complete, completions.Status); Assert.Empty(completions.Suggestions);
        Assert.Empty(f.First.Requests.Concat(f.Second.Requests));
    }

    // A discovered repository that was never built has no serving build: it is unavailable to the search and reported as not indexed.
    [Fact]
    public async Task A_repository_without_a_serving_build_is_reported_as_not_indexed()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        await WarmAsync(f);
        var other = await f.DiscoverOtherRepositoryAsync();
        await f.Serving.Forge.WaitForReadStateAsync();
        var page = (await f.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "needle" },
            f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(CodeSearchStatus.Partial, page.Status);
        var coverage = Assert.Single(page.Repositories);
        Assert.Equal((other, SearchCoverageState.Unavailable, SearchCoverageFailure.NotIndexed), (coverage.RepositoryId, coverage.State, coverage.Failure));
        Assert.Equal((2, 1), (page.Coverage.Total, page.Coverage.Unavailable));
    }

    // Text search runs production scope/execution/confirmation, clamps deployment limits and uses zero database commands when warm, with history enabled.
    // Continuations bind intent, use the current invocation provenance, preserve ignored scope and distinguish expiry; only the first page records after the controlled queue drains.
    [Fact]
    public async Task Warm_search_and_continuation_bind_intent_and_emit_one_event_per_page()
    {
        var capture = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, capture, new() { MaximumPageSize = 1, MaximumSnippetBytes = 16 });
        await WarmAsync(f); var caller = f.Authority with { Provenance = f.Authority.Provenance with { UserAgent = "first-page" } };
        var request = new SearchCodeRequest { Query = "case:yes repo:corfedo/* needle kind:class", History = SearchHistoryRecording.ExplicitSubmission,
            Scope = new() { ExcludedRepositories = [new RepositoryNameSelector { Name = "unmatched" }] },
            Options = new() { PageSize = 100, SnippetBytes = 1024 } };
        f.Commands.Reset(); var page = (await f.Serving.Forge.Search(false).InvokeAsync(request, caller, TestContext.Current.CancellationToken)).Page;
        AssertWarm(f); Assert.Equal(CodeSearchStatus.Complete, page.Status); Assert.Single(page.Results); Assert.NotNull(page.Continuation);
        Assert.Equal(1, page.Scope!.IncludedCount); Assert.Single(page.Scope!.Ignored);
        Assert.Equal(1, page.Coverage.Total);
        Assert.Equal(1, page.Coverage.Complete);
        Assert.Empty(page.Repositories);
        Assert.False(page.OutputTruncated);
        var wire = Assert.Single(f.First.Requests.Concat(f.Second.Requests)); Assert.Equal(1U, wire.Options.PageSize); Assert.Equal(16U, wire.Options.SnippetBytes);
        Assert.Equal(SearchAst.NodeOneofCase.AndNode, wire.Query.NodeCase);
        Assert.Contains(wire.Query.AndNode.Children, x => x.Text is { Text: "needle" });
        Assert.Contains(wire.Query.AndNode.Children, x => x.Filter?.SymbolKind == SymbolKind.Class);
        var firstEvent = Assert.Single(capture.Messages); Assert.True(firstEvent.RecordsHistory); Assert.Equal(1, firstEvent.ResultCount);
        Assert.False(firstEvent.ResultCountLowerBound); Assert.Equal(1, firstEvent.RepositoriesSearched);
        Assert.Equal(GatewaySearchScopeFeatures.Repositories | GatewaySearchScopeFeatures.Exclusions, firstEvent.ScopeFeatures);
        Assert.Equal("first-page", firstEvent.Provenance.UserAgent); Assert.Null(firstEvent.Search!.Scope.RepositoryIds);
        f.Commands.Reset();
        var next = (await f.Serving.Forge.Search(false).InvokeAsync(request with { Continuation = page.Continuation, History = SearchHistoryRecording.Disabled }, caller with { Provenance = caller.Provenance with { UserAgent = "next-page" } }, TestContext.Current.CancellationToken)).Page;
        AssertWarm(f); Assert.NotNull(next.Continuation);
        Assert.Equal(1, next.Scope!.IncludedCount); Assert.Equal(Assert.Single(page.Scope.Ignored), Assert.Single(next.Scope.Ignored));
        Assert.Equal(page.Coverage, next.Coverage);
        Assert.Empty(next.Repositories);
        Assert.False(next.OutputTruncated);
        Assert.Equal(Assert.IsType<CodeFileSearchResult>(page.Results[0]).Source, Assert.IsType<CodeFileSearchResult>(next.Results[0]).Source); Assert.Equal(2UL, Assert.IsType<CodeFileSearchResult>(next.Results[0]).ContentMatch!.Ranges[0].Start);
        Assert.Equal("next-page", capture.Messages.Last().Provenance.UserAgent); Assert.False(capture.Messages.Last().RecordsHistory);
        var calls = f.First.Requests.Count + f.Second.Requests.Count;
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false).InvokeAsync(request with { Continuation = page.Continuation, Query = "different" }, caller, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(calls, f.First.Requests.Count + f.Second.Requests.Count); Assert.Equal(GatewayReadCompletedOutcome.Invalid, capture.Messages.Last().Outcome);
        var expired = Expire(f, page.Continuation!, caller);
        Assert.Equal(FailureCode.ContinuationExpired, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false).InvokeAsync(request with { Continuation = expired }, caller, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(4, capture.Messages.Count); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, capture);
        await using var check = f.Serving.Forge.Identity.TenantDb(); var history = await check.SearchHistoryEntries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(request.Query, history.Query); Assert.Null(history.Scope.RepositoryIds);
    }

    // A /…/ term is a content regex even when it looks like a filter. Text resolves owned contexts and ANDs a literal directory restriction into the engine AST.
    // Each page resolves the current context revision on both application transports.
    [Fact]
    public async Task Regex_and_context_directory_scope_keep_their_distinct_contracts()
    {
        var captured = Capture(); await using var f = await FixtureAsync(TestOperations.Register, captured); var gateway = f.Serving.Forge.Search(false);
        await gateway.InvokeAsync(new SearchCodeRequest { Query = "case:yes /repo:literal/" }, f.Authority, TestContext.Current.CancellationToken);
        var regex = Assert.Single(f.First.Requests.Concat(f.Second.Requests)).Query.Regex;
        Assert.Equal("repo:literal", regex.Pattern); Assert.Equal(CaseMode.Yes, regex.CaseMode);
        var contextId = Guid.NewGuid();
        await using (var db = f.Serving.Forge.Identity.TenantDb())
        {
            db.SavedRepositoryContexts.Add(new() { TenantId = f.Serving.Tenant, ActorId = f.Serving.Forge.Identity.Actor, ContextId = contextId, Name = "saved" });
            db.SavedContextRepositories.Add(new() { TenantId = f.Serving.Tenant, ContextId = contextId, RepositoryId = f.Serving.RepositoryId });
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForFeedAsync();
        var request = new SearchCodeRequest { Query = "context:saved needle", Scope = new()
            { Directory = new() { RepositoryId = f.Serving.RepositoryId, Prefix = "src/core.v1" } } };
        var page = (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page; Assert.Equal(1, page.Scope!.IncludedCount);
        var query = f.First.Requests.Concat(f.Second.Requests).Single(x => x.Query.NodeCase == SearchAst.NodeOneofCase.AndNode).Query;
        Assert.Contains(query.AndNode.Children, x => x.Filter?.PathRegex == "^src/core\\.v1/");
        var calls = f.First.Requests.Count + f.Second.Requests.Count;
        await using (var db = f.Serving.Forge.Identity.TenantDb())
        { (await db.SavedRepositoryContexts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        await f.Serving.Forge.WaitForFeedAsync();
        var next = (await gateway.InvokeAsync(request with { Continuation = page.Continuation }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Single(next.Results);
        Assert.Equal(calls + 1, f.First.Requests.Count + f.Second.Requests.Count); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // count: lowers the request's page size and timeout: sets the deadline up to the ceiling. A union of scopes continues to the next page
    // under the same intent and reports an alternative that matches nothing; a changed count: is another intent, a changed timeout: is not.
    [Fact]
    public async Task Count_timeout_and_scope_unions_shape_the_read_and_its_continuation()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture(), new() { Deadline = TimeSpan.FromSeconds(5), MaximumDeadline = TimeSpan.FromSeconds(20) });
        var gateway = f.Serving.Forge.Search(false); var ct = TestContext.Current.CancellationToken;
        var union = $"(repo:{System.Text.RegularExpressions.Regex.Escape(await f.RepositoryNameAsync())} or repo:nothing)";
        SearchCodeRequest Request(string options) => new() { Query = $"needle {options} {union}", Options = new() { PageSize = 10 } };
        // Either node may serve a call, so the engine request of a call is the one request the nodes received during it.
        async Task<(CodeSearchPage Page, SearchRequest Wire)> Search(SearchCodeRequest request)
        {
            var (first, second) = (f.First.Requests.Count, f.Second.Requests.Count);
            var page = (await gateway.InvokeAsync(request, f.Authority, ct)).Page;
            return (page, Assert.Single(f.First.Requests.Skip(first).Concat(f.Second.Requests.Skip(second))));
        }
        var (page, wire) = await Search(Request("count:1 timeout:15s"));
        Assert.Single(page.Results); Assert.NotNull(page.Continuation); Assert.Equal(1, page.Scope!.IncludedCount);
        Assert.Contains(page.Scope.Ignored, x => x is IgnoredRepositorySelection { Selector: RepositoryRegexSelector { Pattern: "nothing" } });
        Assert.Equal(1U, wire.Options.PageSize); Assert.InRange(wire.Budget.DeadlineMs, 5001U, 15000U);

        var (next, nextWire) = await Search(Request("count:1 timeout:1s") with { Continuation = page.Continuation });
        Assert.Single(next.Results); Assert.InRange(nextWire.Budget.DeadlineMs, 1U, 1000U);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(Request("count:2") with { Continuation = page.Continuation }, f.Authority, ct).AsTask())).Code);

        // A count: above the request's page size and a timeout: above the ceiling are clamped.
        var (_, clamped) = await Search(Request("count:50 timeout:60s"));
        Assert.Equal(10U, clamped.Options.PageSize); Assert.InRange(clamped.Budget.DeadlineMs, 15001U, 20000U);
    }

    // A search's engine step deadline ends a response reserve before the operation's, so a step that stops at it returns its page
    // instead of the operation failing at its deadline: the hits it has with a continuation, or its repository named as not searched
    // when it made no progress.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task A_step_stopped_at_its_engine_deadline_returns_its_page(bool progress)
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        await WarmAsync(f);
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        {
            await Task.Delay((int)request.Budget.DeadlineMs, context.CancellationToken);
            if (!progress) return new SearchResponse { NoProgress = new() { Reason = PartialReason.Deadline,
                Execution = new() { WorkUnits = 10, PartialReasons = { PartialReason.Deadline } } } };
            var response = Page(request);
            response.Page.Execution.PartialReasons.Add(PartialReason.Deadline);
            return response;
        };
        var page = (await f.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "needle", Options = new() { DeadlineMilliseconds = 1000 } },
            f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.InRange(Assert.Single(f.First.Requests.Concat(f.Second.Requests)).Budget.DeadlineMs,
            1u, 1000u - (uint)EngineStepDeadline.MaximumResponseReserve.TotalMilliseconds);
        if (progress)
        {
            Assert.Single(page.Results); Assert.NotNull(page.Continuation);
            Assert.Contains(SearchPartialReason.Deadline, page.Execution!.PartialReasons);
        }
        else
        {
            Assert.Equal(CodeSearchStatus.Unavailable, page.Status); Assert.Empty(page.Results); Assert.Null(page.Continuation);
            var gap = Assert.Single(page.Repositories);
            Assert.Equal((f.Serving.RepositoryId, SearchCoverageState.Unavailable, SearchCoverageFailure.Deadline), (gap.RepositoryId, gap.State, gap.Failure));
        }
    }

    // Invalid syntax and caller cancellation return no protected page and no history; cancellation reaches the active engine RPC.
    // An explicit empty scope returns an empty complete page without an engine call.
    [Fact]
    public async Task Failures_emit_bounded_events_without_recording_history()
    {
        var captured = Capture(); await using var f = await FixtureAsync(TestOperations.Register, captured); var gateway = f.Serving.Forge.Search(false);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new SearchCodeRequest()
            { Query = "(", History = SearchHistoryRecording.ExplicitSubmission }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        var calls = f.First.Requests.Count + f.Second.Requests.Count;
        var empty = (await gateway.InvokeAsync(new SearchCodeRequest { Query = "needle", Scope = new() { Repositories = [] } },
            f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(CodeSearchStatus.Complete, empty.Status); Assert.Empty(empty.Results); Assert.Equal(0, empty.Scope!.IncludedCount);
        Assert.Equal(calls, f.First.Requests.Count + f.Second.Requests.Count);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnCall = f.Second.OnCall = async (_, context) =>
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        using var cancellation = new CancellationTokenSource();
        var pending = gateway.InvokeAsync(new SearchCodeRequest { Query = "needle", History = SearchHistoryRecording.ExplicitSubmission }, f.Authority, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(captured.Messages.Count == 3), "cancelled read event");
        var messages = captured.Messages.ToArray(); Assert.Equal(GatewayReadCompletedOutcome.Invalid, messages[0].Outcome);
        Assert.Equal(GatewayReadCompletedOutcome.Cancelled, messages[2].Outcome); Assert.All(messages, x => Assert.False(x.RecordsHistory));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
        await using var db = f.Serving.Forge.Identity.TenantDb(); Assert.Empty(await db.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Retained events fill the publisher's byte budget, and synchronous publication faults release their reservations; neither changes successful search or adds request-path SQL.
    // The captured deliberately holds messages so the request budget is measured separately from the production batch handler's later database transaction.
    [Fact]
    public async Task Full_or_throwing_event_publication_does_not_change_search()
    {
        var capture = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, capture, readEvents: new() { MaximumRetainedBytes = 5000 }); await WarmAsync(f);
        var publisher = f.Serving.Forge.GatewayServices.GetRequiredService<GatewayReadCompletedPublisher>();
        var request = new SearchCodeRequest { Query = "needle", History = SearchHistoryRecording.ExplicitSubmission };
        for (var i = 0; i < 2; i++)
        {
            f.Commands.Reset(); var page = (await f.Serving.Forge.Search(false).InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page;
            Assert.Equal(CodeSearchStatus.Complete, page.Status); AssertWarm(f);
        }
        Assert.Single(capture.Messages); Assert.Equal(1, publisher.DroppedEvents);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, capture); Assert.Equal(0, publisher.ReservedBytes);
        capture.Throw = true;
        for (var i = 0; i < 3; i++)
        {
            f.Commands.Reset(); Assert.Equal(CodeSearchStatus.Complete, ((await f.Serving.Forge.Search(false).InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Page).Status);
            AssertWarm(f); Assert.Equal(0, publisher.ReservedBytes);
        }
        Assert.Equal(4, publisher.DroppedEvents);
        await using var db = f.Serving.Forge.Identity.TenantDb(); Assert.Single(await db.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Hit inputs bound the response; JSON escaping does not impose a second, conflicting whole-page limit.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Bounded_hits_survive_json_escaping_over_both_transports(bool remote)
    {
        var captured = Capture(); await using var f = await FixtureAsync(TestOperations.Register, captured);
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        {
            var page = Page(request); page.Page.Next = Google.Protobuf.ByteString.Empty; page.Page.Results.Clear();
            foreach (var rank in Enumerable.Range(1, 1000).Reverse())
            { var hit = FileResult(request, rank); hit.File.Position.FileOrdinal = (uint)rank; hit.File.Order = EngineOrderKeys.File(rank, hit.File.Position);
                hit.File.ContentMatch = new() { Chunks = { new SourceChunk { Range = new() { Start = 0, End = 1024 }, Content = new string('\\', 1024) } } };
                hit.File.FileLength = 1024; page.Page.Results.Add(hit); }
            return Task.FromResult(page);
        };
        var page = (await f.Serving.Forge.Search(remote).InvokeAsync(new SearchCodeRequest()
            { Query = "needle", Options = new() { PageSize = 1000, SnippetBytes = 1024 } }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(1000, page.Results.Count);
        Assert.All(page.Results, hit => Assert.Equal(new string('\\', 1024), Assert.IsType<CodeFileSearchResult>(hit).ContentMatch!.Chunks[0].Content));
        Assert.Equal(1, page.Coverage.Complete);
        Assert.Empty(page.Repositories);
        Assert.Equal(GatewayReadCompletedOutcome.Success, Assert.Single(captured.Messages).Outcome);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    [Fact]
    public async Task Warm_first_page_without_continuation_executes_no_database_commands()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        await WarmAsync(f);
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        {
            var response = Page(request);
            response.Page.Next = Google.Protobuf.ByteString.Empty;
            return Task.FromResult(response);
        };
        f.Commands.Reset();
        var result = (await f.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "needle" }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Single(result.Results);
        Assert.Null(result.Continuation);
        AssertWarm(f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revocation_applied_during_engine_call_prevents_protected_delivery(bool disableActor)
    {
        var seen = new RecordingSubscriber();
        await using var f = await FixtureAsync(TestOperations.Register, Capture(),
            overrides: builder => builder.TestServices(ProfileHost.Owner, services => services.AddSingleton<IChangeFeedSubscriber>(seen)));
        var remaining = await CatalogTestData.AddRepositoryAsync(f.Serving.Forge.Identity, external: "remaining");
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.Catalogue && x.Key == remaining.ToString())), "catalogue feed");
        await WarmAsync(f);
        f.First.OnCall = f.Second.OnCall = async (request, _) =>
        {
            var identity = f.Serving.Forge.Identity;
            var kind = disableActor ? ChangeKind.ActorSecurity : ChangeKind.TenantAccess;
            var before = seen.Rows.Count(x => x.Kind == kind);
            await using (var db = disableActor ? identity.SystemDb() : identity.TenantDb())
            {
                if (disableActor)
                {
                    var row = await db.Actors.SingleAsync(x => x.ActorId == identity.Actor);
                    row.State = ActorState.Disabled;
                    row.SecurityRevision++;
                    ChangeFeed.Record(db, kind, null, row.ActorId, row.SecurityRevision);
                }
                else
                {
                    (await db.Memberships.SingleAsync(x => x.ActorId == identity.Actor)).Role = MembershipRole.Member;
                    db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = remaining });
                    var access = await db.TenantAccessStates.SingleAsync();
                    access.Revision++;
                    ChangeFeed.Record(db, kind, identity.Tenant, (string?)null, revision: access.Revision);
                }
                await db.SaveChangesAsync();
            }
            await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Count(x => x.Kind == kind) > before), "revocation during engine call");
            var response = Page(request);
            response.Page.Next = Google.Protobuf.ByteString.Empty;
            return response;
        };
        var gateway = f.Serving.Forge.Search(false);
        var query = new SearchCodeRequest { Query = "needle" };
        if (disableActor)
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(query, f.Authority, TestContext.Current.CancellationToken))).Code);
        else
        {
            var result = (await gateway.InvokeAsync(query, f.Authority, TestContext.Current.CancellationToken)).Page;
            Assert.True(result.ScopeReduced);
            Assert.Empty(result.Results);
            Assert.Equal(1, result.Scope!.IncludedCount);
            Assert.DoesNotContain(result.Repositories, x => x.RepositoryId == f.Serving.RepositoryId);
        }
        Assert.Single(f.First.Requests.Concat(f.Second.Requests));
    }

    // A page names the texts the engine did not search, as the groups' pages name them.
    [Fact]
    public async Task Pages_name_the_texts_the_engine_did_not_search()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        await WarmAsync(f);
        f.First.OnCall = f.Second.OnCall = (request, _) => { var response = Page(request); response.Page.UnsearchedTexts.Add("fn"); return Task.FromResult(response); };
        var page = (await f.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "fn OR needle" }, f.Authority,
            TestContext.Current.CancellationToken)).Page;
        Assert.Single(page.Results); Assert.Equal(["fn"], page.UnsearchedTexts);
    }

    // Under the default Administrators setting an administrator receives diagnostics; the same caller demoted to a member without SearchDiagnosticsRead does not.
    [Fact]
    public async Task Members_without_the_diagnostics_permission_receive_no_diagnostics()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        await WarmAsync(f);
        f.First.OnCall = f.Second.OnCall = (request, _) => { var response = Page(request); response.Page.Next = Google.Protobuf.ByteString.Empty; return Task.FromResult(response); };
        var gateway = f.Serving.Forge.Search(false);
        var query = new SearchCodeRequest { Query = "needle", Options = new() { IncludeDiagnostics = true } };
        var administrator = (await gateway.InvokeAsync(query, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Single(administrator.Results); Assert.Single(administrator.Diagnostics!.Groups);
        var identity = f.Serving.Forge.Identity;
        await using (var db = identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == identity.Actor, TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = f.Serving.RepositoryId });
            var access = await db.TenantAccessStates.SingleAsync(TestContext.Current.CancellationToken);
            access.Revision++;
            ChangeFeed.Record(db, ChangeKind.TenantAccess, identity.Tenant, (string?)null, revision: access.Revision);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        CodeSearchPage? member = null;
        await Eventual.UntilAsync(async () =>
        {
            member = (await gateway.InvokeAsync(query, f.Authority, TestContext.Current.CancellationToken)).Page;
            return member.Diagnostics is null;
        }, "member search without diagnostics");
        Assert.Single(member!.Results); Assert.NotNull(member.Execution);
    }
    // search.code runs every query form on one path: the bare words of a run are one text node, a phrase a literal, a regex a regex,
    // type:path file names with path literals and select:repo repositories, all with the engine's Search; type:symbol runs symbol
    // lookup and type:repo the repository-name search, without it.
    [Fact]
    public async Task Every_query_form_runs_on_the_one_search_path()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Capture());
        f.AnswerReads();
        var gateway = f.Serving.Forge.Search(false);
        async Task<(CodeSearchPage Page, SearchRequest? Sent)> Run(string query)
        {
            foreach (var state in new[] { f.First, f.Second }) state.Requests.Clear();
            var page = (await gateway.InvokeAsync(new SearchCodeRequest { Query = query }, f.Authority, TestContext.Current.CancellationToken)).Page;
            return (page, f.First.Requests.Concat(f.Second.Requests).SingleOrDefault());
        }
        var (text, words) = await Run("where is the retry policy");
        Assert.Equal(("where is the retry policy", SearchResultType.FileMatch), (words!.Query.Text.Text, words.Options.ResultType));
        Assert.Equal(CodeResultType.File, text.ResultType); Assert.IsType<CodeFileSearchResult>(Assert.Single(text.Results)); Assert.NotNull(text.Continuation);
        var (_, phrase) = await Run("\"retry policy\"");
        Assert.Equal(("retry policy", QueryField.Content), (phrase!.Query.Literal.Text, phrase.Query.Literal.Field));
        var (_, regex) = await Run("/retry_\\w+/");
        Assert.Equal("retry_\\w+", regex!.Query.Regex.Pattern);
        var (paths, path) = await Run("type:path retry");
        Assert.Equal((SearchResultType.FileName, "retry", QueryField.Path), (path!.Options.ResultType, path.Query.Literal.Text, path.Query.Literal.Field));
        Assert.Equal(CodeResultType.Path, paths.ResultType);
        var (repositories, selected) = await Run("select:repo retry");
        Assert.Equal((SearchResultType.Repository, "retry"), (selected!.Options.ResultType, selected.Query.Text.Text));
        Assert.Equal(f.Serving.RepositoryId, Assert.IsType<CodeRepositorySearchResult>(Assert.Single(repositories.Results)).RepositoryId);
        var (symbols, lookup) = await Run("type:symbol Example");
        Assert.Null(lookup); Assert.Equal(CodeResultType.Symbol, symbols.ResultType);
        Assert.Equal("Example", Assert.IsType<CodeSymbolSearchResult>(Assert.Single(symbols.Results)).Symbol!.Name);
        var name = await f.RepositoryNameAsync();
        var (names, listing) = await Run("type:repo " + name[(name.LastIndexOf('/') + 1)..]);
        Assert.Null(listing); Assert.Equal(CodeResultType.Repository, names.ResultType);
        Assert.Equal(f.Serving.RepositoryId, Assert.IsType<CodeRepositorySearchResult>(Assert.Single(names.Results)).RepositoryId);
    }
}
