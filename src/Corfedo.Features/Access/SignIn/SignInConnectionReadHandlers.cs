using System.Data;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.SignIn;

/// <summary>The workspace's sign-in connections, without removed ones. Client secrets are never read.</summary>
public sealed class SignInConnectionReadHandlers(CorfedoDbContext db, TimeProvider time)
    : IOperationHandler<ListSignInConnectionsRequest, ListSignInConnectionsResponse>,
        IOperationHandler<GetSignInConnectionRequest, GetSignInConnectionResponse>
{
    public async ValueTask<ListSignInConnectionsResponse> Handle(ListSignInConnectionsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var revision = await db.TenantAccessStates.AsNoTracking().Select(x => x.Revision).SingleAsync(cancellationToken);
        var connections = await db.SignInConnections.AsNoTracking().Where(x => x.State != SignInConnectionState.Removed)
            .OrderBy(x => x.Name).ThenBy(x => x.ConnectionId).ToListAsync(cancellationToken);
        var summaries = new List<SignInConnectionSummary>();
        foreach (var connection in connections) summaries.Add(await SignInAdministration.SummaryAsync(db, connection, cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return new() { Connections = summaries, AccessRevision = revision };
    }

    public async ValueTask<GetSignInConnectionResponse> Handle(GetSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.SignInConnections.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ConnectionId == request.ConnectionId && x.State != SignInConnectionState.Removed, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The sign-in connection does not exist.");
        var working = await Revision(connection, connection.WorkingRevision, cancellationToken);
        var candidate = await Revision(connection, connection.CandidateRevision, cancellationToken);
        var members = 0;
        var clients = 0;
        if (working is not null)
        {
            // Members whose identities match this connection and no other enabled connection of the allowed set.
            var identities = db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]);
            var relying = db.Memberships.Where(m => identities.Any(i => i.ActorId == m.ActorId && i.Issuer == working.Issuer && i.SubjectMapping == working.SubjectMapping));
            foreach (var other in await SignInAdministration.AllowedTrustsAsync(db, connection.ConnectionId, cancellationToken))
                relying = relying.Where(m => !identities.Any(i => i.ActorId == m.ActorId && i.Issuer == other.Issuer && i.SubjectMapping == other.Mapping));
            members = await relying.CountAsync(cancellationToken);
            var now = time.GetUtcNow();
            var valid = db.ValidAuthorizationIds();
            clients = await db.ClientConnections.CountAsync(x => x.Kind == ClientConnectionKind.Interactive && x.UpstreamConnectionId == connection.ConnectionId
                && x.UpstreamIdentityRevision == connection.IdentityRevision && valid.Contains(x.AuthorizationId)
                && (x.AbsoluteExpiresAt == null || x.AbsoluteExpiresAt > now), cancellationToken);
        }

        // Groups deleted since the test are not shown.
        var testGroups = connection.TestGroupIds is { } ids ? await db.Groups.AsNoTracking().Where(x => ids.Contains(x.GroupId)).OrderBy(x => x.Name)
            .Select(x => new SignInTestGroup { GroupId = x.GroupId, Name = x.Name }).ToListAsync(cancellationToken) : null;
        var response = new GetSignInConnectionResponse
        {
            Connection = await SignInAdministration.SummaryAsync(db, connection, cancellationToken),
            Working = working is null ? null : SignInAdministration.Configuration(working),
            Candidate = candidate is null ? null : SignInAdministration.Configuration(candidate),
            LastTest = connection is { TestRevision: { } tested, TestedAt: { } at, TesterActorId: { } tester, TestSubject: { } subject } ? new SignInTest
            {
                Revision = tested, TestedAt = at, TesterActorId = tester, Subject = subject, Email = connection.TestEmail, DisplayName = connection.TestDisplayName,
                ActorId = connection.TestActorId, ResolvedToTester = connection.TestActorId == tester, Admitted = connection.TestAdmitted,
                KeepsAdministrator = connection.TestKeepsAdministrator, Groups = testGroups,
                UnmappedGroupValues = connection.TestUnmappedGroupValues ?? [], GroupsError = (AccessGroupsError?)connection.TestGroupsError
            } : null,
            IdentityMigration = candidate is not null && SignInAdministration.IsIdentityMigration(working, candidate),
            MembersOnlyThroughConnection = members, ClientConnectionCount = clients
        };
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    private Task<SignInConnectionRevision?> Revision(SignInConnection connection, long? revision, CancellationToken cancellationToken) => revision is { } number
        ? db.SignInConnectionRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.ConnectionId == connection.ConnectionId && x.Revision == number, cancellationToken)
        : Task.FromResult<SignInConnectionRevision?>(null);
}
