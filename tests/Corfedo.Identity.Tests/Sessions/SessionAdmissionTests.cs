using System.Security.Cryptography;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.Sessions;

[Trait("Category", "Integration")]
public sealed class SessionAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A session is admitted only on the workspace it was created for, while current, through an enabled connection of that workspace's
    // allowed set at the session's identity revision; the browser context is available exactly when the session is admitted.
    [Fact]
    public async Task Sessions_are_admitted_only_on_their_workspace_through_an_admitted_connection()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var states = new[] { "current", "revoked", "expired", "actor-revision", "actor-disabled", "service-account" };
        var policies = new (string Name, bool Own, bool Other, SignInConnectionState State, long IdentityRevision)[]
        {
            ("unlinked", false, false, SignInConnectionState.Enabled, 1), ("allowed", true, false, SignInConnectionState.Enabled, 1),
            ("other only", false, true, SignInConnectionState.Enabled, 1), ("both allowed", true, true, SignInConnectionState.Enabled, 1),
            ("disabled", true, false, SignInConnectionState.Disabled, 1), ("migrated", true, false, SignInConnectionState.Enabled, 2),
            ("removed", false, false, SignInConnectionState.Removed, 1)
        };
        var tenants = policies.Select(_ => Guid.NewGuid()).ToArray();
        var connections = policies.Select(_ => Guid.NewGuid()).ToArray();
        var references = new Dictionary<(string State, int Tenant), SessionReference>();
        await using (var db = f.SystemDb())
        {
            (await db.Installations.SingleAsync(Ct)).SingleTenant = false;
            using var encryption = new SecretEncryption("fixture", new Dictionary<string, byte[]> { ["fixture"] = RandomNumberGenerator.GetBytes(32) });
            var secrets = new SecretStorage(db, encryption);
            for (var i = 0; i < tenants.Length; i++)
            {
                db.Tenants.Add(new() { TenantId = tenants[i], Name = policies[i].Name, Slug = "policy-" + i });
                var own = SignInConnectionSeed.Add(db, secrets, tenants[i], connections[i], IdentityFixture.Issuer, "web", allowed: policies[i].Own, state: policies[i].State);
                own.IdentityRevision = policies[i].IdentityRevision;
                // A removed connection keeps its row without revisions.
                if (own.State == SignInConnectionState.Removed)
                {
                    own.WorkingRevision = null;
                    db.SignInConnectionRevisions.Remove(db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == own.ConnectionId));
                }
                SignInConnectionSeed.Add(db, secrets, tenants[i], Guid.NewGuid(), "https://other.example.test", "web", allowed: policies[i].Other);
            }
            var now = DateTimeOffset.UtcNow;
            foreach (var state in states)
            {
                var actor = new Actor { ActorId = Guid.NewGuid(), Kind = state == "service-account" ? ActorKind.ServiceAccount : ActorKind.User,
                    State = state == "actor-disabled" ? ActorState.Disabled : ActorState.Active, SecurityRevision = state == "actor-revision" ? 2 : 1 };
                db.Add(actor);
                db.Memberships.AddRange(tenants.Select(x => new TenantMembership { TenantId = x, ActorId = actor.ActorId }));
                for (var i = 0; i < tenants.Length; i++)
                {
                    var session = new AuthenticationSession { SessionId = Guid.NewGuid(), ActorId = actor.ActorId, TenantId = tenants[i],
                        ConnectionId = connections[i], IdentityRevision = 1, ActorSecurityRevision = 1, CredentialRevision = 1, CreatedAt = now.AddHours(-1),
                        ExpiresAt = state == "expired" ? now.AddMinutes(-1) : now.AddHours(1), RevokedAt = state == "revoked" ? now.AddMinutes(-1) : null };
                    db.Add(session);
                    references[(state, i)] = new() { SessionId = session.SessionId, ActorId = actor.ActorId, ConnectionId = session.ConnectionId };
                }
            }
            await db.SaveChangesAsync(Ct);
        }
        await using var host = await AuthenticationTestHost.StartAsync(f.Database);
        var admitted = new List<string>();
        foreach (var ((state, own), reference) in references)
            for (var i = 0; i < tenants.Length; i++)
            {
                var admission = await host.Sessions.RequireTenantSessionAsync(reference, tenants[i], null, Ct);
                var context = await host.Sessions.GetBrowserContextAsync(reference, tenants[i], Ct);
                Assert.True((admission is null) == (context is null), $"{state}, {policies[own].Name} on {policies[i].Name}");
                if (admission is null) continue;
                Assert.Equal(own, i);
                admitted.Add($"{state}, {policies[i].Name}");
            }
        // A current session enters its own workspace while that workspace allows its enabled connection at the session's identity revision.
        Assert.Equal(["current, allowed", "current, both allowed"], admitted.Order());
    }
}
