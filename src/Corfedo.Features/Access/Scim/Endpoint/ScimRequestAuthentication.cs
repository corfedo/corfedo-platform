using System.Security.Cryptography;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// Verifies the bearer credential of a SCIM request in the bound workspace: the workspace is active, the directory is not detached, and one of
/// its working credentials (not revoked, not expired) has the presented hash, compared in constant time. Every failure is the same
/// <see cref="FailureCode.Unauthenticated"/>, so a caller cannot tell an unknown directory, another workspace's directory and a wrong
/// credential apart.
/// </summary>
internal static class ScimRequestAuthentication
{
    public const int HashBytes = 32;

    /// <summary>The working credential with the presented hash, tracked so the request can record its use.</summary>
    public static async Task<ScimDirectoryCredential> VerifyAsync(CorfedoDbContext db, Guid directoryId, byte[] hash, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var credentials = await (
            from directory in db.ScimDirectories
            join tenant in db.Tenants on directory.TenantId equals tenant.TenantId
            from credential in db.ScimDirectoryCredentials
            where directory.DirectoryId == directoryId && directory.State != ScimDirectoryState.Detached && tenant.State == TenantState.Active
                && credential.DirectoryId == directory.DirectoryId && credential.RevokedAt == null && (credential.ExpiresAt == null || credential.ExpiresAt > now)
            select credential).ToListAsync(cancellationToken);
        ScimDirectoryCredential? match = null;
        foreach (var credential in credentials)
            if (CryptographicOperations.FixedTimeEquals(credential.Hash, hash)) match = credential;
        return match ?? throw Refused();
    }

    /// <summary>
    /// Records the use of the working credential with the presented hash by a request the endpoint accepted against the directory's snapshot;
    /// a credential that stopped working since records nothing.
    /// </summary>
    public static Task RecordUseAsync(CorfedoDbContext db, Guid directoryId, byte[] hash, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.ScimDirectoryCredentials.Where(x => x.DirectoryId == directoryId && x.Hash == hash && x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now))
            .ExecuteUpdateAsync(x => x.SetProperty(credential => credential.LastUsedAt, now), cancellationToken);

    public static OperationFailure Refused() => new(FailureCode.Unauthenticated, "The request is not authenticated.");

    public static void Validate(Guid directoryId, byte[]? hash)
    {
        ProvisioningRules.Directory(directoryId);
        if (hash is not { Length: HashBytes }) throw new OperationFailure(FailureCode.InvalidArgument, "A credential hash is required.");
    }
}

/// <summary>
/// Records the credential's use by a SCIM request that changes nothing, such as a discovery read, which the endpoint accepted against the
/// directory's snapshot. Invoked for the workspace of the request's host; a credential that stopped working since records nothing.
/// </summary>
[Operation("access.scim.authenticate", PlatformRole.Scim)]
public sealed record AuthenticateScimRequest : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid DirectoryId { get; init; }
    /// <summary>The SHA-256 hash of the presented bearer token; the token itself never leaves the endpoint.</summary>
    public required byte[] CredentialHash { get; init; }

    public void Validate() => ScimRequestAuthentication.Validate(DirectoryId, CredentialHash);
}

public sealed class AuthenticateScimRequestHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<AuthenticateScimRequest, Unit>
{
    public async ValueTask<Unit> Handle(AuthenticateScimRequest request, CancellationToken cancellationToken)
    {
        await ScimRequestAuthentication.RecordUseAsync(db, request.DirectoryId, request.CredentialHash, time.GetUtcNow(), cancellationToken);
        return default;
    }
}
