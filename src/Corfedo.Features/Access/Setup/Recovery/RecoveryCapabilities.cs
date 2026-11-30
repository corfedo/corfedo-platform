using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Setup.Recovery;

/// <summary>
/// Issues a single-use recovery capability for the bound workspace, which must still be at <see cref="Slug"/>, of a set-up installation
/// (<c>recovery issue</c>). The database lets only the deployment credential write capabilities; serving roles may only read them and mark them
/// consumed. The token is returned once and only its hash is stored.
/// </summary>
[Operation("access.recovery.issue", PlatformRole.Operator)]
public sealed record IssueRecovery : ITenantSystemOperation<IssuedRecovery>
{
    public required Guid TenantId { get; init; }
    public required string Slug { get; init; }
}

public sealed class IssueRecoveryHandler(CorfedoDbContext db, AuditLog audit, TimeProvider time) : IOperationHandler<IssueRecovery, IssuedRecovery>
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public async ValueTask<IssuedRecovery> Handle(IssueRecovery request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequireSetUpAsync(db, cancellationToken);
        // Read through the bound workspace's filter: a workspace renamed since the lookup is no longer at this address.
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(x => x.Slug == request.Slug, cancellationToken) ?? throw Missing();
        var auditor = await audit.SystemActorAsync(db, cancellationToken);
        var token = RandomNumberGenerator.GetBytes(32);
        var now = time.GetUtcNow();
        var capability = new RecoveryCapability
        {
            CapabilityId = Guid.NewGuid(), TenantId = tenant.TenantId, TokenHash = SHA256.HashData(token), CreatedAt = now, ExpiresAt = now + Lifetime
        };
        db.RecoveryCapabilities.Add(capability);
        audit.Append(db, AuditSource.Operator(auditor, "recovery issue", tenant.TenantId),
            AuditActions.RecoveryIssued.For(AuditRef.RecoveryCapability(capability.CapabilityId)).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Slug = tenant.Slug, Token = $"{capability.CapabilityId:N}.{Base64Url(token)}", ExpiresAt = capability.ExpiresAt };
    }

    // Until setup completes, the setup secret is the way in; recovery would leave setup open beside it.
    private static async Task RequireSetUpAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        if (await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { SetupCompletedAt: not null })
            throw new OperationFailure(FailureCode.Conflict, "Setup of this installation is not complete. Finish it with the setup secret.");
    }

    private static OperationFailure Missing() => new(FailureCode.NotFound, "No workspace has this address.");

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record IssuedRecovery
{
    public required string Slug { get; init; }
    /// <summary>The capability ID and the token, the only copy of the token.</summary>
    public required string Token { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}
