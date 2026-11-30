using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using System.Text.Json;
using Corfedo.Host.Commands;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class ServingStatusCommandTests
{
    // The privileged host command must expose persisted copy counts, typed small-fleet reasons and measured build/publication lag.
    // It reads PostgreSQL without starting Control or turning stored READY counts into a live availability claim.
    [Theory]
    [InlineData(1, "refresh_requires_two_processes")]
    [InlineData(2, "insufficient_serving_replicas")]
    public async Task Host_status_explains_capacity_and_publication_lag(int replicas, string reason)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        if (replicas == 2)
        {
            await using var db = f.Forge.Identity.SystemDb();
            await f.ServingPolicy(db).RunAsync(new() { ExpectedRevision = 1, ReplicaCount = 2 }, TestContext.Current.CancellationToken);
        }
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        if (replicas == 1)
        {
            Assert.True(await f.PublishAsync(build)); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
            // The only node has no room for the serving and the next build together.
            await f.FillNodeAsync(node); build = await f.AcceptAsync();
        }
        await f.ReconcileAsync(build);
        using var status = await RunAsync(f.Forge.Identity, f.RepositoryId);
        var root = status.RootElement; var evaluation = root.GetProperty("StoredEvaluation");
        Assert.Equal(reason, evaluation.GetProperty("WaitingReason").GetString());
        Assert.Equal(replicas, root.GetProperty("Policy").GetProperty("ReplicaCount").GetInt32());
        Assert.Equal(replicas, evaluation.GetProperty("DesiredReplicaCount").GetInt32());
        Assert.Equal(1, evaluation.GetProperty("EligibleNodeCount").GetInt32());
        Assert.Equal(replicas == 1 ? 1 : 0, evaluation.GetProperty("ServingReadyReplicaCount").GetInt32());
        Assert.Equal(replicas == 1 ? 0 : 1, evaluation.GetProperty("TargetReadyReplicaCount").GetInt32());
        Assert.True(evaluation.GetProperty("LastEvaluatedAt").GetDateTimeOffset() <= root.GetProperty("DatabaseTime").GetDateTimeOffset());
        Assert.True(root.GetProperty("LatestBuildAgeSeconds").GetDouble() >= 0);
        Assert.True(root.GetProperty("TargetPublicationWaitSeconds").GetDouble() >= 0);
        Assert.Equal(replicas == 1 ? JsonValueKind.Number : JsonValueKind.Null, root.GetProperty("LastPublicationLatencySeconds").ValueKind);
        Assert.Equal(build.TargetBuildId, root.GetProperty("Publication").GetProperty("TargetBuildId").GetGuid());
    }

    // A repository without a build must have explicit absent publication/evaluation/timing data, and runtime credentials
    // or another tenant's repository ID must not obtain its administrative status.
    [Fact]
    public async Task Empty_status_and_operator_tenant_boundaries_are_explicit()
    {
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await f.CreateBuildRequestAsync();
        using var status = await RunAsync(f.Identity, request.RepositoryId);
        Assert.Equal(JsonValueKind.Null, status.RootElement.GetProperty("Publication").ValueKind);
        Assert.Equal(JsonValueKind.Null, status.RootElement.GetProperty("StoredEvaluation").ValueKind);
        Assert.Equal(JsonValueKind.Null, status.RootElement.GetProperty("LatestBuildAgeSeconds").ValueKind);
        Assert.Equal(0, status.RootElement.GetProperty("FailedEvents").GetInt64());
        using var denied = await RunAsync(f.Identity, request.RepositoryId, await f.Identity.Database.CreateRuntimeConnectionAsync(), success: false);
        using var missing = await RunAsync(f.Identity, request.RepositoryId, tenant: f.Identity.OtherTenant, success: false);
    }

    private static async Task<JsonDocument> RunAsync(IdentityFixture identity, long repository,
        string? connection = null, Guid? tenant = null, bool success = true)
    {
        using var files = new EngineArtifactFixture(); var path = Path.Combine(files.Root, "status.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new ServingStatusConfiguration { TenantId = tenant ?? identity.Tenant, RepositoryId = repository }));
        var result = await TestProcess.RunAsync("dotnet", [typeof(ServingStatusCommand).Assembly.Location, "serving-status", "--configuration", path],
            new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = connection ?? identity.Database.ConnectionString }, "", TimeSpan.FromSeconds(25));
        if (!success) { Assert.NotEqual(0, result.ExitCode); Assert.DoesNotContain("CurrentName", result.StandardOutput); return JsonDocument.Parse("null"); }
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain("Secret", result.StandardOutput); Assert.DoesNotContain("Token", result.StandardOutput);
        return JsonDocument.Parse(result.StandardOutput);
    }
}
