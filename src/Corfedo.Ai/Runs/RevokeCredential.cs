using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Records that a credential is revoked at a revision and requests cancellation of its unfinished runs at or below the greatest revoked
/// revision, as <c>ai.runs.cancel</c> does, one run per transaction. The fence only rises, so a repeated or older revocation lowers nothing; a
/// repeat selects the runs again, so a cancellation interrupted before it finished completes. Returns the number of runs selected.
/// </summary>
[Operation("ai.runs.revoke_credential", PlatformRole.AiApi)]
public sealed record RevokeCredential : ITenantSystemOperation<int>
{
    public required Guid TenantId { get; init; }
    public required Guid CredentialReference { get; init; }
    public required long Revision { get; init; }

    public void Validate()
    {
        if (TenantId == Guid.Empty || CredentialReference == Guid.Empty || Revision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A revocation names its tenant, credential and revision.");
    }
}

public sealed class RevokeCredentialHandler(CorfedoDbContext db, AuditLog audit, AgentRunWork work, TimeProvider time) : IOperationHandler<RevokeCredential, int>
{
    public const string Source = "ai.credential-revocation";

    public async ValueTask<int> Handle(RevokeCredential request, CancellationToken cancellationToken)
    {
        Guid[] runs;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await CredentialFence.LockAsync(db, request.TenantId, request.CredentialReference, exclusive: true, cancellationToken);
            var fence = (await db.Database.SqlQuery<long>($"""
                INSERT INTO ai.revoked_credentials ("TenantId", "CredentialReference", "Revision", "RevokedAt")
                VALUES ({request.TenantId}, {request.CredentialReference}, {request.Revision}, {time.GetUtcNow()})
                ON CONFLICT ("TenantId", "CredentialReference") DO UPDATE
                    SET "Revision" = GREATEST(ai.revoked_credentials."Revision", excluded."Revision"),
                        "RevokedAt" = CASE WHEN excluded."Revision" > ai.revoked_credentials."Revision" THEN excluded."RevokedAt" ELSE ai.revoked_credentials."RevokedAt" END
                RETURNING "Revision" AS "Value"
                """).ToListAsync(cancellationToken)).Single();
            runs = await db.AgentRuns.AsNoTracking()
                .Where(x => x.CredentialReference == request.CredentialReference && x.CredentialRevision <= fence && x.Outcome == null)
                .Select(x => x.Id).ToArrayAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        var source = AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), Source, request.TenantId);
        foreach (var run in runs)
        {
            await using var transaction = await RunTransitions.BeginAsync(db, CancelAgentRunHandler.TransactionTimeout, cancellationToken);
            await CancelAgentRunHandler.RequestAsync(db, work, audit, source, request.TenantId, run, null, time.GetUtcNow(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
        return runs.Length;
    }
}

/// <summary>
/// Orders run starts through a credential against its revocation. A start takes the credential's lock shared and is refused at or below the
/// fence; the revocation takes it exclusively while it raises the fence and selects the runs to cancel. So a start either commits before the
/// selection, which then cancels its run, or sees the raised fence.
/// </summary>
internal static class CredentialFence
{
    public static Task LockAsync(CorfedoDbContext db, Guid tenant, Guid credential, bool exclusive, CancellationToken cancellationToken)
    {
        var key = "ai-credential:" + tenant.ToString("N") + ":" + credential.ToString("N");
        return exclusive
            ? db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken)
            : db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({key}, 0))", cancellationToken);
    }

    /// <summary>Refuses a run start in the caller's transaction whose credential revision is at or below the credential's fence.</summary>
    public static async Task RequireCurrentAsync(CorfedoDbContext db, Guid tenant, Guid credential, long revision, CancellationToken cancellationToken)
    {
        await LockAsync(db, tenant, credential, exclusive: false, cancellationToken);
        if (await db.RevokedCredentials.AsNoTracking().AnyAsync(x => x.CredentialReference == credential && x.Revision >= revision, cancellationToken))
            throw new OperationFailure(FailureCode.Unauthenticated, "The credential was revoked.");
    }
}
