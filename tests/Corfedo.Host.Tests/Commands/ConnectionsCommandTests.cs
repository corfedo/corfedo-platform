using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Commands;

/// <summary>Runs the real <c>connections apply</c> command against PostgreSQL with a configuration file, a client secret file and a key directory.</summary>
[Trait("Category", "Integration")]
public sealed class ConnectionsCommandTests : IAsyncLifetime
{
    private IdentityFixture _identity = null!;
    private string _directory = null!;
    private string _keys = null!;
    private string _configuration = null!;

    public async ValueTask InitializeAsync()
    {
        _identity = await IdentityFixture.CreateAsync();
        _directory = Path.Combine(Path.GetTempPath(), "corfedo-connections-command-" + Guid.NewGuid().ToString("N"));
        _keys = Path.Combine(_directory, "keys");
        Directory.CreateDirectory(_keys);
        await File.WriteAllTextAsync(Path.Combine(_keys, "active-key"), "managed");
        await File.WriteAllBytesAsync(Path.Combine(_keys, "managed.key"), RandomNumberGenerator.GetBytes(32));
        await File.WriteAllTextAsync(Path.Combine(_directory, "corp.secret"), "managed-secret");
        _configuration = Path.Combine(_directory, "connections.json");
        await File.WriteAllTextAsync(_configuration, JsonSerializer.Serialize(new
        {
            Connections = new[]
            {
                new { Key = "corp", Name = "Corporate", Issuer = "https://corp.example.test", ClientId = "corfedo", ClientSecretFile = "corp.secret", Preferred = true }
            }
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await _identity.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private async Task<TestProcessResult> ApplyAsync() =>
        await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.ConnectionsCommand).Assembly.Location, "connections", "apply", "--configuration", _configuration],
            new Dictionary<string, string>
            {
                ["CORFEDO_ConnectionStrings__Migration"] = _identity.Database.ConnectionString, ["CORFEDO_Secrets__KeyDirectory"] = _keys
            }, "", TimeSpan.FromSeconds(60));

    [Fact]
    public async Task Applies_to_the_single_workspace_once_and_refuses_a_multi_tenant_installation()
    {
        var ct = TestContext.Current.CancellationToken;
        var refused = await ApplyAsync();
        Assert.True(refused.ExitCode != 0, refused.Output);
        Assert.Contains("only in a single-tenant installation", refused.StandardError);
        await using (var db = _identity.SystemDb())
        {
            Assert.False(await db.SignInConnections.IgnoreQueryFilters().AnyAsync(x => x.ManagedKey != null, ct));
            (await db.Installations.SingleAsync(ct)).SingleTenant = true;
            await db.SaveChangesAsync(ct);
        }

        var created = await ApplyAsync();
        Assert.True(created.ExitCode == 0, created.Output);
        Assert.Contains("1 created, 0 changed, 0 disabled, 0 unchanged", created.StandardOutput);
        var again = await ApplyAsync();
        Assert.True(again.ExitCode == 0, again.Output);
        Assert.Contains("0 created, 0 changed, 0 disabled, 1 unchanged", again.StandardOutput);

        await using var check = _identity.SystemDb();
        var connection = await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ManagedKey == "corp", ct);
        Assert.Equal((_identity.Tenant, SignInConnectionState.Enabled), (connection.TenantId, connection.State));
        Assert.True((await check.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == connection.ConnectionId, ct)).Preferred);
        var entries = await check.AuditEvents.IgnoreQueryFilters()
            .Where(x => x.Action == "sign_in.connection.created" || x.Action == "tenant.sign_in.allowed_changed").ToListAsync(ct);
        Assert.Equal(["sign_in.connection.created", "tenant.sign_in.allowed_changed"], entries.Select(x => x.Action).Order());
        Assert.All(entries, entry =>
        {
            Assert.Equal((_identity.Tenant, AuditSourceKind.Operator, "connections apply"), (entry.TenantId, entry.Source, entry.SourceName));
        });
        var actor = entries[0].ActorId;
        Assert.Equal(ActorKind.System, (await check.Actors.SingleAsync(x => x.ActorId == actor, ct)).Kind);
    }
}
