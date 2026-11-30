using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Contracts.Authorization;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Features.Access.SignIn;

/// <summary>
/// Shared rules of workspace sign-in administration. Changes hold the tenant access lock, so they are ordered with membership changes and
/// with each other; each announces the connection's configuration in its transaction.
/// </summary>
internal static class SignInAdministration
{
    public const int MaximumConnections = SetAllowedSignInConnectionsRequest.MaximumConnections;

    /// <summary>Begins a sign-in change: the transaction, the tenant access lock, the declared check and the administrator requirement.</summary>
    public static async Task<IDbContextTransaction> BeginAsync(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
        CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            _ = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken)
                ?? throw new OperationFailure(FailureCode.NotFound, "The workspace is not available.");
            await authorization.RequireDeclaredAsync(cancellationToken);
            await RequireAdministratorAsync(db, caller, cancellationToken);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public static async Task RequireAdministratorAsync(CorfedoDbContext db, ICurrentActor caller, CancellationToken cancellationToken)
    {
        if (!await db.Memberships.AnyAsync(x => x.ActorId == caller.ActorId && x.Role == MembershipRole.Administrator
                && x.State == MembershipState.Active, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "Only an administrator can change sign-in connections.");
    }

    /// <summary>A workspace-managed connection at the expected revision; a removed connection does not exist.</summary>
    public static async Task<SignInConnection> EditableAsync(CorfedoDbContext db, Guid connectionId, long? expectedRevision, CancellationToken cancellationToken)
    {
        var connection = await db.SignInConnections.SingleOrDefaultAsync(x => x.ConnectionId == connectionId && x.State != SignInConnectionState.Removed,
                cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The sign-in connection does not exist.");
        if (connection.ManagedKey is not null)
            throw new OperationFailure(FailureCode.PermissionDenied, "This connection is managed by deployment configuration.");
        if (expectedRevision is { } expected && connection.Revision != expected)
            throw new OperationFailure(FailureCode.RevisionChanged, "The sign-in connection changed. Reload before editing it.");
        return connection;
    }

    public static Task<SignInConnectionRevision?> RevisionAsync(CorfedoDbContext db, SignInConnection connection, long? revision,
        CancellationToken cancellationToken) => revision is { } number
        ? db.SignInConnectionRevisions.SingleOrDefaultAsync(x => x.ConnectionId == connection.ConnectionId && x.Revision == number, cancellationToken)
        : Task.FromResult<SignInConnectionRevision?>(null);

    /// <summary>Whether the candidate changes who an identity is: its issuer, client ID or subject mapping.</summary>
    public static bool IsIdentityMigration(SignInConnectionRevision? working, SignInConnectionRevision candidate) =>
        working is not null && (working.Issuer != candidate.Issuer || working.ClientId != candidate.ClientId || working.SubjectMapping != candidate.SubjectMapping);

    /// <summary>The issuer and subject mapping of every enabled connection in the allowed set, optionally without one connection.</summary>
    public static async Task<List<SignInTrust>> AllowedTrustsAsync(CorfedoDbContext db, Guid? except, CancellationToken cancellationToken) =>
        await (from allowed in db.TenantSignInConnections
               join connection in db.SignInConnections on allowed.ConnectionId equals connection.ConnectionId
               join working in db.SignInConnectionRevisions on new { connection.ConnectionId, Revision = connection.WorkingRevision!.Value }
                   equals new { working.ConnectionId, working.Revision }
               where connection.State == SignInConnectionState.Enabled && connection.ConnectionId != except
               select new SignInTrust { Issuer = working.Issuer, Mapping = working.SubjectMapping }).Distinct().ToListAsync(cancellationToken);

    /// <summary>
    /// Refuses a change after which no human administrator with effective access in the workspace could sign in: none has an identity an
    /// authentication proved under the issuer and subject mapping of an enabled connection of the allowed set, and the verified administrator
    /// of a migration test is not one either. Membership changes are saved before the check, so effective access is evaluated with them
    /// applied; connection changes pass the trusts that remain after them.
    /// </summary>
    public static async Task RequireAdministratorSignInAsync(CorfedoDbContext db, Guid tenantId, IReadOnlyCollection<SignInTrust> trusts,
        Guid? verifiedAdministrator, CancellationToken cancellationToken)
    {
        var administrators = from access in ProductAccessQueries.Members(db, tenantId)
                             join membership in db.Memberships on new { access.TenantId, access.ActorId } equals new { membership.TenantId, membership.ActorId }
                             join actor in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]) on membership.ActorId equals actor.ActorId
                             where membership.Role == MembershipRole.Administrator && actor.Kind == ActorKind.User
                             select membership.ActorId;
        if (verifiedAdministrator is { } verified && await administrators.AnyAsync(x => x == verified, cancellationToken)) return;
        var identities = db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).Where(x => x.VerifiedAt != null);
        foreach (var trust in trusts)
            if (await identities.AnyAsync(x => x.Issuer == trust.Issuer && x.SubjectMapping == trust.Mapping && administrators.Contains(x.ActorId), cancellationToken))
                return;
        throw new OperationFailure(FailureCode.Conflict, "After this change no active administrator could sign in to the workspace.");
    }

    /// <summary>
    /// Refuses a change that leaves the connection's live claims groups without a source of members: removing the connection, or a working
    /// revision without a groups claim. The refusal names the groups. Connection IDs are unique across tenants, so it also serves deployment
    /// scopes.
    /// </summary>
    public static async Task RequireNoClaimsGroupsAsync(CorfedoDbContext db, Guid connectionId, string change, CancellationToken cancellationToken)
    {
        var names = await db.InScope(db.Groups).Where(x => x.SourceKind == GroupSourceKind.SignInClaims && x.SourceConnectionId == connectionId)
            .OrderBy(x => x.Name).Select(x => x.Name).Take(11).ToListAsync(cancellationToken);
        if (names.Count == 0) return;
        var listed = string.Join(", ", names.Take(10)) + (names.Count > 10 ? " and more" : "");
        throw new OperationFailure(FailureCode.Conflict,
            $"{change} would leave groups without members from sign-in: {listed}. Make them manual or move them to another connection first.");
    }

    /// <summary>The connection's live SCIM directory, which provisions the people of its issuer and identity key; null without one.</summary>
    public static Task<ScimDirectory?> LinkedDirectoryAsync(CorfedoDbContext db, Guid connectionId, CancellationToken cancellationToken) =>
        db.ScimDirectories.SingleOrDefaultAsync(x => x.ConnectionId == connectionId && x.State != ScimDirectoryState.Detached, cancellationToken);

    /// <summary>
    /// Refuses a configuration whose issuer or identity key differs from the population of the connection's live directory: it would change who
    /// the directory's users are. The administrator detaches the directory, migrates the connection and creates a new directory.
    /// </summary>
    public static void RequireDirectoryPopulation(ScimDirectory? directory, string issuer, SignInSubjectMapping mapping)
    {
        if (directory is not null && (directory.Issuer != issuer || directory.SubjectMapping != mapping))
            throw new OperationFailure(FailureCode.Conflict,
                "Provisioning keeps this connection's issuer and identity key. Detach its directory before changing them.");
    }

    /// <summary>Deletes sign-in secrets that no remaining revision of the connection references.</summary>
    public static async Task DeleteUnreferencedSecretsAsync(CorfedoDbContext db, Runtime.Security.SecretStorage secrets, Guid connectionId,
        IEnumerable<Guid?> candidates, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        foreach (var secret in candidates.OfType<Guid>().Distinct())
            if (!await db.SignInConnectionRevisions.AnyAsync(x => x.ConnectionId == connectionId && x.SecretId == secret, cancellationToken))
                await secrets.DeleteSignInAsync(secret, cancellationToken);
    }

    /// <summary>
    /// Makes the tested candidate the working revision of an enabled connection. An identity migration advances the identity revision, which
    /// sessions and interactive client connections record, so it ends them.
    /// </summary>
    public static async Task PromoteCandidateAsync(CorfedoDbContext db, Runtime.Security.SecretStorage secrets, AuditLog audit, AuditSource source,
        SignInConnection connection, SignInConnectionRevision? working, SignInConnectionRevision candidate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var migration = IsIdentityMigration(working, candidate);
        connection.WorkingRevision = candidate.Revision;
        connection.CandidateRevision = null;
        if (migration) connection.IdentityRevision = checked(connection.IdentityRevision + 1);
        if (working is not null) db.SignInConnectionRevisions.Remove(working);
        connection.State = SignInConnectionState.Enabled;
        connection.Revision = checked(connection.Revision + 1);
        Announce(db, connection);
        audit.Append(db, source, AuditActions.SignInConnectionActivated.For(Subject(connection),
            new() { Revision = candidate.Revision, IdentityMigration = migration }).WithTime(now));
        await DeleteUnreferencedSecretsAsync(db, secrets, connection.ConnectionId, [working?.SecretId], cancellationToken);
    }

    public static void Announce(CorfedoDbContext db, SignInConnection connection) =>
        ChangeFeed.Record(db, ChangeKind.ConnectionConfiguration, connection.TenantId, connection.ConnectionId, connection.Revision);

    public static AuditRef Subject(SignInConnection connection) => AuditRef.SignInConnection(connection.ConnectionId, connection.Name);

    public static SignInConnectionRevision Revision(SignInConnection connection, long revision, SignInConfigurationInput input, Guid secret,
        DateTimeOffset now) => new()
    {
        TenantId = connection.TenantId, ConnectionId = connection.ConnectionId, Revision = revision, Issuer = input.Issuer, ClientId = input.ClientId,
        SecretId = secret, Scopes = input.Scopes.ToArray(), Template = (SignInTemplate)input.Template, SubjectMapping = (SignInSubjectMapping)input.SubjectMapping,
        EmailClaim = input.EmailClaim, DisplayNameClaim = input.DisplayNameClaim, CreatedAt = now,
        GroupsClaim = input.GroupsClaim, GroupsClaimAbsent = (SignInGroupsAbsence?)input.GroupsClaimAbsent,
        AdmissionConditions = input.Conditions.Select(x => new SignInAdmissionCondition { Claim = x.Claim, Kind = (SignInConditionKind)x.Kind, Value = x.Value }).ToList()
    };

    /// <summary>Whether a stored revision has exactly this configuration.</summary>
    public static bool Same(SignInConnectionRevision revision, SignInConfigurationInput input) =>
        revision.Issuer == input.Issuer && revision.ClientId == input.ClientId && revision.Scopes.SequenceEqual(input.Scopes)
        && revision.Template == (SignInTemplate)input.Template && revision.SubjectMapping == (SignInSubjectMapping)input.SubjectMapping
        && revision.EmailClaim == input.EmailClaim && revision.DisplayNameClaim == input.DisplayNameClaim
        && revision.GroupsClaim == input.GroupsClaim && revision.GroupsClaimAbsent == (SignInGroupsAbsence?)input.GroupsClaimAbsent
        && revision.AdmissionConditions.Count == input.Conditions.Count
        && revision.AdmissionConditions.Zip(input.Conditions).All(x => x.First.Claim == x.Second.Claim && x.First.Kind == (SignInConditionKind)x.Second.Kind
            && x.First.Value == x.Second.Value);

    public static async Task<SignInConnectionSummary> SummaryAsync(CorfedoDbContext db, SignInConnection connection, CancellationToken cancellationToken)
    {
        var shown = (await db.SignInConnectionRevisions.AsNoTracking().SingleAsync(x => x.ConnectionId == connection.ConnectionId
            && x.Revision == (connection.WorkingRevision ?? connection.CandidateRevision), cancellationToken));
        var allowed = await db.TenantSignInConnections.AsNoTracking().SingleOrDefaultAsync(x => x.ConnectionId == connection.ConnectionId, cancellationToken);
        var readsGroups = await db.SignInConnectionRevisions.AnyAsync(x => x.ConnectionId == connection.ConnectionId && x.GroupsClaim != null
            && (x.Revision == connection.WorkingRevision || x.Revision == connection.CandidateRevision), cancellationToken);
        return new()
        {
            ConnectionId = connection.ConnectionId, Name = connection.Name, State = (AccessSignInState)connection.State, Managed = connection.ManagedKey is not null,
            Allowed = allowed is not null, Preferred = allowed is { Preferred: true }, Template = (AccessSignInTemplate)shown.Template, Issuer = shown.Issuer,
            HasCandidate = connection.CandidateRevision is not null, Revision = connection.Revision,
            ReadsGroups = readsGroups
        };
    }

    public static SignInConfiguration Configuration(SignInConnectionRevision revision) => new()
    {
        Revision = revision.Revision,
        Settings = new()
        {
            Issuer = revision.Issuer, ClientId = revision.ClientId, Scopes = Array.AsReadOnly(revision.Scopes.ToArray()),
            Template = (AccessSignInTemplate)revision.Template, SubjectMapping = (AccessSubjectMapping)revision.SubjectMapping,
            EmailClaim = revision.EmailClaim, DisplayNameClaim = revision.DisplayNameClaim,
            GroupsClaim = revision.GroupsClaim, GroupsClaimAbsent = (AccessGroupsAbsence?)revision.GroupsClaimAbsent,
            Conditions = revision.AdmissionConditions.Select(x => new SignInCondition { Claim = x.Claim, Kind = (AccessConditionKind)x.Kind, Value = x.Value }).ToArray()
        }
    };
}

internal sealed record SignInTrust
{
    public required string Issuer { get; init; }
    public required SignInSubjectMapping Mapping { get; init; }
}
