using System.Security.Cryptography;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ApiKeys;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.Tests.ApiKeys;

[Trait("Category", "Integration")]
public sealed class ApiKeyQuotaTests
{
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Active_key_limit_is_per_actor_and_expired_or_revoked_keys_free_capacity()
    {
        await using var world = await OAuthWorld.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await CreateAsync(world, world.Identity.Actor, now.AddDays(-2), now.AddDays(-1), 2);
        var first = await CreateAsync(world, world.Identity.Actor, now, now.AddDays(1), 2);
        await CreateAsync(world, world.Identity.Actor, now, now.AddDays(1), 2);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => CreateAsync(world, world.Identity.Actor, now, now.AddDays(1), 2))).Code);
        await using (var db = world.Identity.SystemDb())
        {
            db.Memberships.Add(new() { TenantId = world.Identity.Tenant, ActorId = world.Identity.OtherActor });
            await db.SaveChangesAsync(Ct);
        }
        await CreateAsync(world, world.Identity.OtherActor, now, now.AddDays(1), 2);
        Assert.True(await world.RevokeConnectionAsync(first.ClientConnectionId));
        await CreateAsync(world, world.Identity.Actor, now, now.AddDays(1), 2);
    }

    [Fact]
    public async Task Concurrent_creators_cannot_both_take_the_final_slot()
    {
        await using var world = await OAuthWorld.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateAsync(world, world.Identity.Actor, now, now.AddDays(1), 1, reached, release);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var second = CreateAsync(world, world.Identity.Actor, now, now.AddDays(1), 1);
        try
        {
            await world.WaitForBlockedTransactionAsync();
            Assert.False(second.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await first;
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => second)).Code);
        await using var verify = world.Identity.SystemDb();
        Assert.Single(await verify.ClientConnectionsInScope().ToArrayAsync(Ct));
    }

    private Task<ApiKeyCreated> CreateAsync(OAuthWorld world, Guid actor, DateTimeOffset now, DateTimeOffset expires,
        int maximum, TaskCompletionSource? reached = null, TaskCompletionSource? release = null) => world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = curve.ExportParameters(false).Q;
        var key = new ApiKeyPublicKey { Kty = "EC", Crv = "P-256", X = Base64UrlEncoder.Encode(point.X!), Y = Base64UrlEncoder.Encode(point.Y!) };
        var created = await ApiKeyProvisioning.CreateAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
            services.GetRequiredService<IOpenIddictAuthorizationManager>(), new() { MaximumActiveKeysPerActor = maximum },
            OAuthWorld.Hosting, services.GetRequiredService<AuditLog>(), AuditSource.Invocation(world.Identity.Authority), world.Identity.Tenant, actor,
            "Automation", [ClientScopes.RepositoriesCodeRead],
            ResourceKindSelection.All, key, expires, null, now, Ct);
        await db.SaveChangesAsync(Ct);
        reached?.SetResult();
        if (release is not null) await release.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await transaction.CommitAsync(Ct);
        return created;
    });
}
