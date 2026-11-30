using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Problems;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Users;

/// <summary>
/// The Users resource of a directory. Reads run without the tenant access lock and trust the endpoint's credential check. Each change is
/// one transaction under the tenant access lock that checks the credential again in PostgreSQL, so it is ordered against rotation and
/// revocation, and records the credential's use. A request that changes nothing advances no revision. Live users are unique in their
/// directory by <c>userName</c> (case-insensitively), <c>externalId</c> and the identity key the preset derives; tombstones do not count.
/// A draft directory stages users without any effect on the workspace. In a syncing or required directory a created user is applied at once, a
/// change of an applied user takes effect and a change of a still-staged user applies it first, and a deletion removes the membership
/// (<see cref="ScimUserProvisioning"/>), audited with the directory as the source. A user that cannot be applied answers <c>409</c> and the
/// request changes nothing. While staged users are due for application, a change request asks for the directory's application job again; a
/// deletion of an applied user makes the person's refused staged users in other directories due again.
/// </summary>
public sealed class ScimUserHandlers(CorfedoDbContext db, ScimChanges changes, ScimUserProvisioning provisioning, JobOperations jobs, TimeProvider time)
    : IOperationHandler<GetScimUser, ScimUserOutcome>, IOperationHandler<ListScimUsers, ScimUserPage>, IOperationHandler<CreateScimUser, ScimUserOutcome>,
        IOperationHandler<ReplaceScimUser, ScimUserOutcome>, IOperationHandler<PatchScimUser, ScimUserOutcome>, IOperationHandler<DeleteScimUser, ScimUserOutcome>
{
    public async ValueTask<ScimUserOutcome> Handle(GetScimUser request, CancellationToken cancellationToken)
    {
        var user = await Live(request.DirectoryId).AsNoTracking().SingleOrDefaultAsync(x => x.UserId == request.UserId, cancellationToken);
        await ScimRequestAuthentication.RecordUseAsync(db, request.DirectoryId, request.CredentialHash, time.GetUtcNow(), cancellationToken);
        return user is null ? new() { Problem = ScimProblem.NotFound("user") } : new() { User = Resource(user) };
    }

    public async ValueTask<ScimUserPage> Handle(ListScimUsers request, CancellationToken cancellationToken)
    {
        var query = Live(request.DirectoryId).AsNoTracking();
        foreach (var condition in request.Conditions)
        {
            var value = condition.Value;
            query = condition.Attribute switch
            {
                ScimUserFilterAttribute.Id => Guid.TryParse(value, out var id) ? query.Where(x => x.UserId == id) : query.Where(_ => false),
                ScimUserFilterAttribute.UserName => query.Where(x => x.UserNameKey == ScimUserValues.UserNameKey(value)),
                _ => query.Where(x => x.ExternalId == value)
            };
        }
        var total = await query.CountAsync(cancellationToken);
        var users = request.Count == 0 || request.StartIndex > total ? []
            : await query.OrderBy(x => x.UserId).Skip(request.StartIndex - 1).Take(request.Count).ToListAsync(cancellationToken);
        await ScimRequestAuthentication.RecordUseAsync(db, request.DirectoryId, request.CredentialHash, time.GetUtcNow(), cancellationToken);
        return new() { Total = total, StartIndex = request.StartIndex, Users = [.. users.Select(Resource)] };
    }

    public async ValueTask<ScimUserOutcome> Handle(CreateScimUser request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await changes.BeginAsync(request, cancellationToken);
        var now = change.Now;
        var directory = change.Directory;
        var values = request.Values with { Active = request.Values.Active ?? true };
        if (values.Problem() is { } invalid) return new() { Problem = ScimProblem.Invalid(invalid) };
        var subject = ScimPresets.Subject(directory, values.ExternalId);
        if (subject is null) return new() { Problem = ScimProblem.Invalid(SubjectRequired(directory), ScimProblemCause.IdentityKeyMissing) };
        if (await ConflictAsync(directory.DirectoryId, values, subject, null, cancellationToken) is { } conflict) return new() { Problem = conflict };
        var user = new ScimDirectoryUser
        {
            TenantId = directory.TenantId, DirectoryId = directory.DirectoryId, UserId = Guid.CreateVersion7(now), Subject = subject, CreatedAt = now, UpdatedAt = now
        };
        Write(user, values);
        db.ScimDirectoryUsers.Add(user);
        if (directory.State != ScimDirectoryState.Draft
            && await provisioning.ApplyAsync(change.Access, directory, user, await changes.SourceAsync(request, change, cancellationToken), cancellationToken) is { } unapplied)
            return new() { Problem = unapplied };
        await ScimRequestProblems.ResolveCreatedAsync(db, directory.DirectoryId, ScimResourceKind.User, user.UserName, cancellationToken);
        await changes.CompleteAsync(change, cancellationToken);
        return new() { User = Resource(user) };
    }

    public ValueTask<ScimUserOutcome> Handle(ReplaceScimUser request, CancellationToken cancellationToken) =>
        ChangeAsync(request, request.UserId,
            user => (request.Values with { ExternalId = request.Values.ExternalId ?? user.ExternalId, Active = request.Values.Active ?? user.Active }, null),
            cancellationToken);

    public ValueTask<ScimUserOutcome> Handle(PatchScimUser request, CancellationToken cancellationToken) =>
        ChangeAsync(request, request.UserId, user => ScimUserPatching.Apply(Values(user), request.Operations), cancellationToken);

    public async ValueTask<ScimUserOutcome> Handle(DeleteScimUser request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await changes.BeginAsync(request, cancellationToken);
        var now = change.Now;
        var directory = change.Directory;
        var user = await Live(directory.DirectoryId).SingleOrDefaultAsync(x => x.UserId == request.UserId, cancellationToken);
        if (user is null) return new() { Problem = ScimProblem.NotFound("user") };
        user.DeletedAt = now;
        user.Revision = checked(user.Revision + 1);
        if (directory.State != ScimDirectoryState.Draft && user.ActorId is { } actor)
        {
            await provisioning.DeleteAsync(change.Access, directory, user, await changes.SourceAsync(request, change, cancellationToken), cancellationToken);
            await ScimUserApplication.ReleaseAsync(db, jobs, [actor], cancellationToken);
        }
        await ScimRequestProblems.ResolveAsync(db, directory.DirectoryId, ScimResourceKind.User, user.UserId, cancellationToken);
        await changes.CompleteAsync(change, cancellationToken);
        return new();
    }

    private async ValueTask<ScimUserOutcome> ChangeAsync(ScimRequest request, Guid userId,
        Func<ScimDirectoryUser, (ScimUserValues? Values, string? Problem)> change, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var begun = await changes.BeginAsync(request, cancellationToken);
        var now = begun.Now;
        var directory = begun.Directory;
        var user = await Live(directory.DirectoryId).SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (user is null) return new() { Problem = ScimProblem.NotFound("user") };
        var (values, problem) = change(user);
        if (values is null) return new() { Problem = ScimProblem.Invalid(problem!) };
        if (values.Problem() is { } invalid) return new() { Problem = ScimProblem.Invalid(invalid) };
        // The identity key and the person it describes are fixed when the user is created.
        if (ScimPresets.Subject(directory, values.ExternalId) != user.Subject) return new() { Problem = ScimProblem.Mutability(
            "externalId identifies the person the user describes and cannot change. Delete the user and create it again.") };
        if (await ConflictAsync(directory.DirectoryId, values, user.Subject, user.UserId, cancellationToken) is { } conflict) return new() { Problem = conflict };
        var previous = Values(user);
        var changed = !values.SameAs(previous);
        if (changed)
        {
            Write(user, values);
            user.UpdatedAt = now;
            user.Revision = checked(user.Revision + 1);
        }
        if (directory.State != ScimDirectoryState.Draft)
        {
            var source = await changes.SourceAsync(request, begun, cancellationToken);
            if (user.ActorId is null)
            {
                if (await provisioning.ApplyAsync(begun.Access, directory, user, source, cancellationToken) is { } unapplied) return new() { Problem = unapplied };
            }
            else if (changed) await provisioning.ChangeAsync(begun.Access, directory, user, previous, source, cancellationToken);
        }
        await ScimRequestProblems.ResolveAsync(db, directory.DirectoryId, ScimResourceKind.User, user.UserId, cancellationToken);
        await changes.CompleteAsync(begun, cancellationToken);
        return new() { User = Resource(user) };
    }

    private static string SubjectRequired(ScimDirectory directory) => directory.SubjectMapping == SignInSubjectMapping.EntraObjectId
        ? "externalId must be the user's Entra ID object ID: it identifies the person the user describes."
        : "externalId is required: it identifies the person the user describes.";

    /// <summary>
    /// Why the values conflict with another live user of the directory. A create whose userName belongs to a user of the same person is the
    /// create repeated after its response was lost: it gets the same <c>409</c>, without a cause.
    /// </summary>
    private async Task<ScimProblem?> ConflictAsync(Guid directoryId, ScimUserValues values, string subject, Guid? except, CancellationToken cancellationToken)
    {
        var others = Live(directoryId).AsNoTracking().Where(x => x.UserId != except);
        var userNameKey = ScimUserValues.UserNameKey(values.UserName);
        if (await others.Where(x => x.UserNameKey == userNameKey).Select(x => x.Subject).FirstOrDefaultAsync(cancellationToken) is { } named)
            return ScimProblem.Uniqueness("Another user has this userName.", except is null && named == subject ? null : ScimProblemCause.UserNameTaken);
        if (await others.AnyAsync(x => x.ExternalId == values.ExternalId || x.Subject == subject, cancellationToken))
            return ScimProblem.Uniqueness("Another user has this externalId.", ScimProblemCause.ExternalIdTaken);
        return null;
    }

    private IQueryable<ScimDirectoryUser> Live(Guid directoryId) => db.ScimDirectoryUsers.Where(x => x.DirectoryId == directoryId && x.DeletedAt == null);

    private static ScimUserValues Values(ScimDirectoryUser user) => new()
    {
        UserName = user.UserName, ExternalId = user.ExternalId, Active = user.Active, DisplayName = user.DisplayName, GivenName = user.GivenName,
        FamilyName = user.FamilyName, Formatted = user.FormattedName,
        Emails = [.. user.Emails.Select(x => new ScimUserEmail { Value = x.Value, Type = x.Type, Primary = x.Primary })]
    };

    private static void Write(ScimDirectoryUser user, ScimUserValues values)
    {
        (user.UserName, user.UserNameKey, user.ExternalId, user.Active) = (values.UserName, ScimUserValues.UserNameKey(values.UserName), values.ExternalId, values.Active ?? true);
        (user.DisplayName, user.GivenName, user.FamilyName, user.FormattedName) = (values.DisplayName, values.GivenName, values.FamilyName, values.Formatted);
        user.Emails = [.. values.Emails.Select(x => new ScimEmail { Value = x.Value, Type = x.Type, Primary = x.Primary })];
    }

    private static ScimUserResource Resource(ScimDirectoryUser user) =>
        new() { UserId = user.UserId, Values = Values(user), CreatedAt = user.CreatedAt, UpdatedAt = user.UpdatedAt };
}
