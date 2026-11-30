using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim;

/// <summary>
/// Directory administration on a sign-in connection: reading its live directory, creating one, its credentials, the proof of its identity
/// mapping and leaving Draft. Every write holds the tenant access lock and requires an active administrator, like sign-in changes.
/// </summary>
public sealed class ScimDirectoryHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit, AuditSource source,
    TimeProvider time)
    : IOperationHandler<GetScimDirectoryRequest, GetScimDirectoryResponse>,
        IOperationHandler<CreateScimDirectoryRequest, CreateScimDirectoryResponse>,
        IOperationHandler<CreateScimCredentialRequest, CreateScimCredentialResponse>,
        IOperationHandler<RevokeScimCredentialRequest, RevokeScimCredentialResponse>,
        IOperationHandler<StartScimProofRequest, StartScimProofResponse>,
        IOperationHandler<RecordScimProofRequest, RecordScimProofResponse>
{
    public async ValueTask<GetScimDirectoryResponse> Handle(GetScimDirectoryRequest request, CancellationToken cancellationToken)
    {
        await authorization.RequireDeclaredAsync(cancellationToken);
        var directory = await db.ScimDirectories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == request.ConnectionId && x.State != ScimDirectoryState.Detached, cancellationToken);
        return new() { Directory = directory is null ? null : await SummaryAsync(directory, cancellationToken) };
    }

    public async ValueTask<CreateScimDirectoryResponse> Handle(CreateScimDirectoryRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var connection = await db.SignInConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == request.ConnectionId && x.State != SignInConnectionState.Removed, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The sign-in connection does not exist.");
        var working = await SignInAdministration.RevisionAsync(db, connection, connection.WorkingRevision, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Conflict, "Activate the sign-in connection before adding provisioning.");
        if (ScimPresets.Refusal(working.Template, working.SubjectMapping, working.Issuer) is { } refusal)
            throw new OperationFailure(FailureCode.InvalidArgument, refusal);
        if (await db.ScimDirectories.AnyAsync(x => x.State != ScimDirectoryState.Detached && (x.ConnectionId == connection.ConnectionId
                || x.Issuer == working.Issuer && x.SubjectMapping == working.SubjectMapping), cancellationToken))
            throw new OperationFailure(FailureCode.Conflict, "A directory already provisions the people of this connection's issuer and identity mapping.");
        var now = time.GetUtcNow();
        var directory = new ScimDirectory
        {
            TenantId = caller.TenantId, DirectoryId = Guid.NewGuid(), ConnectionId = connection.ConnectionId, Preset = working.Template,
            State = ScimDirectoryState.Draft, Issuer = working.Issuer, SubjectMapping = working.SubjectMapping, CreatedAt = now, CreatedByActorId = caller.ActorId
        };
        db.ScimDirectories.Add(directory);
        Announce(db, directory);
        audit.Append(db, source, AuditActions.ScimDirectoryCreated.For(Subject(directory, connection.Name), new() { Preset = AuditNames.Of(working.Template) })
            .With(AuditReferenceRole.Connection, AuditRef.SignInConnection(connection.ConnectionId, connection.Name)).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, Revision = directory.Revision, State = (AccessScimState)directory.State };
    }

    public async ValueTask<CreateScimCredentialResponse> Handle(CreateScimCredentialRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var (directory, name) = await LiveAsync(request.DirectoryId, cancellationToken);
        var now = time.GetUtcNow();
        var working = await db.ScimDirectoryCredentials.Where(x => x.DirectoryId == directory.DirectoryId && x.RevokedAt == null
            && (x.ExpiresAt == null || x.ExpiresAt > now)).ToListAsync(cancellationToken);
        DateTimeOffset? expires = null;
        if (working.Count > 0)
        {
            if (request.PreviousExpiresIn is not { } overlap)
                throw new OperationFailure(FailureCode.Conflict, "The directory has a working credential. Rotate it with an expiry for the current one.");
            if (working.Count > 1)
                throw new OperationFailure(FailureCode.Conflict, "Two credentials are working. Revoke one before rotating again.");
            expires = now + overlap;
            foreach (var previous in working) previous.ExpiresAt = previous.ExpiresAt is { } earlier && earlier < expires ? earlier : expires;
        }
        var (token, hash) = ScimCredentials.Generate();
        var credential = new ScimDirectoryCredential
        {
            TenantId = directory.TenantId, DirectoryId = directory.DirectoryId, CredentialId = Guid.NewGuid(), Hash = hash, CreatedAt = now, CreatedByActorId = caller.ActorId
        };
        db.ScimDirectoryCredentials.Add(credential);
        Touch(directory);
        Announce(db, directory);
        audit.Append(db, source, AuditActions.ScimCredentialCreated.For(Subject(directory, name),
            new() { Credential = credential.CredentialId, PreviousExpiresAt = expires }).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { CredentialId = credential.CredentialId, Token = token };
    }

    public async ValueTask<RevokeScimCredentialResponse> Handle(RevokeScimCredentialRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var (directory, name) = await LiveAsync(request.DirectoryId, cancellationToken);
        var credential = await db.ScimDirectoryCredentials.SingleOrDefaultAsync(x => x.DirectoryId == directory.DirectoryId
                && x.CredentialId == request.CredentialId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The credential does not exist.");
        if (credential.RevokedAt is null)
        {
            var now = time.GetUtcNow();
            credential.RevokedAt = now;
            Touch(directory);
            Announce(db, directory);
            audit.Append(db, source, AuditActions.ScimCredentialRevoked.For(Subject(directory, name), new() { Credential = credential.CredentialId }).WithTime(now));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, Revision = directory.Revision, State = (AccessScimState)directory.State };
    }

    public async ValueTask<StartScimProofResponse> Handle(StartScimProofRequest request, CancellationToken cancellationToken)
    {
        await authorization.RequireDeclaredAsync(cancellationToken);
        await SignInAdministration.RequireAdministratorAsync(db, caller, cancellationToken);
        var (directory, _) = await LiveAsync(request.DirectoryId, cancellationToken);
        var connection = await db.SignInConnections.AsNoTracking().SingleAsync(x => x.ConnectionId == directory.ConnectionId, cancellationToken);
        if (connection is not { State: SignInConnectionState.Enabled, WorkingRevision: { } working })
            throw new OperationFailure(FailureCode.Conflict, "The proof signs in through the connection, which is not enabled.");
        return new() { ConnectionId = connection.ConnectionId, WorkingRevision = working };
    }

    public async ValueTask<RecordScimProofResponse> Handle(RecordScimProofRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var (directory, name) = await LiveAsync(request.DirectoryId, cancellationToken);
        var connection = await db.SignInConnections.AsNoTracking().SingleAsync(x => x.ConnectionId == directory.ConnectionId, cancellationToken);
        if (connection.ConnectionId != request.ConnectionId || connection.WorkingRevision != request.Revision)
            throw new OperationFailure(FailureCode.Conflict, "The connection changed during the proof sign-in. Sign in again.");
        // Every attempt is recorded, so the last one tells why a proof did not hold; only a match proves the mapping.
        var user = await db.ScimDirectoryUsers.AsNoTracking().Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null && x.Subject == request.Subject)
            .Select(x => (Guid?)x.UserId).SingleOrDefaultAsync(cancellationToken);
        var now = time.GetUtcNow();
        directory.ProofAttemptAt = now;
        directory.ProofAttemptByActorId = caller.ActorId;
        directory.ProofAttemptSubject = request.Subject;
        directory.ProofAttemptMatched = user is not null;
        if (user is not null)
        {
            directory.ProvenAt = now;
            directory.ProvenByActorId = caller.ActorId;
            directory.ProvenIdentityRevision = connection.IdentityRevision;
            directory.ProvenUserId = user;
            audit.Append(db, source, AuditActions.ScimDirectoryProven.For(Subject(directory, name), new() { IdentityRevision = connection.IdentityRevision })
                .With(AuditReferenceRole.Member, AuditRef.Actor(caller.ActorId)).WithTime(now));
        }
        Touch(directory);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, Revision = directory.Revision, State = (AccessScimState)directory.State, Matched = user is not null };
    }

    /// <summary>The live directory with the name of its connection, which labels it.</summary>
    private async Task<(ScimDirectory Directory, string Name)> LiveAsync(Guid directoryId, CancellationToken cancellationToken)
    {
        var found = await (from directory in db.ScimDirectories
                           join connection in db.SignInConnections on directory.ConnectionId equals connection.ConnectionId
                           where directory.DirectoryId == directoryId && directory.State != ScimDirectoryState.Detached
                           select new { directory, connection.Name }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provisioning directory does not exist.");
        return (found.directory, found.Name);
    }

    private async Task<ScimDirectorySummary> SummaryAsync(ScimDirectory directory, CancellationToken cancellationToken)
    {
        var users = db.ScimDirectoryUsers.AsNoTracking().Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null);
        var counts = await users.GroupBy(_ => 1).Select(x => new
        {
            Users = x.Count(), Staged = x.Count(user => user.ActorId == null), Inactive = x.Count(user => !user.Active)
        }).SingleOrDefaultAsync(cancellationToken);
        var managed = db.Memberships.AsNoTracking().Where(x => x.SourceDirectoryId == directory.DirectoryId);
        var unprovisioned = await ScimCoverage.Unprovisioned(db, directory).CountAsync(cancellationToken);
        var administrators = db.Memberships.AsNoTracking().Where(x => x.Role == MembershipRole.Administrator && x.State == MembershipState.Active);
        var identityRevision = await db.SignInConnections.Where(x => x.ConnectionId == directory.ConnectionId).Select(x => x.IdentityRevision)
            .SingleAsync(cancellationToken);
        var credentials = await db.ScimDirectoryCredentials.AsNoTracking().Where(x => x.DirectoryId == directory.DirectoryId)
            .OrderByDescending(x => x.CreatedAt).ToListAsync(cancellationToken);
        var problems = await db.ScimRequestProblems.AsNoTracking().Where(x => x.DirectoryId == directory.DirectoryId).OrderByDescending(x => x.LastAt)
            .ThenByDescending(x => x.ProblemId).Take(ProvisioningRules.KeptProblems).ToListAsync(cancellationToken);
        var handovers = await (from handover in db.ScimGroupHandovers.AsNoTracking()
                               join named in db.Groups on handover.GroupId equals named.GroupId
                               where handover.DirectoryId == directory.DirectoryId
                               orderby handover.CreatedAt, handover.GroupId
                               select new { handover, named.Name }).ToListAsync(cancellationToken);
        return new()
        {
            DirectoryId = directory.DirectoryId, ConnectionId = directory.ConnectionId, Preset = (AccessSignInTemplate)directory.Preset,
            State = (AccessScimState)directory.State, Revision = directory.Revision, CreatedAt = directory.CreatedAt, ProvenAt = directory.ProvenAt,
            ProvenByActorId = directory.ProvenByActorId, ProofCurrent = directory.ProvenIdentityRevision == identityRevision,
            LastProof = directory is { ProofAttemptAt: { } at, ProofAttemptByActorId: { } by, ProofAttemptSubject: { } subject, ProofAttemptMatched: { } matched }
                ? new() { At = at, ByActorId = by, Subject = subject, Matched = matched } : null,
            Credentials = credentials.Where(x => x.RevokedAt is null).Concat(credentials.Where(x => x.RevokedAt is not null).Take(5)).Select(x => new ScimCredentialSummary
            {
                CredentialId = x.CredentialId, CreatedAt = x.CreatedAt, ExpiresAt = x.ExpiresAt, RevokedAt = x.RevokedAt, LastUsedAt = x.LastUsedAt
            }).ToArray(),
            Users = counts?.Users ?? 0, StagedUsers = counts?.Staged ?? 0, InactiveUsers = counts?.Inactive ?? 0,
            ManagedMembers = await managed.CountAsync(cancellationToken), UnprovisionedMembers = unprovisioned,
            LastRequestAt = credentials.Max(x => x.LastUsedAt),
            Problems = problems.Select(x => new ScimRequestProblemSummary
            {
                Cause = (AccessScimProblemCause)x.Cause, ResourceKind = (AccessScimResourceKind)x.ResourceKind, ResourceId = x.ResourceId, SubjectName = x.SubjectName,
                Count = x.Count, FirstAt = x.FirstAt, LastAt = x.LastAt, Method = x.Method, Path = x.Path, Status = x.Status, ScimType = x.ScimType, Detail = x.Detail
            }).ToArray(),
            Handovers = handovers.Select(x => Groups.ScimGroupHandoverHandlers.Summary(x.handover, x.Name)).ToArray(),
            ManagesEveryAdministrator = await administrators.AnyAsync(cancellationToken)
                && !await administrators.AnyAsync(x => x.SourceDirectoryId == null, cancellationToken)
        };
    }

    private static void Touch(ScimDirectory directory) => directory.Revision = checked(directory.Revision + 1);

    /// <summary>
    /// Announces a change to what the SCIM endpoint checks in memory: the directory's state or its working credentials. Proof attempts change
    /// neither and are not announced.
    /// </summary>
    internal static void Announce(CorfedoDbContext db, ScimDirectory directory) =>
        ChangeFeed.Record(db, ChangeKind.ScimDirectory, directory.TenantId, directory.DirectoryId, directory.Revision);

    internal static AuditRef Subject(ScimDirectory directory, string connectionName) => AuditRef.ScimDirectory(directory.DirectoryId, connectionName);
}
