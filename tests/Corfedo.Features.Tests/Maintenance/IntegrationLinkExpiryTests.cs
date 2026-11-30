using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Maintenance;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Maintenance;

[Trait("Category", "Integration")]
public sealed class IntegrationLinkExpiryTests
{
    [Fact]
    public async Task Requests_with_their_attempts_and_pending_installs_expired_before_the_cutoff_are_deleted_across_tenants_in_batches()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var installation = await IntegrationTestData.InstallAsync(f);
        var other = await IntegrationTestData.InstallAsync(f, tenant: f.OtherTenant);
        await using var db = f.SystemDb();
        var cutoff = await NowAsync(db, ct) - TimeSpan.FromDays(7);
        db.IntegrationLinkRequests.AddRange(Request(installation, "at-cutoff", cutoff), Request(installation, "after-cutoff", cutoff.AddSeconds(1)),
            Request(installation, "old-unused", cutoff.AddTicks(-10)), Request(installation, "old-used", cutoff.AddDays(-1), used: true),
            Request(other, "old-other-tenant", cutoff.AddDays(-30)));
        await db.SaveChangesAsync(ct);
        db.IntegrationLinkAttempts.AddRange(Attempt(f, db, "old-unused"), Attempt(f, db, "after-cutoff"));
        db.TeamsLinkPrompts.AddRange(Prompt(db, "old-unused"), Prompt(db, "after-cutoff"));
        var teams = await IntegrationTestData.TeamsInstallAsync(f);
        Guid[] bindings = [Guid.NewGuid(), Guid.NewGuid()];
        db.IntegrationPendingInstalls.AddRange(Pending(f, installation.AppId, cutoff.AddDays(-1)), Pending(f, installation.AppId, cutoff),
            Pending(f, teams.AppId, cutoff.AddDays(-1), bindings[0]), Pending(f, teams.AppId, cutoff, bindings[1]));
        await db.SaveChangesAsync(ct);
        db.TeamsPendingBindings.AddRange(bindings.Select(id => new TeamsPendingBinding { PendingId = id, TenantId = f.Tenant, TenantName = "Contoso" }));
        await db.SaveChangesAsync(ct);

        await IntegrationLinkExpiryExecutor.DeleteExpiredBeforeAsync(db, cutoff, batchSize: 1, ct);

        db.ChangeTracker.Clear();
        Assert.Equal(["after-cutoff", "at-cutoff"], (await db.IntegrationLinkRequests.IgnoreQueryFilters().Select(x => x.ExternalUserId).ToListAsync(ct)).Order());
        // A request's attempts go with it.
        Assert.Equal(["after-cutoff"], await db.IntegrationLinkAttempts.IgnoreQueryFilters()
            .Join(db.IntegrationLinkRequests.IgnoreQueryFilters(), x => x.RequestId, x => x.RequestId, (_, request) => request.ExternalUserId).ToListAsync(ct));
        Assert.Equal([cutoff, cutoff], await db.IntegrationPendingInstalls.IgnoreQueryFilters().Select(x => x.ExpiresAt).ToListAsync(ct));
        // Teams' records of a request and of a pending install go with them.
        Assert.Equal(["after-cutoff"], await db.TeamsLinkPrompts.IgnoreQueryFilters()
            .Join(db.IntegrationLinkRequests.IgnoreQueryFilters(), x => x.RequestId, x => x.RequestId, (_, request) => request.ExternalUserId).ToListAsync(ct));
        Assert.Equal([bindings[1]], await db.TeamsPendingBindings.IgnoreQueryFilters().Select(x => x.PendingId).ToListAsync(ct));
    }

    [Fact]
    public async Task The_job_keeps_requests_and_pending_installs_for_seven_days_after_they_expired_by_database_time()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var installation = await IntegrationTestData.InstallAsync(f);
        await using var db = f.SystemDb();
        var now = await NowAsync(db, ct);
        db.IntegrationLinkRequests.AddRange(Request(installation, "recent", now.AddDays(-6)), Request(installation, "expired", now.AddDays(-8)));
        db.IntegrationPendingInstalls.AddRange(Pending(f, installation.AppId, now.AddDays(-6)), Pending(f, installation.AppId, now.AddDays(-8)));
        await db.SaveChangesAsync(ct);

        var executor = new IntegrationLinkExpiryExecutor(db, new() { BatchSize = 1 });
        await using var jobs = await TestJobs.StartAsync(f.Database.ConnectionString);
        await using var job = await jobs.HoldAsync(cancellationToken: ct);
        var result = (await executor.RunAsync(new(), job.Run, ct)).Result!;

        Assert.Equal(JobResultKind.Completed, result.Kind);
        db.ChangeTracker.Clear();
        Assert.Equal(["recent"], await db.IntegrationLinkRequests.IgnoreQueryFilters().Select(x => x.ExternalUserId).ToListAsync(ct));
        Assert.Single(await db.IntegrationPendingInstalls.IgnoreQueryFilters().Where(x => x.ExpiresAt > now.AddDays(-7)).ToListAsync(ct));
        Assert.Equal(1, await db.IntegrationPendingInstalls.IgnoreQueryFilters().CountAsync(ct));
    }

    private static Task<DateTimeOffset> NowAsync(CorfedoDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    private static IntegrationLinkRequest Request(IntegrationInstallation installation, string user, DateTimeOffset expires, bool used = false) => new()
    {
        RequestId = Guid.NewGuid(), TenantId = installation.TenantId, InstallationId = installation.InstallationId, ExternalUserId = user,
        ExternalDisplayName = user, PromptChannelId = "D0" + user.Length, PromptMessageId = "1.0", CreatedAt = expires - IntegrationLinkRequest.Lifetime,
        ExpiresAt = expires, UsedAt = used ? expires.AddMinutes(-1) : null
    };

    private static IntegrationLinkAttempt Attempt(IdentityFixture f, CorfedoDbContext db, string user)
    {
        var request = db.IntegrationLinkRequests.Local.Single(x => x.ExternalUserId == user);
        return new()
        {
            AttemptId = Guid.NewGuid(), TenantId = request.TenantId, RequestId = request.RequestId, SessionId = Guid.NewGuid(), ActorId = f.Actor,
            CodeVerifier = new string('v', 43), CreatedAt = request.CreatedAt, ExpiresAt = request.ExpiresAt
        };
    }

    private static TeamsLinkPrompt Prompt(CorfedoDbContext db, string user)
    {
        var request = db.IntegrationLinkRequests.Local.Single(x => x.ExternalUserId == user);
        return new() { RequestId = request.RequestId, TenantId = request.TenantId, UserId = "29:" + user, ServiceUrl = "https://smba.example/teams/" };
    }

    private static IntegrationPendingInstall Pending(IdentityFixture f, Guid app, DateTimeOffset expires, Guid? id = null) => new()
    {
        PendingId = id ?? Guid.NewGuid(), TenantId = f.Tenant, ActorId = f.Actor, SessionId = Guid.NewGuid(), AppId = app,
        CreatedAt = expires - IntegrationPendingInstall.Lifetime, ExpiresAt = expires
    };
}
