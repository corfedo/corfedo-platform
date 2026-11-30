using Corfedo.Data.Entities.Audit;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class ServingPolicyCommandTests
{
    // The actual host setup command must commit a privileged configuration and reproduce its revision on an identical retry.
    [Fact]
    public async Task Host_command_configures_policy_without_starting_runtime_roles()
    {
        await using var f = await IdentityFixture.CreateAsync(); using var files = new EngineArtifactFixture();
        var path = Path.Combine(files.Root, "serving-policy.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new ServingPolicyConfiguration
        { ExpectedRevision = 1, ReplicaCount = 2, RetentionSeconds = 30 }), TestContext.Current.CancellationToken);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.ServingPolicyCommand).Assembly.Location,
                "serving-policy", "configure", "--configuration", path],
                new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = f.Database.ConnectionString }, "", TimeSpan.FromSeconds(25));
            Assert.Equal(0, result.ExitCode); Assert.Contains("revision 2", result.Output);
        }
        await using var check = f.SystemDb(); Assert.Equal(2, (await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ReplicaCount);
        // The command is the operator source, attributed to the system actor, with no channel or credential.
        var audit = Assert.Single(await check.AuditEvents.Where(x => x.Action == AuditActions.ServingPolicyConfigured.Name)
            .ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal((f.SystemActor, AuditSourceKind.Operator, "serving-policy configure", (AuditChannel?)null, (AuditCredentialKind?)null, (Guid?)null),
            (audit.ActorId, audit.Source, audit.SourceName, audit.Channel, audit.CredentialKind, audit.TenantId));
    }

    // A file that names no expected revision declares the policy: the command repeats with the same revision, writes a different policy
    // as the next revision, and still refuses a file that names a stale revision.
    [Fact]
    public async Task Host_command_applies_a_declared_policy_repeatedly()
    {
        await using var f = await IdentityFixture.CreateAsync(); using var files = new EngineArtifactFixture();
        var path = Path.Combine(files.Root, "serving-policy.json");
        async Task<TestProcessResult> ApplyAsync(string json)
        {
            await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);
            return await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.ServingPolicyCommand).Assembly.Location,
                "serving-policy", "configure", "--configuration", path],
                new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = f.Database.ConnectionString }, "", TimeSpan.FromSeconds(25));
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var declared = await ApplyAsync("""{"ReplicaCount":2}""");
            Assert.Equal(0, declared.ExitCode); Assert.Contains("revision 2", declared.Output);
        }
        var changed = await ApplyAsync("""{"ReplicaCount":3,"RetentionSeconds":60}""");
        Assert.Equal(0, changed.ExitCode); Assert.Contains("revision 3", changed.Output);
        var stale = await ApplyAsync("""{"ExpectedRevision":2,"ReplicaCount":1}""");
        Assert.NotEqual(0, stale.ExitCode); Assert.Contains("Serving policy changed", stale.Output);
        await using var check = f.SystemDb();
        var policy = await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((3L, 3, 60), (policy.Revision, policy.ReplicaCount, policy.RetentionSeconds));
        Assert.Equal(2, await check.AuditEvents.CountAsync(x => x.Action == AuditActions.ServingPolicyConfigured.Name, TestContext.Current.CancellationToken));
    }

    // The operator process refuses the runtime credential before any change: the deployment privilege admits every operator command.
    [Fact]
    public async Task Runtime_credentials_cannot_run_operator_commands()
    {
        await using var f = await IdentityFixture.CreateAsync(); using var files = new EngineArtifactFixture();
        var path = Path.Combine(files.Root, "serving-policy.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new ServingPolicyConfiguration
        { ExpectedRevision = 1, ReplicaCount = 2, RetentionSeconds = 30 }), TestContext.Current.CancellationToken);
        var result = await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.ServingPolicyCommand).Assembly.Location,
            "serving-policy", "configure", "--configuration", path],
            new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = await f.Database.CreateRuntimeConnectionAsync() }, "", TimeSpan.FromSeconds(25));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("serving-policy configure requires the deployment database credential", result.Output);
        await using var check = f.SystemDb();
        Assert.Equal(1, (await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
}
