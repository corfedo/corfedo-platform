using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.SignIn;
using Corfedo.Identity.Setup;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Access.Setup;

/// <summary>
/// The setup session's view, the installation's one setup workspace and setup completion. Completion makes the session's tested identity the
/// workspace's first administrator and ends setup authority in one transaction.
/// </summary>
public sealed class SetupWorkspaceHandlers(CorfedoDbContext db, ICurrentActor caller, ISetupAuthority authority,
    SecretEncryption encryption, HostingOptions hosting, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<GetSetupStatusRequest, GetSetupStatusResponse>,
        IOperationHandler<CreateSetupWorkspaceRequest, CreateSetupWorkspaceResponse>,
        IOperationHandler<CompleteSetupRequest, CompleteSetupResponse>
{
    public async ValueTask<GetSetupStatusResponse> Handle(GetSetupStatusRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, null, exclusive: false, cancellationToken);
        var session = scope.Session;
        var workspace = await WorkspaceAsync(db, cancellationToken);
        var connections = new List<SetupConnection>();
        SetupTest? test = null;
        if (workspace is not null)
        {
            foreach (var connection in await db.SignInConnections.AsNoTracking().Where(x => x.State != SignInConnectionState.Removed)
                .OrderBy(x => x.Name).ThenBy(x => x.ConnectionId).ToListAsync(cancellationToken))
            {
                var working = await SignInAdministration.RevisionAsync(db, connection, connection.WorkingRevision, cancellationToken);
                var candidate = await SignInAdministration.RevisionAsync(db, connection, connection.CandidateRevision, cancellationToken);
                connections.Add(new()
                {
                    Connection = await SignInAdministration.SummaryAsync(db, connection, cancellationToken),
                    Working = working is null ? null : SignInAdministration.Configuration(working),
                    Candidate = candidate is null ? null : SignInAdministration.Configuration(candidate)
                });
            }
            if (session is { TestKind: { } kind, TestConnectionId: { } tested, TestRevision: { } revision, TestSubject: { } subject, TestAdmitted: { } admitted,
                TestedAt: { } at })
            {
                var row = await db.SignInConnectionRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.ConnectionId == tested && x.Revision == revision, cancellationToken);
                test = new()
                {
                    Verification = kind == SetupTestKind.Verification, ConnectionId = tested, Revision = revision, Subject = subject, Email = session.TestEmail,
                    DisplayName = session.TestDisplayName, Admitted = admitted, TestedAt = at,
                    ActorDisabled = row is not null && await SetupIdentities.DisabledAsync(db, row, subject, cancellationToken)
                };
            }
        }

        var directories = workspace is null ? [] : await db.ScimDirectories.AsNoTracking().Where(x => x.State != ScimDirectoryState.Detached)
            .OrderBy(x => x.CreatedAt).Select(x => new SetupDirectory
                { DirectoryId = x.DirectoryId, ConnectionId = x.ConnectionId, State = (AccessScimState)x.State, Revision = x.Revision }).ToListAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new()
        {
            Purpose = (AccessSetupPurpose)session.Purpose, ExpiresAt = session.ExpiresAt, Workspace = workspace, Connections = connections,
            AccessRevision = scope.Access?.Revision ?? 0, Test = test, Directories = directories
        };
    }

    public async ValueTask<CreateSetupWorkspaceResponse> Handle(CreateSetupWorkspaceRequest request, CancellationToken cancellationToken)
    {
        if (hosting.IsReserved(request.Slug)) throw new OperationFailure(FailureCode.InvalidArgument, "The address is reserved.");
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Setup, exclusive: true, cancellationToken);
        var installation = scope.Authorization.Installation;
        if (installation.DefaultTenantId is not null)
            throw new OperationFailure(FailureCode.Conflict, "The setup workspace already exists, and setup continues in it.");
        var now = time.GetUtcNow();
        db.Tenants.Add(new() { TenantId = caller.TenantId, Name = request.Name, Slug = request.Slug, State = TenantState.Active });
        await TenantSlugAliases.RecordAsync(db, caller.TenantId, request.Slug, now, cancellationToken);
        db.TenantAccessStates.Add(new() { TenantId = caller.TenantId });
        installation.SingleTenant = hosting.Mode == HostingMode.SingleTenant;
        installation.DefaultTenantId = caller.TenantId;
        installation.ConfigurationRevision = checked(installation.ConfigurationRevision + 1);
        audit.Append(db, source, AuditActions.WorkspaceCreated.For(AuditRef.Tenant(caller.TenantId, request.Slug)).WithTime(now));
        ChangeFeed.Record(db, ChangeKind.TenantHost, caller.TenantId, null, 1);
        ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, 1);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new OperationFailure(FailureCode.AlreadyExists, "The address is already in use.");
        }
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { Workspace = new() { TenantId = caller.TenantId, Name = request.Name, Slug = request.Slug } };
    }

    public async ValueTask<CompleteSetupResponse> Handle(CompleteSetupRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Setup, exclusive: true, cancellationToken);
        var access = scope.RequireWorkspace();
        var session = scope.Session;
        if (session is not { TestKind: SetupTestKind.Candidate, TestRevision: { } tested } || session.TestConnectionId != request.ConnectionId)
            throw new OperationFailure(FailureCode.Conflict, "Run the test sign-in of this connection before confirming the administrator.");
        if (session.TestAdmitted != true)
            throw new OperationFailure(FailureCode.Conflict, "The tested identity does not satisfy the connection's admission conditions.");
        var connection = await SignInAdministration.EditableAsync(db, request.ConnectionId, null, cancellationToken);
        if (connection.CandidateRevision != tested)
            throw new OperationFailure(FailureCode.Conflict, "The connection changed after the test sign-in. Test it again.");
        var candidate = (await SignInAdministration.RevisionAsync(db, connection, tested, cancellationToken))!;
        var working = await SignInAdministration.RevisionAsync(db, connection, connection.WorkingRevision, cancellationToken);
        var now = time.GetUtcNow();
        var actor = await SetupIdentities.ResolveAsync(db, audit, source, candidate, session, now, cancellationToken);
        await SetupIdentities.AppointAsync(db, access, actor, cancellationToken);
        await SignInAdministration.PromoteCandidateAsync(db, scope.Secrets(encryption), audit, source, connection, working, candidate, now, cancellationToken);
        // The completed connection is the workspace's preferred sign-in.
        var links = await db.TenantSignInConnections.ToListAsync(cancellationToken);
        foreach (var other in links.Where(x => x.Preferred && x.ConnectionId != connection.ConnectionId)) other.Preferred = false;
        await db.SaveChangesAsync(cancellationToken);
        if (links.SingleOrDefault(x => x.ConnectionId == connection.ConnectionId) is { } link) link.Preferred = true;
        else db.TenantSignInConnections.Add(new() { TenantId = caller.TenantId, ConnectionId = connection.ConnectionId, Preferred = true });
        access.Revision = checked(access.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
        audit.Append(db, source, AuditActions.AllowedSignInChanged.For(AuditRef.Tenant(caller.TenantId), new() { Allowed = 1, Preferred = connection.ConnectionId })
            .WithTime(now));
        scope.Authorization.Installation.SetupCompletedAt = now;
        session.EndedAt = now;
        session.Revision = checked(session.Revision + 1);
        audit.Append(db, source, AuditActions.SetupCompleted.For(AuditRef.Actor(actor)).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { Workspace = (await WorkspaceAsync(db, cancellationToken))!, ActorId = actor };
    }

    private Task<SetupWorkspace?> WorkspaceAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().Select(x => new SetupWorkspace { TenantId = x.TenantId, Name = x.Name, Slug = x.Slug }).SingleOrDefaultAsync(cancellationToken);
}
