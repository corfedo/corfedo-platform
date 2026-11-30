using Corfedo.Data.Entities.Integrations;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Integrations;

[Trait("Category", "Integration")]
public sealed class IntegrationPersistenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Installations and a provider's app record reference the shared app row, whichever provider the app is.
    [Fact]
    public async Task An_installation_and_a_provider_app_reference_only_an_existing_app()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var installation = await IntegrationTestData.InstallAsync(f);

        await using (var db = f.SystemDb())
        {
            db.IntegrationInstallations.Add(new()
            {
                InstallationId = Guid.NewGuid(), TenantId = f.Tenant, Provider = IntegrationProvider.Slack, AppId = Guid.NewGuid(), ExternalWorkspaceId = "T0OTHER",
                BotUserId = "U0BOT", State = IntegrationInstallationState.Active, InstalledByActorId = f.Actor, InstalledAt = DateTimeOffset.UtcNow
            });
            await ForeignKeyViolationAsync(db);
        }
        await using (var db = f.SystemDb())
        {
            db.SlackApps.Add(new SlackApp { AppId = Guid.NewGuid(), TenantId = f.Tenant, Ingress = SlackAppIngress.Http });
            await ForeignKeyViolationAsync(db);
        }
        await using (var db = f.SystemDb())
        {
            Assert.True(await db.AcrossTenants(db.IntegrationApps).AnyAsync(x => x.AppId == installation.AppId && x.Provider == IntegrationProvider.Slack, Ct));
            Assert.True(await db.AcrossTenants(db.SlackApps).AnyAsync(x => x.AppId == installation.AppId, Ct));
        }
    }

    private static async Task ForeignKeyViolationAsync(Data.Context.CorfedoDbContext db)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }
}
