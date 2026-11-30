using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.Setup;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Setup.Recovery;

/// <summary>
/// The two ways a recovery session ends: appointing the identity of its verification sign-in as an administrator of the workspace, or ending
/// without an appointment. Appointment restores that identity's membership in this workspace only and never re-enables a disabled account; the
/// appointee must have access afterwards, so a provisioning directory that keeps them out is set to Syncing or detached first.
/// </summary>
public sealed class RecoveryHandlers(CorfedoDbContext db, ICurrentActor caller, ISetupAuthority authority, AuditLog audit,
    AuditSource source, TimeProvider time)
    : IOperationHandler<AppointAdministratorRequest, AppointAdministratorResponse>,
        IOperationHandler<EndRecoveryRequest, EndRecoveryResponse>
{
    public async ValueTask<AppointAdministratorResponse> Handle(AppointAdministratorRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await Setup.SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Recovery, exclusive: true, cancellationToken);
        var access = scope.RequireWorkspace();
        var session = scope.Session;
        if (session is not { TestKind: SetupTestKind.Verification, TestRevision: { } verified } || session.TestConnectionId != request.ConnectionId)
            throw new OperationFailure(FailureCode.Conflict, "Verify a sign-in through this connection before appointing an administrator.");
        var working = await (from connection in db.SignInConnections
                             join allowed in db.TenantSignInConnections on connection.ConnectionId equals allowed.ConnectionId
                             join revision in db.SignInConnectionRevisions
                                 on new { connection.ConnectionId, Revision = connection.WorkingRevision!.Value } equals new { revision.ConnectionId, revision.Revision }
                             where connection.ConnectionId == request.ConnectionId && connection.State == SignInConnectionState.Enabled && revision.Revision == verified
                             select revision).AsNoTracking().SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.Conflict, "The connection changed after the verification sign-in. Verify again.");
        var now = time.GetUtcNow();
        var actor = await Setup.SetupIdentities.ResolveAsync(db, audit, source, working, session, now, cancellationToken);
        var appointment = await Setup.SetupIdentities.AppointAsync(db, access, actor, cancellationToken);
        End(db, session, now);
        audit.Append(db, source, AuditActions.RecoveryAppointed.For(AuditRef.Actor(actor), new() { Appointment = (RecoveryAppointment)appointment }).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        // Appointment lifts the local suspension and removal only: a directory that withholds the appointee's access keeps them out.
        if (!await ProductAccessQueries.Members(db, access.TenantId, actor).AnyAsync(cancellationToken))
            throw new OperationFailure(FailureCode.Conflict,
                await ProductAccessQueries.DirectoryStandingAsync(db, access.TenantId, actor, cancellationToken) switch
                {
                    DirectoryStanding.Deactivated => "A provisioning directory deactivated or deleted this person. Detach the directory before appointing them.",
                    DirectoryStanding.NotProvisioned => "A provisioning directory requires this person and has not provisioned them. "
                        + "Let the directory sync without requiring provisioning, or detach it, before appointing them.",
                    _ => "This person would still have no access to the workspace after the appointment."
                });
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { ActorId = actor, Appointment = appointment };
    }

    public async ValueTask<EndRecoveryResponse> Handle(EndRecoveryRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await Setup.SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Recovery, exclusive: true, cancellationToken);
        var now = time.GetUtcNow();
        End(scope.Db, scope.Session, now);
        audit.Append(scope.Db, source, AuditActions.RecoveryEnded.For(AuditRef.RecoverySession(scope.Session.SessionId)).WithTime(now));
        await scope.Db.SaveChangesAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { EndedAt = now };
    }

    private static void End(CorfedoDbContext db, SetupSession session, DateTimeOffset now)
    {
        session.EndedAt = now;
        session.Revision = checked(session.Revision + 1);
    }
}
