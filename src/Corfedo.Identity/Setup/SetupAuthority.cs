using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;

namespace Corfedo.Identity.Setup;

/// <summary>
/// The setup authority of the invoking setup session. Setup operations are invoked as the installation's system actor with the setup session
/// as the credential reference; no workspace permission is involved.
/// </summary>
public interface ISetupAuthority
{
    /// <summary>
    /// Requires, in the caller's transaction on <paramref name="db"/>, that the invocation is the installation's system actor with an unexpired,
    /// unended setup session of <paramref name="purpose"/> (any purpose when null) for the invocation's workspace, and that setup is not complete
    /// for a setup session and complete for a recovery session. With <paramref name="exclusive"/> the installation row stays locked until the
    /// transaction ends, which orders every setup and recovery change. Records the operation's actor check.
    /// </summary>
    Task<SetupAuthorization> RequireAsync(CorfedoDbContext db, SetupPurpose? purpose, bool exclusive, CancellationToken cancellationToken);
}

public sealed record SetupAuthorization
{
    /// <summary>The session, tracked by the caller's context.</summary>
    public required SetupSession Session { get; init; }
    /// <summary>The installation row, tracked by the caller's context.</summary>
    public required Installation Installation { get; init; }
    public required Guid SystemActorId { get; init; }
}
