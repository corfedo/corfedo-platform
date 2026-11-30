using System.Text.Json;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class EngineNodeCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The host reports a registered node's admission state, revokes it without the secret key, and reports a node that never registered as
    // a failure.
    [Fact]
    public async Task Host_cli_reports_and_revokes_an_engine_node()
    {
        await using var f = await IdentityFixture.CreateAsync(); using var files = new EngineArtifactFixture();
        DateTimeOffset registeredAt;
        await using (var db = f.SystemDb())
        {
            registeredAt = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);
            var incarnation = Guid.NewGuid();
            db.EngineNodes.Add(new() { NodeId = "dev-indexer", Role = EngineNodeRole.Indexer, Incarnation = incarnation, State = EngineNodeState.Active,
                EngineRelease = "0.2.0-fixture", ProtocolVersion = 1, ArtifactFormat = 1, OutputRevision = Corfedo.Features.Engine.EngineCompatibility.OutputRevision,
                Slots = 1, MaximumBuildMemoryBytes = 1024 * 1024 * 1024, StorageBackends = ["shared"], RegisteredAt = registeredAt, LastHeartbeatAt = registeredAt });
            db.EngineIncarnations.Add(new() { NodeId = "dev-indexer", Incarnation = incarnation, RegistrationHash = new byte[32], RegisteredAt = registeredAt });
            await db.SaveChangesAsync(Ct);
        }
        async Task<(int ExitCode, JsonElement? Status)> RunAsync(string action, string nodeId)
        {
            var path = Path.Combine(files.Root, "node.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { NodeId = nodeId }), Ct);
            var result = await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.EngineNodeCommand).Assembly.Location,
                "engine-node", action, "--configuration", path], new Dictionary<string, string>
                { ["CORFEDO_ConnectionStrings__Migration"] = f.Database.ConnectionString }, "", TimeSpan.FromSeconds(30));
            return (result.ExitCode, result.ExitCode == 0 ? JsonDocument.Parse(result.StandardOutput).RootElement.Clone() : null);
        }

        var (code, status) = await RunAsync("status", "dev-indexer");
        Assert.Equal(0, code);
        Assert.Equal("Indexer", status!.Value.GetProperty("Role").GetString());
        Assert.True(status.Value.GetProperty("Admitted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.Value.GetProperty("RevokedBefore").ValueKind);

        (code, status) = await RunAsync("revoke", "dev-indexer");
        Assert.Equal(0, code);
        Assert.False(status!.Value.GetProperty("Admitted").GetBoolean());
        var revokedBefore = status.Value.GetProperty("RevokedBefore").GetDateTimeOffset();
        Assert.True(revokedBefore > registeredAt);

        (code, status) = await RunAsync("status", "dev-indexer");
        Assert.Equal(0, code); Assert.False(status!.Value.GetProperty("Admitted").GetBoolean());
        Assert.NotEqual(0, (await RunAsync("revoke", "never-registered")).ExitCode);

        await using var check = f.SystemDb();
        var node = await check.EngineNodes.SingleAsync(Ct);
        Assert.Equal(revokedBefore, node.RevokedBefore);
        var audit = await check.AuditEvents.SingleAsync(x => x.Action == "engine.node.revoke", Ct);
        Assert.Equal("dev-indexer", audit.SubjectKey); Assert.Equal(Corfedo.Data.Entities.Audit.AuditSourceKind.Operator, audit.Source);
    }

    // The host drains and resumes a registered search node, reports it as draining and as safe to remove while it holds no copies, and
    // refuses an indexer and a node that never registered with the reason on standard error. A drain and a resume request the node's
    // change job for Control and record no node change for Gateways. The drain and the resume each record one audit entry; the repeated
    // drain and the refused commands record none.
    [Fact]
    public async Task Host_cli_drains_and_resumes_a_search_node()
    {
        await using var f = await IdentityFixture.CreateAsync(); using var files = new EngineArtifactFixture();
        await using (var db = f.SystemDb())
        {
            var registeredAt = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);
            foreach (var (id, role) in new[] { ("dev-search", EngineNodeRole.Search), ("dev-indexer", EngineNodeRole.Indexer) })
            {
                var incarnation = Guid.NewGuid();
                db.EngineNodes.Add(new() { NodeId = id, Role = role, Incarnation = incarnation, State = EngineNodeState.Active,
                    EngineRelease = "0.2.0-fixture", ProtocolVersion = 1, ArtifactFormat = 1, StorageBackends = ["shared"],
                    OutputRevision = role == EngineNodeRole.Indexer ? Corfedo.Features.Engine.EngineCompatibility.OutputRevision : 0,
                    Slots = role == EngineNodeRole.Indexer ? 1 : 0, MaximumBuildMemoryBytes = role == EngineNodeRole.Indexer ? 1024 * 1024 * 1024 : 0,
                    ManagedMemoryBytes = role == EngineNodeRole.Search ? 1024 * 1024 * 1024 : 0, MaximumDiskBytes = role == EngineNodeRole.Search ? 1024 * 1024 * 1024 : 0,
                    MaximumArtifactBytes = role == EngineNodeRole.Search ? 1024 * 1024 : 0, MaximumAssignments = role == EngineNodeRole.Search ? 16 : 0,
                    LoadConcurrency = role == EngineNodeRole.Search ? 1 : 0, AdvertisedEndpoint = role == EngineNodeRole.Search ? "https://search.example:8443" : "",
                    RegisteredAt = registeredAt, LastHeartbeatAt = registeredAt });
                db.EngineIncarnations.Add(new() { NodeId = id, Incarnation = incarnation, RegistrationHash = new byte[32], RegisteredAt = registeredAt });
            }
            await db.SaveChangesAsync(Ct);
        }
        async Task<(int ExitCode, JsonElement? Status, string Error)> RunAsync(string action, string nodeId)
        {
            var path = Path.Combine(files.Root, "node.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { NodeId = nodeId }), Ct);
            var result = await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.EngineNodeCommand).Assembly.Location,
                "engine-node", action, "--configuration", path], new Dictionary<string, string>
                { ["CORFEDO_ConnectionStrings__Migration"] = f.Database.ConnectionString }, "", TimeSpan.FromSeconds(30));
            return (result.ExitCode, result.ExitCode == 0 ? JsonDocument.Parse(result.StandardOutput).RootElement.Clone() : null, result.StandardError);
        }
        async Task<(EngineNodeState State, long AuthorityRevision)> SearchAsync()
        {
            await using var db = f.SystemDb();
            var node = await db.EngineNodes.AsNoTracking().SingleAsync(x => x.NodeId == "dev-search", Ct);
            return (node.State, node.AuthorityRevision);
        }
        // Removes the search node's outstanding change jobs and returns how many there were.
        async Task<int> TakeChangeJobsAsync()
        {
            await using var db = f.SystemDb();
            return await db.Database.ExecuteSqlAsync(
                $"DELETE FROM work.jobs WHERE definition = {Corfedo.Features.Fleet.NodeChanges.NodeChangeWork.Definition.Key} AND subject_id = 'dev-search'", Ct);
        }

        var (code, status, _) = await RunAsync("status", "dev-search");
        Assert.Equal(0, code);
        Assert.Equal("Active", status!.Value.GetProperty("State").GetString()); Assert.True(status.Value.GetProperty("SafeToRemove").GetBoolean());

        (code, status, _) = await RunAsync("drain", "dev-search");
        Assert.Equal(0, code);
        Assert.Equal("Draining", status!.Value.GetProperty("State").GetString()); Assert.True(status.Value.GetProperty("SafeToRemove").GetBoolean());
        var drained = await SearchAsync(); Assert.Equal((EngineNodeState.Draining, 1), drained);
        Assert.Equal(1, await TakeChangeJobsAsync());
        (code, status, _) = await RunAsync("drain", "dev-search");
        Assert.Equal(0, code); Assert.Equal(drained, await SearchAsync()); Assert.Equal(0, await TakeChangeJobsAsync());
        (code, status, _) = await RunAsync("status", "dev-search");
        Assert.Equal(0, code); Assert.Equal("Draining", status!.Value.GetProperty("State").GetString());

        (code, status, _) = await RunAsync("resume", "dev-search");
        Assert.Equal(0, code); Assert.Equal("Active", status!.Value.GetProperty("State").GetString());
        Assert.Equal((EngineNodeState.Active, 1), await SearchAsync()); Assert.Equal(1, await TakeChangeJobsAsync());

        (code, status, _) = await RunAsync("status", "dev-indexer");
        Assert.Equal(0, code); Assert.Equal(JsonValueKind.Null, status!.Value.GetProperty("SafeToRemove").ValueKind);
        foreach (var action in new[] { "drain", "resume" })
        {
            var indexer = await RunAsync(action, "dev-indexer");
            Assert.NotEqual(0, indexer.ExitCode); Assert.Contains("indexer", indexer.Error);
            var unknown = await RunAsync(action, "never-registered");
            Assert.NotEqual(0, unknown.ExitCode); Assert.Contains("never registered", unknown.Error);
        }
        await using var check = f.SystemDb();
        Assert.Equal(EngineNodeState.Active, (await check.EngineNodes.AsNoTracking().SingleAsync(x => x.NodeId == "dev-indexer", Ct)).State);
        Assert.False(await check.ChangeFeed.AnyAsync(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.Node && x.Key == "dev-search", Ct));
        var audit = await check.AuditEvents.Where(x => x.Action.StartsWith("engine.node.")).OrderBy(x => x.CreatedAt).ToArrayAsync(Ct);
        Assert.Equal([("engine.node.drain", "engine-node drain"), ("engine.node.resume", "engine-node resume")], audit.Select(x => (x.Action, x.SourceName)));
        Assert.All(audit, x => Assert.Equal(("dev-search", Corfedo.Data.Entities.Audit.AuditSourceKind.Operator), (x.SubjectKey, x.Source)));
    }
}
