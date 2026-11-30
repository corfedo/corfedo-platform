using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim;

/// <summary>A SCIM request of a directory's credential, invoked for the workspace of the request's host.</summary>
public abstract record ScimRequest
{
    public required Guid TenantId { get; init; }
    public required Guid DirectoryId { get; init; }
    /// <summary>The SHA-256 hash of the presented bearer token; the token itself never leaves the endpoint.</summary>
    public required byte[] CredentialHash { get; init; }
    /// <summary>The origin of the HTTP request, which the audit entries of its changes record.</summary>
    public required RequestOrigin Origin { get; init; }

    public virtual void Validate() => ScimRequestAuthentication.Validate(DirectoryId, CredentialHash);
}

/// <summary>
/// A SCIM error a request receives (RFC 7644 §3.12): its status, <c>scimType</c> and detail, and why Corfedo refused the change. An outcome
/// the protocol expects has no cause and is no directory problem: Groups in a draft directory, and a create repeated after
/// its response was lost.
/// </summary>
public sealed record ScimProblem
{
    public required int Status { get; init; }
    public string? ScimType { get; init; }
    public required string Detail { get; init; }
    public ScimProblemCause? Cause { get; init; }

    /// <summary>The resource does not exist; <paramref name="resource"/> is <c>user</c> or <c>group</c>.</summary>
    public static ScimProblem NotFound(string resource) => new() { Status = 404, Detail = $"The {resource} does not exist.", Cause = ScimProblemCause.NotFound };
    public static ScimProblem Invalid(string detail, ScimProblemCause cause = ScimProblemCause.InvalidValue) =>
        new() { Status = 400, ScimType = "invalidValue", Detail = detail, Cause = cause };
    public static ScimProblem Uniqueness(string detail, ScimProblemCause? cause) => new() { Status = 409, ScimType = "uniqueness", Detail = detail, Cause = cause };
    public static ScimProblem Mutability(string detail) =>
        new() { Status = 400, ScimType = "mutability", Detail = detail, Cause = ScimProblemCause.IdentityKeyChanged };
    /// <summary>A request the directory's state refuses, which the protocol expects.</summary>
    public static ScimProblem Forbidden(string detail) => new() { Status = 403, Detail = detail };
}

public enum ScimPatchOp { Add, Replace, Remove }

public static class ScimValues
{
    /// <summary>Whether a value holds a control character, which a stored attribute cannot contain.</summary>
    public static bool HasControl(string? value) => value is not null && value.Any(char.IsControl);
}

/// <summary>The state a SCIM change holds from its start: the tenant access lock, the directory and the credential checked again.</summary>
public sealed record ScimChange
{
    public required TenantAccessState Access { get; init; }
    public required ScimDirectory Directory { get; init; }
    public required ScimDirectoryCredential Credential { get; init; }
    /// <summary>The change's time, read once the lock is held, so expiry is evaluated against rotations committed while it waited.</summary>
    public required DateTimeOffset Now { get; init; }
}

/// <summary>
/// The transaction of a SCIM change. It takes the tenant access lock and checks the credential again in PostgreSQL, so the change is ordered
/// against rotation and revocation; it records the credential's use, asks for the directory's application job while users are due for it, and
/// commits. The caller opens the transaction.
/// </summary>
public sealed class ScimChanges(CorfedoDbContext db, JobOperations jobs, AuditLog audit, TimeProvider time)
{
    /// <summary>A credential revoked or a workspace suspended while the change waited for the lock is refused as unauthenticated.</summary>
    public async Task<ScimChange> BeginAsync(ScimRequest request, CancellationToken cancellationToken)
    {
        var access = await TenantAccessLock.AcquireAsync(db, request.TenantId, cancellationToken) ?? throw ScimRequestAuthentication.Refused();
        var now = time.GetUtcNow();
        var credential = await ScimRequestAuthentication.VerifyAsync(db, request.DirectoryId, request.CredentialHash, now, cancellationToken);
        var directory = await db.ScimDirectories.AsNoTracking().SingleAsync(x => x.DirectoryId == request.DirectoryId, cancellationToken);
        return new() { Access = access, Directory = directory, Credential = credential, Now = now };
    }

    /// <summary>The audit source of the change's effects: the directory, its credential and the request's origin.</summary>
    public async Task<AuditSource> SourceAsync(ScimRequest request, ScimChange change, CancellationToken cancellationToken) =>
        AuditSource.Directory(await audit.SystemActorAsync(db, cancellationToken), request.TenantId, change.Credential.CredentialId, request.Origin);

    public async Task CompleteAsync(ScimChange change, CancellationToken cancellationToken)
    {
        change.Credential.LastUsedAt = change.Now;
        if (change.Directory.State != ScimDirectoryState.Draft)
        {
            await db.SaveChangesAsync(cancellationToken);
            if (await ScimUserApplication.Due(db.ScimDirectoryUsers).AnyAsync(x => x.DirectoryId == change.Directory.DirectoryId, cancellationToken))
                await ScimUserApplication.RequestAsync(db, jobs, change.Directory, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.CommitTransactionAsync(cancellationToken);
    }
}
