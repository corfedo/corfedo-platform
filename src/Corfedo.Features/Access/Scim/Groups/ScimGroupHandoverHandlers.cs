using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Groups;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Groups;

/// <summary>
/// Pending handovers: an administrator offers an existing manual or claims group to a directory, whose group lookups then find it and whose
/// first write to it takes it over. Each write holds the tenant access lock and requires an active administrator, like directory administration.
/// </summary>
public sealed class ScimGroupHandoverHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit, AuditSource source,
    TimeProvider time)
    : IOperationHandler<CreateScimGroupHandoverRequest, CreateScimGroupHandoverResponse>,
        IOperationHandler<DeleteScimGroupHandoverRequest, DeleteScimGroupHandoverResponse>
{
    public async ValueTask<CreateScimGroupHandoverResponse> Handle(CreateScimGroupHandoverRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var (directory, connection) = await DirectoryAsync(request.DirectoryId, cancellationToken);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.GroupId == request.GroupId && !x.IsDeleted, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The group does not exist.");
        if (group.SourceKind == GroupSourceKind.Directory)
            throw new OperationFailure(FailureCode.FailedPrecondition, "A directory already manages this group.");
        if (await db.ScimGroupHandovers.AnyAsync(x => x.GroupId == group.GroupId, cancellationToken))
            throw new OperationFailure(FailureCode.AlreadyExists, "This group is already offered to a directory.");
        // The directory will write the group's members, as a claims source would.
        await GroupAdministration.RequireConferredAsync(db, authorization, group.GroupId, cancellationToken);
        var handover = new ScimGroupHandover
        {
            TenantId = caller.TenantId, DirectoryId = directory.DirectoryId, GroupId = group.GroupId, Match = ScimHandoverMatch.Name,
            CreatedAt = time.GetUtcNow(), CreatedByActorId = caller.ActorId
        };
        // Entra ID sends a group's object ID as its externalId, and its groups claim carries the same IDs (or names, which do not match).
        if (directory.Preset == SignInTemplate.EntraId && group.SourceKind == GroupSourceKind.SignInClaims && group.SourceConnectionId == directory.ConnectionId
            && await db.GroupClaimValues.Where(x => x.GroupId == group.GroupId).Select(x => x.ClaimValue).Take(2).ToListAsync(cancellationToken) is [var claim]
            && Guid.TryParse(claim, out var objectId))
            (handover.Match, handover.ExternalId) = (ScimHandoverMatch.ObjectId, objectId.ToString("D"));
        // One group per object ID, so a request carrying it reaches exactly one group.
        if (handover.ExternalId is { } offered && (await db.ScimGroupHandovers.AnyAsync(x => x.DirectoryId == directory.DirectoryId && x.ExternalId == offered, cancellationToken)
                || await db.Groups.AnyAsync(x => x.SourceDirectoryId == directory.DirectoryId && x.ExternalId == offered, cancellationToken)))
            throw new OperationFailure(FailureCode.Conflict, "Another group offered to or managed by this directory has the same Entra ID group.");
        db.ScimGroupHandovers.Add(handover);
        audit.Append(db, source, AuditActions.ScimHandoverCreated.For(AuditRef.Group(group.GroupId, group.Name), new() { Match = AuditNames.Of(handover.Match) })
            .With(AuditReferenceRole.Directory, ScimDirectoryHandlers.Subject(directory, connection)).WithTime(handover.CreatedAt));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Handover = Summary(handover, group.Name) };
    }

    public async ValueTask<DeleteScimGroupHandoverResponse> Handle(DeleteScimGroupHandoverRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var (directory, connection) = await DirectoryAsync(request.DirectoryId, cancellationToken);
        var handover = await db.ScimGroupHandovers.SingleOrDefaultAsync(x => x.GroupId == request.GroupId && x.DirectoryId == directory.DirectoryId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The group is not offered to this directory.");
        var name = await db.Groups.Where(x => x.GroupId == handover.GroupId).Select(x => x.Name).SingleAsync(cancellationToken);
        db.ScimGroupHandovers.Remove(handover);
        audit.Append(db, source, AuditActions.ScimHandoverDeleted.For(AuditRef.Group(handover.GroupId, name))
            .With(AuditReferenceRole.Directory, ScimDirectoryHandlers.Subject(directory, connection)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, GroupId = handover.GroupId };
    }

    internal static ScimGroupHandoverSummary Summary(ScimGroupHandover handover, string groupName) => new()
    {
        GroupId = handover.GroupId, GroupName = groupName, Match = (AccessScimHandoverMatch)handover.Match, ExternalId = handover.ExternalId,
        CreatedAt = handover.CreatedAt
    };

    private async Task<(ScimDirectory Directory, string Connection)> DirectoryAsync(Guid directoryId, CancellationToken cancellationToken)
    {
        var found = await (from directory in db.ScimDirectories.AsNoTracking()
                           join connection in db.SignInConnections on directory.ConnectionId equals connection.ConnectionId
                           where directory.DirectoryId == directoryId && directory.State != ScimDirectoryState.Detached
                           select new { directory, connection.Name }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provisioning directory does not exist.");
        return (found.directory, found.Name);
    }
}
