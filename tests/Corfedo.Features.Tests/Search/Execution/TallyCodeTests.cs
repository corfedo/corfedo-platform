using System.Diagnostics;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Engine;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Troupe.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Features.Tests.Search.SearchGroups;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class TallyCodeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A group's steps follow each next to the end of its scope and add up in total, per repository and per language; the tally sends
    // no search.
    [Fact]
    public async Task One_group_runs_its_steps_to_the_end_and_adds_them_up()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(
            request.After.IsEmpty ? Step(request, [("C#", 2)], Key(1), PartialReason.WorkLimit)
            : request.After == Key(1) ? Step(request, [("Rust", 1)], Key(2), PartialReason.OutputTruncated)
            : Step(request, [("C#", 3), ("Go", 1)], ByteString.Empty));
        var tally = await f.Serving.Forge.Search(false).InvokeAsync(new TallyCodeRequest { Query = "needle" }, f.Authority, Ct);
        Assert.True(tally.Complete); Assert.Equal(7UL, tally.Files); Assert.Empty(tally.NotSearched);
        var repository = Assert.Single(tally.Repositories);
        Assert.Equal((f.Serving.RepositoryId, await f.RepositoryNameAsync(), 7UL), (repository.RepositoryId, repository.Repository, repository.Files));
        Assert.Equal([("C#", 5UL), ("Go", 1UL), ("Rust", 1UL)], tally.Languages.Select(x => (x.Language, x.Files)));
        var requests = Requests(f);
        Assert.Equal([ByteString.Empty, Key(1), Key(2)], requests.Select(x => x.After).OrderBy(x => x.Length).ThenBy(x => x.ToBase64()));
        Assert.All(requests, request =>
        {
            Assert.Equal((ulong)f.Serving.RepositoryId, Assert.Single(request.Builds.RepositoryIds));
            Assert.Equal((ulong)f.Serving.RepositoryId, Assert.Single(request.Scope.RepositoryIds));
            Assert.Equal((uint)CodeReadLimits.MaximumFileBytes, request.MaxFileBytes);
            Assert.InRange(request.Budget.DeadlineMs, 1u, 5000u - (uint)EngineStepDeadline.MaximumResponseReserve.TotalMilliseconds);
        });
        Assert.Empty(f.First.Requests.Concat(f.Second.Requests));
    }

    // The tally sends the tree the search of the same text sends: words as one text node and a phrase as a literal; type:path and
    // select:repo count the files their search lists. type:symbol and type:repo have no tally and reach no engine.
    [Fact]
    public async Task Text_and_phrase_queries_tally_the_tree_the_search_sends()
    {
        await using var f = await FixtureAsync(TestOperations.Register, Corfedo.Testing.Application.Search.ReadEventsCapture.Capture());
        var gateway = f.Serving.Forge.Search(false);
        var sent = new List<SearchAst>();
        foreach (var text in new[] { "where is the retry policy", "\"retry policy\"", "type:path retry", "select:repo retry" })
        {
            foreach (var state in new[] { f.First, f.Second }) { state.Requests.Clear(); state.TallyRequests.Clear(); }
            await gateway.InvokeAsync(new SearchCodeRequest { Query = text }, f.Authority, Ct);
            var tally = await gateway.InvokeAsync(new TallyCodeRequest { Query = text }, f.Authority, Ct);
            Assert.True(tally.Complete);
            sent.Add(Assert.Single(Requests(f)).Query);
            Assert.Equal(Assert.Single(f.First.Requests.Concat(f.Second.Requests)).Query, sent[^1]);
        }
        Assert.Equal("where is the retry policy", sent[0].Text.Text);
        Assert.Equal(("retry policy", QueryField.Content), (sent[1].Literal.Text, sent[1].Literal.Field));
        Assert.Equal(("retry", QueryField.Path), (sent[2].Literal.Text, sent[2].Literal.Field));
        foreach (var state in new[] { f.First, f.Second }) state.TallyRequests.Clear();
        foreach (var text in new[] { "type:symbol Example", "type:repo corfedo" })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () =>
                await gateway.InvokeAsync(new TallyCodeRequest { Query = text }, f.Authority, Ct))).Code);
        Assert.Empty(Requests(f));
    }

    // The operation's deadline ends the steps without failing the tally: a step that stops at its engine deadline, which ends before
    // the operation's, keeps its counts, and so does every step before a call the deadline cancels.
    [Fact]
    public async Task The_deadline_ends_the_steps_and_keeps_their_counts()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        var gateway = f.Serving.Forge.Search(false);
        foreach (var answers in new[] { true, false })
        {
            foreach (var state in new[] { f.First, f.Second }) state.TallyRequests.Clear();
            var position = (byte)0;
            f.First.OnTally = f.Second.OnTally = async (request, context) =>
            {
                if (request.After.IsEmpty) return Step(request, [("C#", 2)], Key(++position), PartialReason.WorkLimit);
                if (!answers) await Task.Delay(Timeout.Infinite, context.CancellationToken);
                await Task.Delay((int)request.Budget.DeadlineMs, context.CancellationToken);
                return Step(request, [("C#", 1)], Key(++position), PartialReason.Deadline);
            };
            var started = Stopwatch.GetTimestamp();
            var tally = await gateway.InvokeAsync(new TallyCodeRequest { Query = "timeout:1s needle" }, f.Authority, Ct);
            var elapsed = Stopwatch.GetElapsedTime(started);
            var requests = Requests(f);
            Assert.False(tally.Complete); Assert.Empty(tally.NotSearched);
            // Under load the operation's deadline can cancel the last step's call before its answer arrives.
            if (answers) Assert.InRange(tally.Files, (ulong)requests.Length, (ulong)requests.Length + 1);
            else Assert.Equal(2UL, tally.Files);
            Assert.True(answers ? requests.Length >= 2 : requests.Length == 2, $"{requests.Length} steps");
            Assert.All(requests, x => Assert.True(x.Budget.DeadlineMs <= 1000 - EngineStepDeadline.MaximumResponseReserve.TotalMilliseconds));
            Assert.InRange(elapsed, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(4));
        }
    }

    // Access is confirmed after the steps: the counts of a repository the caller lost during the tally are not returned, and the tally
    // is incomplete; a repository without a serving build is not searched.
    [Fact]
    public async Task A_repository_that_lost_access_during_the_tally_is_in_no_count()
    {
        var seen = new RecordingSubscriber();
        await using var f = await FixtureAsync(TestOperations.Register, Corfedo.Testing.Application.Search.ReadEventsCapture.Capture(),
            overrides: builder => builder.TestServices(Corfedo.Testing.Hosting.Composition.ProfileHost.Owner,
                services => services.AddSingleton<IChangeFeedSubscriber>(seen)));
        var remaining = await CatalogTestData.AddRepositoryAsync(f.Serving.Forge.Identity, external: "remaining");
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.Catalogue && x.Key == remaining.ToString())), "catalogue feed");
        f.First.OnTally = f.Second.OnTally = async (request, _) =>
        {
            var identity = f.Serving.Forge.Identity;
            var before = seen.Rows.Count(x => x.Kind == ChangeKind.TenantAccess);
            await using (var db = identity.TenantDb())
            {
                (await db.Memberships.SingleAsync(x => x.ActorId == identity.Actor)).Role = MembershipRole.Member;
                db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = remaining });
                var access = await db.TenantAccessStates.SingleAsync();
                access.Revision++;
                ChangeFeed.Record(db, ChangeKind.TenantAccess, identity.Tenant, (string?)null, revision: access.Revision);
                await db.SaveChangesAsync();
            }
            await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Count(x => x.Kind == ChangeKind.TenantAccess) > before), "revocation during the tally");
            return Step(request, [("C#", 3)], ByteString.Empty);
        };
        var tally = await f.Serving.Forge.Search(false).InvokeAsync(new TallyCodeRequest { Query = "needle" }, f.Authority, Ct);
        Assert.False(tally.Complete); Assert.Equal(0UL, tally.Files);
        Assert.Empty(tally.Repositories); Assert.Empty(tally.Languages);
        var gap = Assert.Single(tally.NotSearched);
        Assert.Equal((remaining, SearchCoverageFailure.NotIndexed), (gap.RepositoryId, gap.Failure));
        Assert.Single(Requests(f));
    }

    // Every group takes a step in each round, and the counts of the groups add up. A group that answers its first step without progress
    // is not searched, and the other group keeps its counts.
    [Fact]
    public async Task Several_groups_add_up_and_a_group_without_progress_is_not_searched()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        var other = await f.TwoGroupsAsync();
        var served = f.Serving.RepositoryId; var stalled = false;
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult((long)request.Builds.RepositoryIds[0] == other
            ? stalled ? new TallyResponse { NoProgress = new() { Reason = PartialReason.WorkLimit, Execution = new() { WorkUnits = 10, PartialReasons = { PartialReason.WorkLimit } } } }
                : Step(request, [("Go", 4)], ByteString.Empty)
            : request.After.IsEmpty ? Step(request, [("C#", 2)], Key(1), PartialReason.WorkLimit) : Step(request, [("C#", 1), ("Go", 1)], ByteString.Empty));
        var gateway = f.Serving.Forge.Search(false);
        var both = await gateway.InvokeAsync(new TallyCodeRequest { Query = "needle" }, f.Authority, Ct);
        Assert.True(both.Complete); Assert.Equal(8UL, both.Files); Assert.Empty(both.NotSearched);
        Assert.Equal(new[] { (served, 4UL), (other, 4UL) }.OrderBy(x => x.Item1), both.Repositories.Select(x => (x.RepositoryId, x.Files)));
        Assert.Equal([("Go", 5UL), ("C#", 3UL)], both.Languages.Select(x => (x.Language, x.Files)));
        Assert.Equal(new[] { served, served, other }.Order(), Requests(f).Select(x => (long)Assert.Single(x.Builds.RepositoryIds)).Order());
        foreach (var state in new[] { f.First, f.Second }) state.TallyRequests.Clear();
        stalled = true;
        var partial = await gateway.InvokeAsync(new TallyCodeRequest { Query = "needle" }, f.Authority, Ct);
        Assert.False(partial.Complete); Assert.Equal(4UL, partial.Files);
        Assert.Equal([(served, 4UL)], partial.Repositories.Select(x => (x.RepositoryId, x.Files)));
        Assert.Equal([("C#", 3UL), ("Go", 1UL)], partial.Languages.Select(x => (x.Language, x.Files)));
        var gap = Assert.Single(partial.NotSearched);
        Assert.Equal((other, SearchCoverageFailure.ResourceLimit), (gap.RepositoryId, gap.Failure));
        Assert.Equal(new[] { served, served, other }.Order(), Requests(f).Select(x => (long)x.Builds.RepositoryIds[0]).Order());
    }

    // Counts of a repository that lost access are left out; a group that held one keeps no language counts, which may count that
    // repository's files, and the tally is incomplete.
    [Fact]
    public async Task Access_reduction_leaves_out_the_lost_repository_and_its_groups_languages()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001, 1002], [1003]], f.Selector, budget);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(request.Builds.RepositoryIds.Count == 2
            ? new TallyResponse { Step = new() { Files = 5, Repositories = { new RepositoryTally { RepositoryId = 1001, Files = 2 }, new RepositoryTally { RepositoryId = 1002, Files = 3 } },
                Languages = { new LanguageTally { Language = "C#", Files = 5 } }, Execution = new() { WorkUnits = 10 } } }
            : Step(request, [("Go", 4)], ByteString.Empty));
        var progress = await TallyAsync(f, groups, snapshot, budget);
        var complete = TallyCodeHandler.Result(progress, snapshot);
        Assert.True(complete.Complete); Assert.Equal(9UL, complete.Files);
        Assert.Equal([("C#", 5UL), ("Go", 4UL)], complete.Languages.Select(x => (x.Language, x.Files)));
        var reduced = TallyCodeHandler.Result(progress, snapshot with
        {
            Repositories = [.. snapshot.Repositories.Where(x => x.RepositoryId != 1001)], ScopeReduced = true,
            Selection = snapshot.Selection! with { View = snapshot.Selection.View with { Included = [.. snapshot.Selection.View.Included.Where(x => x.RepositoryId != 1001)] } }
        });
        Assert.False(reduced.Complete); Assert.Equal(7UL, reduced.Files);
        Assert.Equal([(1003L, 4UL), (1002L, 3UL)], reduced.Repositories.Select(x => (x.RepositoryId, x.Files)));
        Assert.Equal([("Go", 4UL)], reduced.Languages.Select(x => (x.Language, x.Files)));
        Assert.Empty(reduced.NotSearched);
    }

    // A group that stops after a step counts its repositories up to the one the step stopped in, which is partly counted; the
    // repositories after it are not searched and carry the group's failure.
    [Fact]
    public async Task A_stopped_group_reports_the_repositories_after_the_one_it_stopped_in()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001, 1002, 1003]], f.Selector, budget);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(request.After.IsEmpty
            ? Counted([(1001, 2), (1002, 1)], Key(1), 1002, PartialReason.WorkLimit)
            : new TallyResponse { NoProgress = new() { Reason = PartialReason.WorkLimit, Execution = new() { WorkUnits = 10, PartialReasons = { PartialReason.WorkLimit } } } });
        var tally = TallyCodeHandler.Result(await TallyAsync(f, groups, snapshot, budget), snapshot);
        Assert.False(tally.Complete); Assert.Equal(3UL, tally.Files);
        var gap = Assert.Single(tally.NotSearched);
        Assert.Equal((1003L, SearchCoverageFailure.ResourceLimit), (gap.RepositoryId, gap.Failure));
    }

    // An inconsistent step ends its group as rejected and adds nothing, and the other groups keep their counts: a step stopped without
    // a next, a next without the repository it lies in or with one outside the group, a repository without a next, and a repository
    // below the previous step's.
    [Fact]
    public async Task An_inconsistent_step_ends_only_its_group_as_rejected()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001, 1002], [1003]], f.Selector, budget);
        var valid = Counted([(1001, 1)], Key(1), 1002, PartialReason.WorkLimit);
        var cases = new (TallyResponse First, TallyResponse? Second)[]
        {
            (Counted([(1001, 1)], ByteString.Empty, 0, PartialReason.WorkLimit), null),
            (Counted([(1001, 1)], Key(1), 0, PartialReason.Deadline), null),
            (Counted([(1001, 1)], Key(1), 1003, PartialReason.WorkLimit), null),
            (Counted([(1001, 1)], ByteString.Empty, 1001), null),
            (valid, Counted([(1002, 1)], Key(2), 1001, PartialReason.WorkLimit))
        };
        foreach (var (first, second) in cases)
        {
            f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(request.Builds.RepositoryIds.Count == 1
                ? Counted([(1003, 4)], ByteString.Empty, 0) : request.After.IsEmpty ? first : second!);
            var progress = await TallyAsync(f, groups, snapshot, budget);
            Assert.Equal((SearchCallFailure.Rejected, true), (progress[0].Failure, progress[1].Complete));
            var tally = TallyCodeHandler.Result(progress, snapshot);
            Assert.Equal(second is null ? 4UL : 5UL, tally.Files);
            Assert.Equal(second is null ? new long[] { 1001, 1002 } : [], tally.NotSearched.Select(x => x.RepositoryId));
            Assert.All(tally.NotSearched, x => Assert.Equal(SearchCoverageFailure.Rejected, x.Failure));
        }
    }

    // A query the engine does not run fails the tally as an invalid argument with its message and no counts: its groups' work is
    // returned and their replicas are released without a failover.
    [Fact]
    public async Task A_query_the_engine_does_not_run_fails_the_tally_and_returns_its_work()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001], [1002]], f.Selector, budget);
        var work = budget.RemainingWorkUnits;
        f.First.OnTally = f.Second.OnTally = (_, _) => Task.FromResult(new TallyResponse { InvalidQuery = new() { Reason = QueryError.InvalidRegex } });
        var error = await Assert.ThrowsAsync<OperationFailure>(() => TallyAsync(f, groups, snapshot, budget));
        Assert.Equal((FailureCode.InvalidArgument, CodeQueryParser.NotRun(QueryError.InvalidRegex).Message), (error.Code, error.Message));
        Assert.Equal(2, Requests(f).Length); Assert.Equal(work, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // The texts the engine did not search, which every step of the query names, are on the tally.
    [Fact]
    public async Task The_tally_names_the_texts_not_searched()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(Unsearched(request.After.IsEmpty
            ? Step(request, [("Rust", 2)], Key(1), PartialReason.WorkLimit) : Step(request, [("Rust", 1)], ByteString.Empty), "fn", "it"));
        var tally = await f.Serving.Forge.Search(false).InvokeAsync(new TallyCodeRequest { Query = "fn OR it OR needle" }, f.Authority, Ct);
        Assert.True(tally.Complete); Assert.Equal(3UL, tally.Files);
        Assert.Equal(["fn", "it"], tally.UnsearchedTexts);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(Step(request, [("Rust", 1)], ByteString.Empty));
        Assert.Empty((await f.Serving.Forge.Search(false).InvokeAsync(new TallyCodeRequest { Query = "needle" }, f.Authority, Ct)).UnsearchedTexts);
    }

    // A step that names other texts not searched than the group's previous step is inconsistent: it ends its group as rejected and
    // adds nothing.
    [Fact]
    public async Task A_step_naming_other_texts_not_searched_ends_its_group_as_rejected()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001, 1002]], f.Selector, budget);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(request.After.IsEmpty
            ? Unsearched(Counted([(1001, 1)], Key(1), 1002, PartialReason.WorkLimit), "fn")
            : Unsearched(Counted([(1002, 1)], ByteString.Empty, 0), "it"));
        var progress = Assert.Single(await TallyAsync(f, groups, snapshot, budget));
        Assert.Equal((SearchCallFailure.Rejected, false), (progress.Failure, progress.Complete));
        var tally = TallyCodeHandler.Result([progress], snapshot);
        Assert.Equal(1UL, tally.Files); Assert.Equal(["fn"], tally.UnsearchedTexts);
    }

    // Groups whose steps name other texts not searched than each other are inconsistent: the tally fails; groups that name the same
    // texts give them to the tally.
    [Fact]
    public async Task Groups_naming_other_texts_not_searched_fail_the_tally()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001], [1002]], f.Selector, budget);
        foreach (var agree in new[] { true, false })
        {
            f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(Unsearched(Step(request, [("C#", 1)], ByteString.Empty),
                agree || request.Builds.RepositoryIds[0] == 1001 ? "fn" : "it"));
            var progress = await TallyAsync(f, groups, snapshot, budget);
            Assert.All(progress, x => Assert.True(x.Complete));
            if (agree) Assert.Equal(["fn"], TallyCodeHandler.Result(progress, snapshot).UnsearchedTexts);
            else Assert.Equal(FailureCode.Unavailable, Assert.Throws<OperationFailure>(() => TallyCodeHandler.Result(progress, snapshot)).Code);
            foreach (var group in progress) group.Dispose();
        }
    }

    // A node the Gateway has no current connection for ends the group it was chosen for as unavailable; the other groups keep their
    // counts.
    [Fact]
    public async Task A_node_without_a_connection_ends_only_its_group()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(Ct);
        var (snapshot, groups) = Groups(await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), Ct), [[1001], [1002]], f.Selector, budget,
            unconnected: [1002]);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(Step(request, [("C#", 3)], ByteString.Empty));
        var tally = TallyCodeHandler.Result(await TallyAsync(f, groups, snapshot, budget), snapshot);
        Assert.False(tally.Complete);
        Assert.Equal([(1001L, 3UL)], tally.Repositories.Select(x => (x.RepositoryId, x.Files)));
        var gap = Assert.Single(tally.NotSearched);
        Assert.Equal((1002L, SearchCoverageFailure.Unavailable), (gap.RepositoryId, gap.Failure));
    }

    // An engine step deadline keeps a quarter of the remaining time for the response, at most 100 ms, so a short deadline still
    // sends a step; it is rounded down to whole milliseconds, and less than one sends none.
    [Theory]
    [InlineData(100.0, 25.0, 75u)]
    [InlineData(400.0, 100.0, 300u)]
    [InlineData(1000.0, 100.0, 900u)]
    [InlineData(1000.9, 100.0, 900u)]
    [InlineData(1.5, 0.375, 1u)]
    [InlineData(1.2, 0.3, null)]
    [InlineData(0.0, 0.0, null)]
    public void The_step_deadline_keeps_a_quarter_of_the_remaining_time_up_to_100_ms(double remainingMs, double reserveMs, uint? stepMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(reserveMs), EngineStepDeadline.ResponseReserve(TimeSpan.FromMilliseconds(remainingMs)));
        Assert.Equal(stepMs, EngineStepDeadline.Milliseconds(TimeSpan.FromMilliseconds(remainingMs)));
    }

    // A tally's validated step counts as its replica's success once access is confirmed, which clears the replica's transport
    // failures; a replica that served no step keeps them.
    [Fact]
    public async Task A_confirmed_step_clears_its_replicas_failures()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        var selector = f.Serving.Forge.GatewayServices.GetRequiredService<ReplicaSelector>();
        var nodes = (await f.PrepareAsync()).Repositories.Single().Replicas.Select(x => x.Node).ToArray();
        void Fail(int times)
        {
            foreach (var node in nodes)
                for (var i = 0; i < times; i++) selector.Acquire([node])!.Failed(new RpcException(new Status(StatusCode.Unavailable, "down")));
        }
        Fail(ReplicaSelector.FailureThreshold - 1);
        f.First.OnTally = f.Second.OnTally = (request, _) => Task.FromResult(Step(request, [("C#", 1)], ByteString.Empty));
        Assert.True((await f.Serving.Forge.Search(false).InvokeAsync(new TallyCodeRequest { Query = "needle" }, f.Authority, Ct)).Complete);
        var served = f.First.TallyRequests.IsEmpty ? f.SecondNode.Node.NodeId : f.FirstNode.Node.NodeId;
        Assert.Single(Requests(f));
        Fail(1);
        Assert.Equal([served], nodes.Where(x => selector.Load(x) is not null).Select(x => x.NodeId));
    }

    private static async Task<IReadOnlyList<TallyGroupProgress>> TallyAsync(CallFixture f, IReadOnlyList<SearchExecutionGroup> groups,
        PreparedCodeRead snapshot, ReadBudget budget)
    {
        using var place = await new TallyAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        return await new SearchTally(new EngineSearchCall(f.Pool), f.Selector, new()).ExecuteAsync(groups, snapshot,
            new() { Text = new() { Text = "needle" } }, 1024, budget, place);
    }
    private static TallyRequest[] Requests(CallFixture f) => [.. f.First.TallyRequests, .. f.Second.TallyRequests];
    // A tally key: the projection byte 6, then the position.
    private static ByteString Key(byte position) => ByteString.CopyFrom([6, .. new byte[15], position]);
    // A step of the request's first repository with the given language counts.
    private static TallyResponse Step(TallyRequest request, (string Language, ulong Files)[] languages, ByteString next, params PartialReason[] reasons)
    {
        var files = languages.Aggregate(0UL, (sum, x) => sum + x.Files);
        var step = new TallyStep { Files = files, Next = next, NextRepositoryId = next.IsEmpty ? 0 : request.Builds.RepositoryIds[0], Execution = new() { WorkUnits = 10, PartialReasons = { reasons } },
            Languages = { languages.Select(x => new LanguageTally { Language = x.Language, Files = x.Files }) } };
        if (files != 0) step.Repositories.Add(new RepositoryTally { RepositoryId = request.Builds.RepositoryIds[0], Files = files });
        return new() { Step = step };
    }
    private static TallyResponse Unsearched(TallyResponse response, params string[] texts)
    {
        response.Step.UnsearchedTexts.Add(texts);
        return response;
    }
    // A step with the given files per repository, all labelled C#.
    private static TallyResponse Counted((ulong Repository, ulong Files)[] repositories, ByteString next, ulong nextRepository, params PartialReason[] reasons)
    {
        var files = repositories.Aggregate(0UL, (sum, x) => sum + x.Files);
        return new() { Step = new() { Files = files, Next = next, NextRepositoryId = nextRepository, Execution = new() { WorkUnits = 10, PartialReasons = { reasons } },
            Repositories = { repositories.Select(x => new RepositoryTally { RepositoryId = x.Repository, Files = x.Files }) },
            Languages = { new LanguageTally { Language = "C#", Files = files } } } };
    }
    private static ReadBudget Budget(CancellationToken ct) => new(new() { Deadline = TimeSpan.FromSeconds(10) }, null, null, ct);
}
