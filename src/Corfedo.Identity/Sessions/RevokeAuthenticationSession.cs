using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.Audit;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;

namespace Corfedo.Identity.Sessions;

internal sealed class RevokeAuthenticationSession(CorfedoDbContext db, AuditLog audit, TimeProvider time)
{
    public async Task RunAsync(SessionReference reference, RequestOrigin request, CancellationToken cancellationToken)
    {
        if (!SessionAdmission.Valid(reference)) throw new OperationFailure(FailureCode.Unauthenticated, "A bound session is required.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var actor = await db.Actors.FromSqlInterpolated($"SELECT * FROM identity.actors WHERE \"ActorId\" = {reference.ActorId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        var session = await db.AuthenticationSessions.SingleOrDefaultAsync(x => x.SessionId == reference.SessionId
            && x.ActorId == reference.ActorId && x.ConnectionId == reference.ConnectionId, cancellationToken);
        if (actor is null || session is null) throw new OperationFailure(FailureCode.Unauthenticated, "A bound session is required.");
        if (session.RevokedAt is not null) return;
        session.RevokedAt = time.GetUtcNow();
        session.Revision = checked(session.Revision + 1);
        audit.Append(db, AuditSource.SignIn(reference.ActorId, session.TenantId, request, session.SessionId), AuditActions.SessionRevoked
            .For(AuditRef.Session(session.SessionId), new() { Cause = SessionRevocationCause.SignedOut })
            .With(AuditReferenceRole.Owner, AuditRef.Actor(reference.ActorId)).WithTime(session.RevokedAt.Value));
        ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, session.SessionId, session.Revision);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
