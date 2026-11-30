using System.Text;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Problems;

/// <summary>
/// Records a refused SCIM change of an authenticated caller as a directory problem, after the change's own transaction rolled back. The
/// request counts as the credential's use. Invoked for the workspace of the request's host; an unauthenticated request records nothing and
/// fails as unauthenticated.
/// </summary>
[Operation("access.scim.request_problem.record", PlatformRole.Scim)]
public sealed record RecordScimRequestProblem : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid DirectoryId { get; init; }
    /// <summary>The SHA-256 hash of the presented bearer token.</summary>
    public required byte[] CredentialHash { get; init; }
    public required ScimProblemCause Cause { get; init; }
    public required ScimResourceKind ResourceKind { get; init; }
    /// <summary>The id the request's path names, when it is one.</summary>
    public Guid? ResourceId { get; init; }
    /// <summary>The userName or displayName the request's body gives.</summary>
    public string? SubjectName { get; init; }
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required int Status { get; init; }
    public string? ScimType { get; init; }
    public required string Detail { get; init; }

    public void Validate()
    {
        ScimRequestAuthentication.Validate(DirectoryId, CredentialHash);
        if (!Enum.IsDefined(Cause) || !Enum.IsDefined(ResourceKind) || string.IsNullOrEmpty(Method) || string.IsNullOrEmpty(Path) || Status is < 400 or > 599
            || Detail is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "A request problem needs its cause, resource kind, method, path, status and detail.");
    }
}

public sealed class RecordScimRequestProblemHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<RecordScimRequestProblem, Unit>
{
    public async ValueTask<Unit> Handle(RecordScimRequestProblem request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Under the tenant access lock like a change: a detach that deletes the directory's problems is not followed by a late row, and
        // two recordings do not prune concurrently.
        _ = await TenantAccessLock.AcquireAsync(db, request.TenantId, cancellationToken) ?? throw ScimRequestAuthentication.Refused();
        var credential = await ScimRequestAuthentication.VerifyAsync(db, request.DirectoryId, request.CredentialHash, now, cancellationToken);
        await ScimRequestProblems.RecordAsync(db, request.TenantId, request.DirectoryId, new()
        {
            Cause = request.Cause, ResourceKind = request.ResourceKind, ResourceId = request.ResourceId, SubjectName = request.SubjectName,
            Method = request.Method, Path = request.Path, Status = request.Status, ScimType = request.ScimType, Detail = request.Detail
        }, now, cancellationToken);
        credential.LastUsedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return default;
    }
}

/// <summary>A refused change to record: its cause, the user or group it named, and the request.</summary>
internal sealed record ScimRecordedProblem
{
    public required ScimProblemCause Cause { get; init; }
    public required ScimResourceKind ResourceKind { get; init; }
    public Guid? ResourceId { get; init; }
    public string? SubjectName { get; init; }
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required int Status { get; init; }
    public string? ScimType { get; init; }
    public required string Detail { get; init; }
}

/// <summary>
/// A directory's problems, the refused changes no later success has resolved (<see cref="ScimRequestProblem"/>): one row per cause and user or group,
/// counted and timed as it repeats, each column bounded in UTF-8 bytes. A successful write to the same user or group resolves its rows; a
/// directory keeps its <see cref="ProvisioningRules.KeptProblems"/> most recently seen ones.
/// </summary>
internal static class ScimRequestProblems
{
    public const int MethodBytes = 10, PathBytes = 512, ScimTypeBytes = 64, DetailBytes = 1024, SubjectBytes = 512;

    /// <summary>
    /// Adds the problem, or counts it again on the directory's row of the same cause and subject. A change that names its resource only by id
    /// takes the stored resource's name.
    /// </summary>
    public static async Task RecordAsync(CorfedoDbContext db, Guid tenantId, Guid directoryId, ScimRecordedProblem problem, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A name with a control character is what the change was refused for, and PostgreSQL cannot store every one of them.
        var given = ScimValues.HasControl(problem.SubjectName) ? null : problem.SubjectName;
        var name = given ?? (problem.ResourceId is { } id ? await StoredNameAsync(db, directoryId, problem.ResourceKind, id, cancellationToken) : null);
        name = name is null ? null : Utf8Prefix(name, SubjectBytes);
        var key = problem.ResourceId?.ToString("D") ?? (name is null ? "" : Utf8Prefix(NameKey(problem.ResourceKind, name), SubjectBytes));
        var (method, path, detail) = (Utf8Prefix(problem.Method, MethodBytes), Utf8Prefix(Escaped(problem.Path), PathBytes),
            Utf8Prefix(Escaped(problem.Detail), DetailBytes));
        var scimType = problem.ScimType is null ? null : Utf8Prefix(Escaped(problem.ScimType), ScimTypeBytes);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO identity.scim_request_problems AS p ("TenantId", "DirectoryId", "ProblemId", "Cause", "ResourceKind", "ResourceId", "SubjectKey",
                "SubjectName", "Count", "FirstAt", "LastAt", "Method", "Path", "Status", "ScimType", "Detail")
            VALUES ({tenantId}, {directoryId}, {Guid.CreateVersion7(now)}, {(int)problem.Cause}, {(int)problem.ResourceKind}, {problem.ResourceId}, {key},
                {name}, 1, {now}, {now}, {method}, {path}, {problem.Status}, {scimType}, {detail})
            ON CONFLICT ("DirectoryId", "Cause", "ResourceKind", "SubjectKey") DO UPDATE SET "Count" = p."Count" + 1, "LastAt" = excluded."LastAt",
                "SubjectName" = coalesce(excluded."SubjectName", p."SubjectName"), "Method" = excluded."Method", "Path" = excluded."Path",
                "Status" = excluded."Status", "ScimType" = excluded."ScimType", "Detail" = excluded."Detail"
            """, cancellationToken);
        var kept = db.ScimRequestProblems.Where(x => x.DirectoryId == directoryId).OrderByDescending(x => x.LastAt).ThenByDescending(x => x.ProblemId)
            .Take(ProvisioningRules.KeptProblems).Select(x => x.ProblemId);
        await db.ScimRequestProblems.Where(x => x.DirectoryId == directoryId && !kept.Contains(x.ProblemId)).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Resolves the problems of the user or group with <paramref name="resourceId"/>, which a write to it just changed or
    /// confirmed.</summary>
    public static Task ResolveAsync(CorfedoDbContext db, Guid directoryId, ScimResourceKind kind, Guid resourceId, CancellationToken cancellationToken) =>
        db.ScimRequestProblems.Where(x => x.DirectoryId == directoryId && x.ResourceKind == kind && x.ResourceId == resourceId).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Resolves the problems of creating a user or group named <paramref name="name"/>, which a create just made.</summary>
    public static Task ResolveCreatedAsync(CorfedoDbContext db, Guid directoryId, ScimResourceKind kind, string name, CancellationToken cancellationToken)
    {
        var key = Utf8Prefix(NameKey(kind, name), SubjectBytes);
        return db.ScimRequestProblems.Where(x => x.DirectoryId == directoryId && x.ResourceKind == kind && x.ResourceId == null && x.SubjectKey == key)
            .ExecuteDeleteAsync(cancellationToken);
    }

    // PostgreSQL text cannot hold NUL, which request values quoted in a detail can carry; it shows as its JSON escape.
    private static string Escaped(string text) => text.Replace("\0", "\\u0000", StringComparison.Ordinal);

    // Names compare as their resource's uniqueness does.
    private static string NameKey(ScimResourceKind kind, string name) => kind == ScimResourceKind.Group ? Group.KeyOf(name) : ScimUserValues.UserNameKey(name);

    private static Task<string?> StoredNameAsync(CorfedoDbContext db, Guid directoryId, ScimResourceKind kind, Guid id, CancellationToken cancellationToken) =>
        kind switch
        {
            ScimResourceKind.User => db.ScimDirectoryUsers.Where(x => x.DirectoryId == directoryId && x.UserId == id)
                .Select(x => x.UserName).FirstOrDefaultAsync(cancellationToken),
            ScimResourceKind.Group => db.Groups.Where(x => x.GroupId == id).Select(x => x.Name).FirstOrDefaultAsync(cancellationToken),
            _ => Task.FromResult<string?>(null)
        };

    // A prefix never splits a character.
    private static string Utf8Prefix(string value, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= bytes) return value;
        var length = 0;
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > bytes) break;
            used += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }
        return value[..length];
    }
}
