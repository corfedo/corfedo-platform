using System.Text;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Corfedo.Identity.SignIn;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Features.Access.SignIn;

/// <summary>
/// The connection rules shared by Settings › Sign-in and installation setup: validation, issuer egress, revisions, secrets, audit and change
/// rows. The caller owns the transaction, holds the tenant access lock and has authorized the caller; the lockout refusal applies unless the
/// caller is recovery.
/// </summary>
internal sealed class SignInConnectionChanges(CorfedoDbContext db, ICurrentActor caller, SecretStorage secrets, IssuerEgress egress, AuditLog audit,
    AuditSource source, TimeProvider time)
{
    public async Task<CreateSignInConnectionResponse> CreateAsync(string name, SignInConfigurationInput configuration, string clientSecret,
        CancellationToken cancellationToken)
    {
        egress.RequireAllowed(new Uri(configuration.Issuer));
        if (await db.SignInConnections.CountAsync(x => x.State != SignInConnectionState.Removed, cancellationToken) >= SignInAdministration.MaximumConnections)
            throw new OperationFailure(FailureCode.ResourceExhausted, $"A workspace has at most {SignInAdministration.MaximumConnections} sign-in connections.");
        var now = time.GetUtcNow();
        var connection = new SignInConnection
        {
            TenantId = caller.TenantId, ConnectionId = Guid.NewGuid(), Name = name, State = SignInConnectionState.Draft,
            CandidateRevision = 1, LastConfigurationRevision = 1, CreatedAt = now
        };
        db.SignInConnections.Add(connection);
        db.SignInConnectionRevisions.Add(SignInAdministration.Revision(connection, 1, configuration, AddSecret(clientSecret), now));
        Audit(AuditActions.SignInConnectionCreated.For(SignInAdministration.Subject(connection), new() { Template = AuditNames.Of(configuration.Template) }), now);
        SignInAdministration.Announce(db, connection);
        await db.SaveChangesAsync(cancellationToken);
        return new() { ConnectionId = connection.ConnectionId, Revision = connection.Revision, State = AccessSignInState.Draft };
    }

    public async Task<ChangeSignInConnectionResponse> ChangeAsync(ChangeSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        var connection = await SignInAdministration.EditableAsync(db, request.ConnectionId, request.ExpectedRevision, cancellationToken);
        var working = await SignInAdministration.RevisionAsync(db, connection, connection.WorkingRevision, cancellationToken);
        var candidate = await SignInAdministration.RevisionAsync(db, connection, connection.CandidateRevision, cancellationToken);
        var current = candidate ?? working ?? throw new InvalidOperationException("A sign-in connection has a working or candidate revision.");
        var renamed = connection.Name != request.Name;
        // Editing back to the working configuration discards the candidate; an unchanged configuration only renames.
        var configure = request.ClientSecret is not null || !SignInAdministration.Same(current, request.Configuration);
        var discard = !configure && candidate is not null && working is not null && SignInAdministration.Same(working, request.Configuration)
            && candidate.SecretId == working.SecretId;
        if (!renamed && !configure && !discard) return Changed(connection);
        var now = time.GetUtcNow();
        connection.Name = request.Name;
        if (configure)
        {
            egress.RequireAllowed(new Uri(request.Configuration.Issuer));
            SignInAdministration.RequireDirectoryPopulation(await SignInAdministration.LinkedDirectoryAsync(db, connection.ConnectionId, cancellationToken),
                request.Configuration.Issuer, (SignInSubjectMapping)request.Configuration.SubjectMapping);
            var secret = request.ClientSecret is { } plaintext ? AddSecret(plaintext) : current.SecretId!.Value;
            connection.LastConfigurationRevision = checked(connection.LastConfigurationRevision + 1);
            db.SignInConnectionRevisions.Add(SignInAdministration.Revision(connection, connection.LastConfigurationRevision, request.Configuration, secret, now));
            connection.CandidateRevision = connection.LastConfigurationRevision;
            if (connection.State == SignInConnectionState.Tested) connection.State = SignInConnectionState.Draft;
        }
        if (discard) connection.CandidateRevision = null;
        if (candidate is not null && (configure || discard)) db.SignInConnectionRevisions.Remove(candidate);
        connection.Revision = checked(connection.Revision + 1);
        Audit(AuditActions.SignInConnectionChanged.For(SignInAdministration.Subject(connection), new()
        {
            Change = configure ? SignInConnectionChange.Configured : discard ? SignInConnectionChange.CandidateDiscarded : SignInConnectionChange.Renamed,
            Candidate = configure ? connection.CandidateRevision : null
        }), now);
        SignInAdministration.Announce(db, connection);
        await SignInAdministration.DeleteUnreferencedSecretsAsync(db, secrets, connection.ConnectionId, [candidate?.SecretId], cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return Changed(connection);
    }

    public async Task<RotateSignInSecretResponse> RotateAsync(RotateSignInSecretRequest request, CancellationToken cancellationToken)
    {
        var connection = await SignInAdministration.EditableAsync(db, request.ConnectionId, request.ExpectedRevision, cancellationToken);
        var working = await SignInAdministration.RevisionAsync(db, connection, connection.WorkingRevision, cancellationToken);
        var candidate = await SignInAdministration.RevisionAsync(db, connection, connection.CandidateRevision, cancellationToken);
        var secret = AddSecret(request.ClientSecret);
        // The secret belongs to the provider's client: the working revision and a candidate for the same issuer and client share it.
        var rotated = new[] { working, candidate }.OfType<SignInConnectionRevision>()
            .Where(x => x == working || working is null || x.Issuer == working.Issuer && x.ClientId == working.ClientId).ToArray();
        var previous = rotated.Select(x => x.SecretId).ToArray();
        foreach (var revision in rotated) revision.SecretId = secret;
        var now = time.GetUtcNow();
        connection.Revision = checked(connection.Revision + 1);
        Audit(AuditActions.SignInConnectionSecretRotated.For(SignInAdministration.Subject(connection), new()), now);
        SignInAdministration.Announce(db, connection);
        await SignInAdministration.DeleteUnreferencedSecretsAsync(db, secrets, connection.ConnectionId, previous, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new() { ConnectionId = connection.ConnectionId, Revision = connection.Revision, State = (AccessSignInState)connection.State };
    }

    /// <summary>The candidate revision a test sign-in of the connection signs in through.</summary>
    public async Task<long> TestableRevisionAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await SignInAdministration.EditableAsync(db, connectionId, null, cancellationToken);
        return connection.CandidateRevision ?? throw new OperationFailure(FailureCode.Conflict, "The connection has no candidate to test.");
    }

    /// <summary>
    /// Records a verified test sign-in through the candidate on the connection; a tested draft becomes Tested. With a groups claim on the
    /// candidate it records the connection's live claims groups the values place the identity in and, bounded, the values no group lists.
    /// </summary>
    public async Task<RecordSignInTestResponse> RecordTestAsync(Guid connectionId, long candidateRevision, string subject, string? email, string? displayName,
        bool admitted, IReadOnlyList<string>? groupValues, AccessGroupsError? groupsError, CancellationToken cancellationToken)
    {
        var connection = await SignInAdministration.EditableAsync(db, connectionId, null, cancellationToken);
        if (connection.CandidateRevision != candidateRevision)
            throw new OperationFailure(FailureCode.Conflict, "The candidate changed during the test sign-in. Test it again.");
        var candidate = await SignInAdministration.RevisionAsync(db, connection, connection.CandidateRevision, cancellationToken)
            ?? throw new InvalidOperationException("The candidate revision is missing.");
        var actor = await db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.Issuer == candidate.Issuer && x.SubjectMapping == candidate.SubjectMapping && x.Subject == subject)
            .Select(x => (Guid?)x.ActorId).SingleOrDefaultAsync(cancellationToken);
        var administrator = actor is { } existing && await (from membership in db.Memberships
            join row in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]) on membership.ActorId equals row.ActorId
            where membership.ActorId == existing && membership.Role == MembershipRole.Administrator && membership.State == MembershipState.Active
                && row.Kind == ActorKind.User && row.State == ActorState.Active
            select membership).AnyAsync(cancellationToken);
        var now = time.GetUtcNow();
        connection.TestRevision = candidate.Revision;
        connection.TestedAt = now;
        connection.TesterActorId = caller.ActorId;
        connection.TestSubject = subject;
        connection.TestEmail = email;
        connection.TestDisplayName = displayName;
        connection.TestActorId = actor;
        connection.TestAdmitted = admitted;
        connection.TestKeepsAdministrator = administrator;
        connection.TestGroupsError = (SignInGroupsError?)groupsError;
        connection.TestGroupIds = null;
        connection.TestUnmappedGroupValues = null;
        if (candidate.GroupsClaim is not null && groupValues is not null)
        {
            var values = groupValues.ToArray();
            var mapped = await (from value in db.GroupClaimValues
                                join owner in db.Groups on value.GroupId equals owner.GroupId
                                where owner.SourceConnectionId == connection.ConnectionId && values.Contains(value.ClaimValue)
                                select new { value.GroupId, value.ClaimValue }).AsNoTracking().ToListAsync(cancellationToken);
            connection.TestGroupIds = [.. mapped.Select(x => x.GroupId).Distinct().Order()];
            connection.TestUnmappedGroupValues = [.. values.Except(mapped.Select(x => x.ClaimValue), StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Take(SignInRules.MaximumUnmappedGroupValues)];
        }
        if (connection.State == SignInConnectionState.Draft) connection.State = SignInConnectionState.Tested;
        connection.Revision = checked(connection.Revision + 1);
        Audit(AuditActions.SignInConnectionTested.For(SignInAdministration.Subject(connection), new() { Revision = candidate.Revision }), now);
        await db.SaveChangesAsync(cancellationToken);
        return new() { ConnectionId = connection.ConnectionId, Revision = connection.Revision, State = (AccessSignInState)connection.State };
    }

    public async Task<ActivateSignInConnectionResponse> ActivateAsync(Guid connectionId, long expectedRevision, bool lockout, CancellationToken cancellationToken)
    {
        var connection = await SignInAdministration.EditableAsync(db, connectionId, expectedRevision, cancellationToken);
        var now = time.GetUtcNow();
        if (connection.CandidateRevision is { } candidateRevision)
        {
            if (connection.TestRevision != candidateRevision)
                throw new OperationFailure(FailureCode.Conflict, "Test the candidate configuration before activating it.");
            var working = await SignInAdministration.RevisionAsync(db, connection, connection.WorkingRevision, cancellationToken);
            var candidate = (await SignInAdministration.RevisionAsync(db, connection, candidateRevision, cancellationToken))!;
            var migration = SignInAdministration.IsIdentityMigration(working, candidate);
            var directory = await SignInAdministration.LinkedDirectoryAsync(db, connection.ConnectionId, cancellationToken);
            SignInAdministration.RequireDirectoryPopulation(directory, candidate.Issuer, candidate.SubjectMapping);
            Guid? proven = directory is not null && migration ? await ProvenUserAsync(directory, connection, cancellationToken) : null;
            if (candidate.GroupsClaim is null)
                await SignInAdministration.RequireNoClaimsGroupsAsync(db, connection.ConnectionId, "Activating a configuration without a groups claim", cancellationToken);
            // Only the tester's verified result shows who keeps signing in through a migrated connection.
            if (lockout && migration && connection.State == SignInConnectionState.Enabled
                && await db.TenantSignInConnections.AnyAsync(x => x.ConnectionId == connection.ConnectionId, cancellationToken))
                await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId,
                    await SignInAdministration.AllowedTrustsAsync(db, connection.ConnectionId, cancellationToken),
                    connection.TestKeepsAdministrator ? connection.TestActorId : null, cancellationToken);
            await SignInAdministration.PromoteCandidateAsync(db, secrets, audit, source, connection, working, candidate, now, cancellationToken);
            if (proven is { } user) Prove(directory!, connection, user, now);
        }
        else
        {
            if (connection.State != SignInConnectionState.Disabled) throw new OperationFailure(FailureCode.Conflict, "The connection has nothing to activate.");
            connection.State = SignInConnectionState.Enabled;
            connection.Revision = checked(connection.Revision + 1);
            SignInAdministration.Announce(db, connection);
            Audit(AuditActions.SignInConnectionActivated.For(SignInAdministration.Subject(connection), new() { Reenabled = true }), now);
        }
        await db.SaveChangesAsync(cancellationToken);
        return new() { ConnectionId = connection.ConnectionId, Revision = connection.Revision, State = AccessSignInState.Enabled };
    }

    /// <summary>
    /// The directory user a client-ID change's test sign-in reached: a live user of the connection's directory whose identity key is the tested
    /// subject and that is the tester's, or staged. Providers with application-specific subjects give every person a new key under another
    /// client, so activation is refused unless the test repeats the directory's proof through the candidate.
    /// </summary>
    private async Task<Guid> ProvenUserAsync(ScimDirectory directory, SignInConnection connection, CancellationToken cancellationToken) =>
        await db.ScimDirectoryUsers.AsNoTracking().Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null
                && x.Subject == connection.TestSubject && (x.ActorId == null || x.ActorId == connection.TesterActorId))
            .Select(x => (Guid?)x.UserId).SingleOrDefaultAsync(cancellationToken)
        ?? throw new OperationFailure(FailureCode.Conflict,
            "The test sign-in did not reach your provisioned user, so provisioning would not recognize people after this change. Sign in as a provisioned person to test it.");

    /// <summary>Records the activated client ID's test as the directory's proof at the connection's new identity revision.</summary>
    private void Prove(ScimDirectory directory, SignInConnection connection, Guid user, DateTimeOffset now)
    {
        directory.ProvenAt = now;
        directory.ProvenByActorId = connection.TesterActorId;
        directory.ProvenIdentityRevision = connection.IdentityRevision;
        directory.ProvenUserId = user;
        directory.Revision = checked(directory.Revision + 1);
        var proven = AuditActions.ScimDirectoryProven.For(Scim.ScimDirectoryHandlers.Subject(directory, connection.Name),
            new() { IdentityRevision = connection.IdentityRevision }).WithTime(now);
        audit.Append(db, source, connection.TesterActorId is { } tester ? proven.With(AuditReferenceRole.Member, AuditRef.Actor(tester)) : proven);
    }

    public async Task<DisableSignInConnectionResponse> DisableAsync(Guid connectionId, long expectedRevision, bool lockout, CancellationToken cancellationToken)
    {
        var connection = await SignInAdministration.EditableAsync(db, connectionId, expectedRevision, cancellationToken);
        if (connection.State != SignInConnectionState.Enabled) throw new OperationFailure(FailureCode.Conflict, "Only an enabled connection can be disabled.");
        var allowed = await db.TenantSignInConnections.SingleOrDefaultAsync(x => x.ConnectionId == connection.ConnectionId, cancellationToken);
        if (lockout && allowed is not null)
            await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId,
                await SignInAdministration.AllowedTrustsAsync(db, connection.ConnectionId, cancellationToken),
                null, cancellationToken);
        connection.State = SignInConnectionState.Disabled;
        connection.Revision = checked(connection.Revision + 1);
        // The preferred connection is an enabled one.
        if (allowed is { Preferred: true })
        {
            allowed.Preferred = false;
            var access = await db.TenantAccessStates.SingleAsync(cancellationToken);
            access.Revision = checked(access.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
        }
        SignInAdministration.Announce(db, connection);
        Audit(AuditActions.SignInConnectionDisabled.For(SignInAdministration.Subject(connection), new()), time.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return new() { ConnectionId = connection.ConnectionId, Revision = connection.Revision, State = AccessSignInState.Disabled };
    }

    /// <summary>
    /// Removes the connection and keeps its row and name: its revisions, test result and secret are deleted and it leaves the allowed set.
    /// Sessions and client connections admitted through it end, because both require an enabled connection. A removed connection is
    /// removed again without a change.
    /// </summary>
    public async Task<RemoveSignInConnectionResponse> RemoveAsync(Guid connectionId, long expectedRevision, CancellationToken cancellationToken)
    {
        if (await db.SignInConnections.AnyAsync(x => x.ConnectionId == connectionId && x.State == SignInConnectionState.Removed, cancellationToken))
            return new() { ConnectionId = connectionId };
        var connection = await SignInAdministration.EditableAsync(db, connectionId, expectedRevision, cancellationToken);
        if (await SignInAdministration.LinkedDirectoryAsync(db, connection.ConnectionId, cancellationToken) is not null)
            throw new OperationFailure(FailureCode.Conflict, "Provisioning is set up on this connection. Detach its directory before removing the connection.");
        await SignInAdministration.RequireNoClaimsGroupsAsync(db, connection.ConnectionId, "Removing this connection", cancellationToken);
        var allowed = await db.TenantSignInConnections.SingleOrDefaultAsync(x => x.ConnectionId == connection.ConnectionId, cancellationToken);
        if (connection.State == SignInConnectionState.Enabled && allowed is not null)
            await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId,
                await SignInAdministration.AllowedTrustsAsync(db, connection.ConnectionId, cancellationToken),
                null, cancellationToken);
        var revisions = await db.SignInConnectionRevisions.Where(x => x.ConnectionId == connection.ConnectionId).ToListAsync(cancellationToken);
        var state = connection.State;
        connection.State = SignInConnectionState.Removed;
        connection.WorkingRevision = null;
        connection.CandidateRevision = null;
        connection.TestRevision = null;
        connection.TestedAt = null;
        connection.TesterActorId = null;
        connection.TestSubject = null;
        connection.TestEmail = null;
        connection.TestDisplayName = null;
        connection.TestActorId = null;
        connection.TestAdmitted = false;
        connection.TestKeepsAdministrator = false;
        connection.TestGroupIds = null;
        connection.TestUnmappedGroupValues = null;
        connection.TestGroupsError = null;
        connection.Revision = checked(connection.Revision + 1);
        db.SignInConnectionRevisions.RemoveRange(revisions);
        if (allowed is not null)
        {
            db.TenantSignInConnections.Remove(allowed);
            var access = await db.TenantAccessStates.SingleAsync(cancellationToken);
            access.Revision = checked(access.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
        }

        SignInAdministration.Announce(db, connection);
        Audit(AuditActions.SignInConnectionRemoved.For(SignInAdministration.Subject(connection), new() { State = AuditNames.Of(state) }), time.GetUtcNow());
        await SignInAdministration.DeleteUnreferencedSecretsAsync(db, secrets, connection.ConnectionId, [.. revisions.Select(x => x.SecretId)], cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new() { ConnectionId = connection.ConnectionId };
    }

    public async Task<SetAllowedSignInConnectionsResponse> SetAllowedAsync(SetAllowedSignInConnectionsRequest request, bool lockout, CancellationToken cancellationToken)
    {
        var access = await db.TenantAccessStates.SingleAsync(cancellationToken);
        if (access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before changing the allowed connections.");
        var connections = await db.SignInConnections.AsNoTracking().Where(x => x.State != SignInConnectionState.Removed)
            .ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        if (request.Allowed.Any(x => !connections.ContainsKey(x)))
            throw new OperationFailure(FailureCode.NotFound, "A named sign-in connection does not exist.");
        if (connections.Values.Any(x => x.ManagedKey is not null && !request.Allowed.Contains(x.ConnectionId)))
            throw new OperationFailure(FailureCode.PermissionDenied, "Connections managed by deployment configuration stay allowed.");
        if (request.Preferred is { } preferred && connections[preferred].State != SignInConnectionState.Enabled)
            throw new OperationFailure(FailureCode.InvalidArgument, "The preferred connection must be enabled.");
        var current = await db.TenantSignInConnections.ToListAsync(cancellationToken);
        if (current.Select(x => x.ConnectionId).Order().SequenceEqual(request.Allowed.Order())
            && current.SingleOrDefault(x => x.Preferred)?.ConnectionId == request.Preferred)
            return new() { AccessRevision = access.Revision };
        access.Revision = checked(access.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
        // Clear the preferred mark first; at most one connection is preferred at any time.
        foreach (var link in current.Where(x => x.Preferred)) link.Preferred = false;
        db.TenantSignInConnections.RemoveRange(current.Where(x => !request.Allowed.Contains(x.ConnectionId)));
        await db.SaveChangesAsync(cancellationToken);
        foreach (var id in request.Allowed.Where(x => current.All(link => link.ConnectionId != x)))
            db.TenantSignInConnections.Add(new() { TenantId = caller.TenantId, ConnectionId = id });
        await db.SaveChangesAsync(cancellationToken);
        if (request.Preferred is { } chosen)
            (await db.TenantSignInConnections.SingleAsync(x => x.ConnectionId == chosen, cancellationToken)).Preferred = true;
        if (lockout)
            await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId,
                await SignInAdministration.AllowedTrustsAsync(db, null, cancellationToken), null, cancellationToken);
        Audit(AuditActions.AllowedSignInChanged.For(AuditRef.Tenant(caller.TenantId), new() { Allowed = request.Allowed.Count, Preferred = request.Preferred }),
            time.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return new() { AccessRevision = access.Revision };
    }

    private void Audit(AuditEntry entry, DateTimeOffset now) => audit.Append(db, source, entry.WithTime(now));

    private Guid AddSecret(string plaintext)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            return secrets.AddSignIn(caller.TenantId, bytes);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static ChangeSignInConnectionResponse Changed(SignInConnection connection) =>
        new() { ConnectionId = connection.ConnectionId, Revision = connection.Revision, State = (AccessSignInState)connection.State };
}
