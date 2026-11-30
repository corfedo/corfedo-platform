using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Setup;

/// <summary>
/// Reads the invoking setup session by the invocation's credential reference. A setup session continues in the installation's stored setup
/// workspace once one exists, and in its reserved workspace before.
/// </summary>
internal sealed class SetupSessionAuthority(InvocationContext invocation, OperationAccess operation, TimeProvider time) : ISetupAuthority
{
    public async Task<SetupAuthorization> RequireAsync(CorfedoDbContext db, SetupPurpose? purpose, bool exclusive, CancellationToken cancellationToken)
    {
        var authority = invocation.Authority;
        if (authority.Provenance.CredentialReference is not { } sessionId) throw Denied();
        var installation = await (exclusive
                ? db.Installations.FromSqlRaw("SELECT * FROM system.installation WHERE \"InstallationId\" = 1 FOR UPDATE")
                : db.Installations.Where(x => x.InstallationId == 1))
            .SingleOrDefaultAsync(cancellationToken) ?? throw Denied();
        var actors = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.Kind == ActorKind.System && x.State == ActorState.Active).Select(x => x.ActorId).Take(2).ToListAsync(cancellationToken);
        if (actors is not [var system] || system != authority.ActorId) throw Denied();
        var now = time.GetUtcNow();
        var session = await db.SetupSessions.SingleOrDefaultAsync(x => x.SessionId == sessionId, cancellationToken);
        if (session is null || session.EndedAt is not null || session.ExpiresAt <= now || purpose is { } required && session.Purpose != required)
            throw Denied();
        var workspace = session.Purpose == SetupPurpose.Setup ? installation.DefaultTenantId ?? session.WorkspaceId : session.WorkspaceId;
        if (workspace != authority.TenantId || (installation.SetupCompletedAt is not null) != (session.Purpose == SetupPurpose.Recovery)) throw Denied();
        operation.RecordActor();
        return new() { Session = session, Installation = installation, SystemActorId = system };
    }

    private static OperationFailure Denied() => new(FailureCode.Unauthenticated, "The setup session is no longer valid.");
}
