using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Problems;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Users;

/// <summary>The arguments of a directory's application job: the directory whose staged users it applies.</summary>
public sealed record ApplyScimDirectoryUsers
{
    public required Guid DirectoryId { get; init; }
}

/// <summary>
/// The application of a directory's staged users to the workspace once it leaves Draft, as a tenant job with the directory as its subject, run
/// by the scim role. A directory's state change into Syncing requests it, and a SCIM change request of a syncing or required directory requests
/// it again while due users remain, so a job that ended without finishing is followed by another. A user the job refused is due again once it
/// changes, or once the person's live directory user in another directory of the workspace ends (<see cref="ReleaseAsync"/>).
/// </summary>
public static class ScimUserApplication
{
    public const string JobKind = "access.scim-directory-application";
    public const string DirectorySubject = "scim-directory";
    /// <summary>The staged users one transaction applies under the tenant access lock.</summary>
    public const int BatchSize = 100;
    public static readonly JobDefinition<ApplyScimDirectoryUsers> Definition = JobDefinition.Create<ApplyScimDirectoryUsers>(JobKind,
        policy: new() { Attempts = 5 }, subject: DirectorySubject);

    /// <summary>The staged users due for application: never refused by the job, or changed since it refused them.</summary>
    public static IQueryable<ScimDirectoryUser> Due(IQueryable<ScimDirectoryUser> users) =>
        users.Where(x => x.DeletedAt == null && x.ActorId == null && (x.RefusedRevision == null || x.RefusedRevision < x.Revision));

    /// <summary>
    /// Makes the refused staged users whose identity belongs to one of <paramref name="actors"/> due again, because a live directory user of
    /// each of those actors ended, and requests the job of each syncing or required directory they belong to, in the context's open transaction.
    /// </summary>
    public static async Task ReleaseAsync(CorfedoDbContext db, JobOperations jobs, IReadOnlyCollection<Guid> actors, CancellationToken cancellationToken)
    {
        if (actors.Count == 0) return;
        // An administrator's detach releases in tenant scope, which hides identities from the query filter.
        var identities = db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]);
        var refused = await (from user in db.ScimDirectoryUsers
                             join directory in db.ScimDirectories on user.DirectoryId equals directory.DirectoryId
                             join identity in identities on new { directory.Issuer, directory.SubjectMapping, user.Subject }
                                 equals new { identity.Issuer, identity.SubjectMapping, identity.Subject }
                             where user.DeletedAt == null && user.ActorId == null && user.RefusedRevision != null && actors.Contains(identity.ActorId)
                                 && (directory.State == ScimDirectoryState.Syncing || directory.State == ScimDirectoryState.Required)
                             select new { user.UserId, Directory = directory }).ToListAsync(cancellationToken);
        if (refused.Count == 0) return;
        var ids = refused.Select(x => x.UserId).ToArray();
        await db.ScimDirectoryUsers.Where(x => ids.Contains(x.UserId)).ExecuteUpdateAsync(x => x.SetProperty(user => user.RefusedRevision, (long?)null), cancellationToken);
        foreach (var directory in refused.Select(x => x.Directory).DistinctBy(x => x.DirectoryId))
            await RequestAsync(db, jobs, directory, cancellationToken);
    }

    /// <summary>Requests the directory's job in the context's open transaction; an outstanding one is kept.</summary>
    public static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, ScimDirectory directory, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { DirectoryId = directory.DirectoryId }, options: new()
        {
            Partition = PlatformJobs.Partition(directory.TenantId), Subject = Subject.Of(DirectorySubject, directory.DirectoryId.ToString("D")),
            Mode = RequestMode.IfAbsent
        }, cancellationToken: cancellationToken);
}

/// <summary>
/// Applies a directory's staged users in batches, each one transaction under the tenant access lock that commits only while this attempt holds
/// the job. Each batch reads the directory again and the job ends when it is no longer Syncing or Required; after a crash, the users still
/// due are what remains. A staged user that cannot be applied is recorded as a problem of the directory and stays staged, refused at its
/// revision; it never fails the job.
/// </summary>
public sealed class ScimUserApplicationExecutor(CorfedoDbContext db, ScimUserProvisioning provisioning, AuditLog audit, TimeProvider time)
    : IJobHandler<ApplyScimDirectoryUsers>
{
    public async ValueTask<JobDisposition> RunAsync(ApplyScimDirectoryUsers args, JobRun run, CancellationToken cancellationToken)
    {
        var tenant = run.Tenant();
        var source = AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), ScimUserApplication.JobKind, tenant);
        var after = Guid.Empty;
        while (true)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (await TenantAccessLock.AcquireAsync(db, tenant, cancellationToken) is not { } access) return JobResult.Completed;
            var directory = await db.ScimDirectories.AsNoTracking().SingleOrDefaultAsync(x => x.DirectoryId == args.DirectoryId, cancellationToken);
            if (directory is not { State: ScimDirectoryState.Syncing or ScimDirectoryState.Required }) return JobResult.Completed;
            var staged = await ScimUserApplication.Due(db.ScimDirectoryUsers).Where(x => x.DirectoryId == directory.DirectoryId && x.UserId.CompareTo(after) > 0)
                .OrderBy(x => x.UserId).Take(ScimUserApplication.BatchSize).ToListAsync(cancellationToken);
            if (staged.Count == 0) return JobResult.Completed;
            var now = time.GetUtcNow();
            foreach (var user in staged)
                if (await provisioning.ApplyAsync(access, directory, user, source, cancellationToken) is { Cause: { } cause } problem)
                {
                    user.RefusedRevision = user.Revision;
                    await ScimRequestProblems.RecordAsync(db, tenant, directory.DirectoryId, new()
                    {
                        Cause = cause, ResourceKind = ScimResourceKind.User, ResourceId = user.UserId, SubjectName = user.UserName, Method = "APPLY",
                        Path = ProvisioningRules.BasePath(directory.DirectoryId) + "Users/" + user.UserId.ToString("D"), Status = problem.Status,
                        ScimType = problem.ScimType, Detail = problem.Detail
                    }, now, cancellationToken);
                }
            after = staged[^1].UserId;
            await run.GuardAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
    }
}
