using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using static Corfedo.Features.Tests.Search.Symbols.SymbolLookupFixture;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class CompleteCodeTests
{
    [Fact]
    public async Task Warm_prefixes_are_literal_bounded_distinct_and_emit_no_read_event()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured, new() { MaximumWorkUnits = 100, MaximumPageSize = 3 });
        await WarmAsync(f);
        f.First.OnCall = f.Second.OnCall = (input, _) =>
        {
            var output = Page(input);
            var first = output.Page.Results[0].File;
            first.File.Path = "src/A.[Z.cs";
            for (uint i = 1; i < 3; i++)
            {
                var hit = first.Clone(); hit.Position.FileOrdinal += i; hit.Order = EngineOrderKeys.File(input.Options.ResultType, EngineOrderKeys.RelevanceOf(first.Order), hit.Position);
                hit.File.Path = i == 1 ? "src/A.[B.cs" : first.File.Path;
                output.Page.Results.Add(new Corfedo.Engine.Protocol.V1.SearchResult { File = hit });
            }
            output.Page.Next = Google.Protobuf.ByteString.Empty;
            return Task.FromResult(output);
        };
        f.First.OnLookup = f.Second.OnLookup = (input, _) =>
        {
            var output = LookupReply(input);
            var first = output.Page.Hits[0];
            for (uint i = 1; i < 3; i++)
            { var hit = first.Clone(); hit.Target.SymbolOrdinal += i; hit.Order = EngineOrderKeys.Declaration(10, hit.Target.File, hit.Target.SymbolOrdinal); output.Page.Hits.Add(hit); }
            output.Page.Totals = Totals((input.Builds.RepositoryIds[0], 3));
            return Task.FromResult(output);
        };
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) =>
        {
            var output = Hydrate(input);
            for (var i = 0; i < output.Matches.Count; i++) output.Matches[i].Symbol.Name = i == 1 ? "A.[B" : "A.[Z";
            return Task.FromResult(output);
        };
        foreach (var field in Enum.GetValues<CodeCompletionField>())
        {
            f.First.Requests.Clear(); f.Second.Requests.Clear(); f.First.LookupRequests.Clear(); f.Second.LookupRequests.Clear(); f.Commands.Reset();
            var page = await f.Serving.Forge.Search(false).InvokeAsync(new CompleteCodeRequest { Field = field, Prefix = "A.[", Limit = 100,
                MaximumWorkUnits = 1000, CaseSensitive = false }, f.Authority, TestContext.Current.CancellationToken);
            AssertWarm(f);
            Assert.Equal(CodeSearchStatus.Complete, page.Status);
            Assert.Equal(field switch { CodeCompletionField.Symbol => new[] { "A.[B", "A.[Z" },
                CodeCompletionField.Path => ["src/A.[B.cs", "src/A.[Z.cs"], _ => ["A.[B.cs", "A.[Z.cs"] }, page.Suggestions);
            Assert.Equal(field == CodeCompletionField.Symbol ? [] : new[] { "src/A.[B.cs", "src/A.[Z.cs" }, page.Paths);
            if (field == CodeCompletionField.Symbol)
            {
                var input = Assert.Single(f.First.LookupRequests.Concat(f.Second.LookupRequests));
                Assert.Equal(3u, input.PageSize); Assert.Equal(100ul, input.Budget.MaxWorkUnits);
                Assert.Equal("\\AA\\.\\[", input.Name.Regex.Text);
                Assert.Equal(CaseMode.No, input.Name.Regex.CaseMode);
                Assert.Equal(30ul, page.Execution!.WorkUnits);
                Assert.Empty(f.First.Requests.Concat(f.Second.Requests));
            }
            else
            {
                var input = Assert.Single(f.First.Requests.Concat(f.Second.Requests));
                Assert.Equal(3u, input.Options.PageSize); Assert.Equal(0u, input.Options.SnippetBytes);
                Assert.Equal(SearchResultType.FileName, input.Options.ResultType);
                Assert.Equal(100ul, input.Budget.MaxWorkUnits);
                Assert.Equal("\\AA\\.\\[", input.Query.Regex.Pattern);
                Assert.Equal(CaseMode.No, input.Query.Regex.CaseMode);
                Assert.Equal(field == CodeCompletionField.Path ? QueryField.Path : QueryField.Filename, input.Query.Regex.Field);
                Assert.Empty(f.First.LookupRequests.Concat(f.Second.LookupRequests));
            }
            Assert.Empty(captured.Messages);
        }
    }

    [Theory]
    [InlineData(false, "permission")]
    [InlineData(true, "permission")]
    [InlineData(false, "actor")]
    [InlineData(true, "actor")]
    [InlineData(false, "deletion")]
    [InlineData(true, "deletion")]
    public async Task Current_access_fences_suggestions(bool symbol, string fence)
    {
        var captured = Capture(); await using var f = await CreateAsync(captured);
        if (symbol) f.First.OnHydrate = f.Second.OnHydrate = async (input, _) => { await Revoke(); return Hydrate(input); };
        else f.First.OnCall = f.Second.OnCall = async (input, _) => { await Revoke(); return Page(input); };
        var input = new CompleteCodeRequest { Field = symbol ? CodeCompletionField.Symbol : CodeCompletionField.Filename, Prefix = "Ex" };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
            .InvokeAsync(input, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(captured.Messages);
        async Task Revoke()
        {
            if (fence == "actor")
            {
                await using var db = f.Serving.Forge.Identity.SystemDb();
                var actor = await db.Actors.SingleAsync(x => x.ActorId == f.Authority.ActorId);
                actor.State = Corfedo.Data.Entities.Identity.ActorState.Disabled; actor.SecurityRevision++; await db.SaveAuthorityAsync();
            }
            else if (fence == "permission")
            {
                await using var db = f.Serving.Forge.Identity.TenantDb();
                (await db.Memberships.SingleAsync(x => x.ActorId == f.Authority.ActorId)).Role = MembershipRole.Member;
                (await db.TenantAccessStates.SingleAsync()).Revision++; await db.SaveAuthorityAsync();
            }
            else
            {
                await using var db = f.Serving.Forge.Identity.TenantDb();
                var revision = await db.Repositories.Select(x => x.Revision).SingleAsync();
                await f.Serving.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.Serving.RepositoryId, ExpectedRevision = revision }, f.Authority);
            }
            await f.Serving.Forge.WaitForFeedAsync();
        }
    }

    [Fact]
    public async Task Bounds_and_cancellation_release_admission_for_every_field()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured, new() { ActiveRequests = 1, ActivePerTenant = 1, ActivePerActor = 1,
            QueuedRequests = 0, QueuedPerTenant = 0, QueuedPerActor = 0, ActivePerNode = 1 });
        var gateway = f.Serving.Forge.Search(false);
        var valid = new CompleteCodeRequest { Field = CodeCompletionField.Filename, Prefix = "Ex" };
        foreach (var input in new[] { valid with { Prefix = "" }, valid with { Prefix = new string('é', 61) },
            valid with { Field = (CodeCompletionField)99 }, valid with { Limit = 1001 }, valid with { Limit = 0 },
            valid with { MaximumWorkUnits = 0 }, valid with { DeadlineMilliseconds = 0 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(input, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.First.Requests.Concat(f.Second.Requests));
        foreach (var field in Enum.GetValues<CodeCompletionField>())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.First.OnCall = f.Second.OnCall = async (_, context) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); }
                finally { exited.TrySetResult(); }
            };
            f.First.OnLookup = f.Second.OnLookup = async (_, context) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); }
                finally { exited.TrySetResult(); }
            };
            using var cancel = new CancellationTokenSource();
            var pending = gateway.InvokeAsync(valid with { Field = field }, f.Authority, cancel.Token).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(valid, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
            cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            f.First.OnCall = f.Second.OnCall = (input, _) => Task.FromResult(Page(input));
            f.First.OnLookup = f.Second.OnLookup = (input, _) => Task.FromResult(LookupReply(input));
            Assert.Equal(CodeSearchStatus.Complete, (await gateway.InvokeAsync(valid with { Field = field }, f.Authority, TestContext.Current.CancellationToken)).Status);
        }
        Assert.Empty(captured.Messages);
    }

    [Fact]
    public async Task Failover_keeps_all_pins_and_cutover_hydrates_the_retained_symbol()
    {
        var captured = Capture(); await using var f = await CreateAsync(captured);
        var original = (await f.PrepareAsync()).Repositories.Single().BuildId;
        var calls = 0;
        f.First.OnLookup = f.Second.OnLookup = async (input, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return new() { MissingBuilds = new() };
            await f.PublishReplacementAsync(); await f.Serving.Forge.WaitForReadStateAsync();
            return LookupReply(input);
        };
        var result = await f.Serving.Forge.Search(false).InvokeAsync(new CompleteCodeRequest { Field = CodeCompletionField.Symbol, Prefix = "Ex" }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeSearchStatus.Complete, result.Status); Assert.Equal("Example", Assert.Single(result.Suggestions));
        Assert.Equal(Assert.Single(f.First.LookupRequests).Builds, Assert.Single(f.Second.LookupRequests).Builds);
        Assert.Equal(EngineGuid.ToBytes(original!.Value), Assert.Single(f.First.HydrateRequests.Concat(f.Second.HydrateRequests)).Builds.Pins()[0].Build.BuildId);
        Assert.Empty(captured.Messages);
    }
}
