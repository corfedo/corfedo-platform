using Corfedo.Data.Entities.System;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Commands;

/// <summary>Runs the real <c>network-policy</c> commands against PostgreSQL, naming the workspace by its address.</summary>
[Trait("Category", "Integration")]
public sealed class NetworkPolicyCommandTests : IAsyncLifetime
{
    private IdentityFixture _identity = null!;

    public async ValueTask InitializeAsync() => _identity = await IdentityFixture.CreateAsync();

    public async ValueTask DisposeAsync() => await _identity.DisposeAsync();

    private async Task<TestProcessResult> RunAsync(params string[] args) =>
        await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.NetworkPolicyCommand).Assembly.Location, "network-policy", .. args],
            new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = _identity.Database.ConnectionString }, "", TimeSpan.FromSeconds(60));

    [Fact]
    public async Task Status_shows_the_list_and_clear_removes_it_at_its_current_revision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = _identity.SystemDb())
        {
            db.NetworkPolicies.Add(new() { TenantId = _identity.Tenant, AllowedNetworks = [System.Net.IPNetwork.Parse("10.0.0.0/8")], Revision = 2 });
            await db.SaveChangesAsync(ct);
        }
        var status = await RunAsync("status", "--workspace", "TENANT-A");
        Assert.True(status.ExitCode == 0, status.Output);
        Assert.Equal("Workspace tenant-a can be used only from these networks:\n  10.0.0.0/8\n", status.StandardOutput.ReplaceLineEndings("\n"));
        // The fixture installation has two workspaces, so the command must name one; an unknown address names none.
        var unnamed = await RunAsync("clear");
        Assert.True(unnamed.ExitCode != 0, unnamed.Output);
        Assert.Contains("more than one workspace", unnamed.StandardError);
        var unknown = await RunAsync("clear", "--workspace", "missing");
        // A refused operation reaches the operator as its reason, without a stack trace.
        Assert.True(unknown.ExitCode == 1, unknown.Output);
        Assert.Contains("corfedo: No workspace has this address.", unknown.StandardError);
        Assert.DoesNotContain("Unhandled exception", unknown.StandardError);

        var cleared = await RunAsync("clear", "--workspace", "tenant-a");
        Assert.True(cleared.ExitCode == 0, cleared.Output);
        Assert.Equal("Workspace tenant-a can be used from any network again. The removed list:\n  10.0.0.0/8\n", cleared.StandardOutput.ReplaceLineEndings("\n"));
        await using (var check = _identity.SystemDb())
        {
            Assert.False(await check.NetworkPolicies.IgnoreQueryFilters().AnyAsync(ct));
            var audit = await check.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "tenant.network_policy.changed", ct);
            Assert.Equal(_identity.Tenant, audit.TenantId);
            Assert.True(await check.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == _identity.Tenant, ct));
        }
        Assert.Equal("Workspace tenant-a can be used from any network.\n", (await RunAsync("status", "--workspace", "tenant-a")).StandardOutput.ReplaceLineEndings("\n"));
        // Clearing an absent list changes and audits nothing.
        var again = await RunAsync("clear", "--workspace", "tenant-a");
        Assert.True(again.ExitCode == 0, again.Output);
        Assert.Equal("Workspace tenant-a has no network list. Nothing changed.\n", again.StandardOutput.ReplaceLineEndings("\n"));
        await using (var check = _identity.SystemDb())
            Assert.Single(await check.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == "tenant.network_policy.changed").ToArrayAsync(ct));
    }
}
