using Corfedo.Ai.Conversations;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Tools;
using Corfedo.Data.Entities.Ai;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Execution.Tools;

/// <summary>Assignment of conversation-scoped evidence ordinals: one per thing, under concurrency, only for open runs.</summary>
[Trait("Category", "Integration")]
public sealed class AssignEvidenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Concurrent_assignments_give_each_thing_one_ordinal_and_a_stopped_run_none()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Hold();
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var fence = new AgentFence
        {
            TenantId = fixture.Tenant, RunId = started.RunId!.Value, Lease = new(ExecutionTestHost.Source(host), Guid.NewGuid(), new OwnerId(Guid.NewGuid()), 1), AttemptNumber = 1
        };
        EvidenceIdentity File(string path, int? lines = null) =>
            new() { Kind = EvidenceKind.Source, RepositoryId = 7, Revision = new string('a', 40), Path = path, LineCount = lines };
        EvidenceIdentity[] repository = [new() { Kind = EvidenceKind.Repository, RepositoryId = 7 }];

        var assigned = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => ExecutionTestHost.System(host, new AssignEvidence
        {
            Fence = fence, Items = i % 2 == 0 ? [File("a.cs"), File("b.cs"), .. repository] : [File("b.cs", 12), File("a.cs"), File("a.cs"), .. repository]
        })));

        var (a, b, r) = (assigned[0]![0], assigned[0]![1], assigned[0]![2]);
        Assert.Equal(3, new[] { a, b, r }.Distinct().Count());
        Assert.All(assigned.Where((_, i) => i % 2 == 0), x => Assert.Equal([a, b, r], x!));
        Assert.All(assigned.Where((_, i) => i % 2 == 1), x => Assert.Equal([b, a, a, r], x!));
        await using (var db = fixture.TenantDb())
        {
            var evidence = await db.ConversationEvidence.OrderBy(x => x.Ordinal).ToListAsync(Ct);
            Assert.Equal([1, 2, 3], evidence.Select(x => x.Ordinal));
            Assert.Equal(12, evidence.Single(x => x.Path == "b.cs").LineCount);
            Assert.Equal(3, (await db.Conversations.SingleAsync(Ct)).LastEvidenceOrdinal);
        }

        await ExecutionTestHost.Invoke(host, new Contracts.Ai.CancelAgentRunRequest { RunId = fence.RunId }, fixture.Authority);
        Assert.Null(await ExecutionTestHost.System(host, new AssignEvidence { Fence = fence, Items = [File("c.cs")] }));
    }

    // An advisory is one thing by its ID in every repository; a finding is one thing by its repository and number, distinct from the
    // repository itself.
    [Fact]
    public async Task Advisories_and_findings_get_one_ordinal_each()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Hold();
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var fence = new AgentFence
        {
            TenantId = fixture.Tenant, RunId = started.RunId!.Value, Lease = new(ExecutionTestHost.Source(host), Guid.NewGuid(), new OwnerId(Guid.NewGuid()), 1), AttemptNumber = 1
        };
        EvidenceIdentity Advisory(string id) => new() { Kind = EvidenceKind.Advisory, Advisory = id };
        EvidenceIdentity Finding(long repository, long id) => new() { Kind = EvidenceKind.Finding, RepositoryId = repository, FindingId = id };
        EvidenceIdentity repository = new() { Kind = EvidenceKind.Repository, RepositoryId = 7 };

        var first = await ExecutionTestHost.System(host, new AssignEvidence
        {
            Fence = fence, Items = [Advisory("GHSA-aaaa-bbbb-cccc"), Finding(7, 12), Finding(8, 12), repository, Advisory("GHSA-aaaa-bbbb-cccc")]
        });
        var second = await ExecutionTestHost.System(host, new AssignEvidence { Fence = fence, Items = [Finding(7, 12), Advisory("GHSA-aaaa-bbbb-cccc")] });

        Assert.Equal([1, 2, 3, 4, 1], first!);
        Assert.Equal([2, 1], second!);
        await using var db = fixture.TenantDb();
        var evidence = await db.ConversationEvidence.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal([(EvidenceKind.Advisory, (long?)null, "GHSA-aaaa-bbbb-cccc", (long?)null), (EvidenceKind.Finding, 7, null, 12), (EvidenceKind.Finding, 8, null, 12),
            (EvidenceKind.Repository, 7, null, null)], evidence.Select(x => (x.Kind, x.RepositoryId, x.Advisory, x.FindingId)));
    }
}
