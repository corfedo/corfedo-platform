using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Integration")]
public sealed class SessionRevocationWriteValidationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Tenant_can_revoke_an_unrevoked_session_of_its_own_tenant()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using (var db = fixture.TenantDb())
        {
            var session = await SessionAsync(db, fixture.Session);
            session.RevokedAt = DateTimeOffset.UtcNow;
            session.Revision++;
            await db.SaveChangesAsync(Ct);
        }
        await using var observer = fixture.SystemDb();
        Assert.NotNull((await observer.AuthenticationSessions.SingleAsync(x => x.SessionId == fixture.Session, Ct)).RevokedAt);
    }

    [Theory]
    [InlineData("other-tenant")]
    [InlineData("other-field")]
    [InlineData("already-revoked")]
    [InlineData("unrevoke")]
    [InlineData("delete")]
    public async Task Tenant_cannot_otherwise_change_sessions(string change)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var foreign = Guid.NewGuid();
        await using (var system = fixture.SystemDb())
        {
            system.AuthenticationSessions.Add(new() { SessionId = foreign, ActorId = fixture.Actor, ConnectionId = fixture.OtherTenantConnection, TenantId = fixture.OtherTenant,
                ActorSecurityRevision = 1, IdentityRevision = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
            if (change is "already-revoked" or "unrevoke")
                (await system.AuthenticationSessions.SingleAsync(x => x.SessionId == fixture.Session, Ct)).RevokedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await system.SaveChangesAsync(Ct);
        }
        await using var db = fixture.TenantDb();
        var session = await SessionAsync(db, change == "other-tenant" ? foreign : fixture.Session);
        switch (change)
        {
            case "other-tenant" or "already-revoked": session.RevokedAt = DateTimeOffset.UtcNow; break;
            case "other-field": session.RevokedAt = DateTimeOffset.UtcNow; session.ExpiresAt = DateTimeOffset.UtcNow.AddDays(30); break;
            case "unrevoke": session.RevokedAt = null; break;
            case "delete": db.Remove(session); break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
    }

    [Theory]
    [InlineData("own", true)]
    [InlineData("other-tenant", false)]
    [InlineData("recorded", false)]
    [InlineData("other-field", false)]
    public async Task Tenant_records_a_credential_revision_only_on_its_own_session_without_one(string change, bool accepted)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var foreign = Guid.NewGuid();
        await using (var system = fixture.SystemDb())
        {
            system.AuthenticationSessions.Add(new() { SessionId = foreign, ActorId = fixture.Actor, ConnectionId = fixture.OtherTenantConnection, TenantId = fixture.OtherTenant,
                ActorSecurityRevision = 1, IdentityRevision = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
            if (change != "recorded") (await system.AuthenticationSessions.SingleAsync(x => x.SessionId == fixture.Session, Ct)).CredentialRevision = null;
            await system.SaveChangesAsync(Ct);
        }
        await using var db = fixture.TenantDb();
        var session = await SessionAsync(db, change == "other-tenant" ? foreign : fixture.Session);
        session.CredentialRevision = 2;
        session.Revision++;
        if (change == "other-field") session.ExpiresAt = DateTimeOffset.UtcNow.AddDays(30);
        if (accepted) await db.SaveChangesAsync(Ct);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
    }

    private static Task<AuthenticationSession> SessionAsync(CorfedoDbContext db, Guid session) =>
        db.AuthenticationSessions.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).SingleAsync(x => x.SessionId == session, Ct);
}
