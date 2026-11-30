using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.Setup;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Corfedo.Features.Access.Setup;

/// <summary>
/// One setup or recovery change on the operation's context, which the invoker binds as a system scope of the session's workspace: its
/// transaction, the checked setup authority and, once the workspace exists, the tenant access lock, which orders the change with workspace
/// administration.
/// </summary>
internal sealed class SetupScope : IAsyncDisposable
{
    private SetupScope(CorfedoDbContext db, IDbContextTransaction transaction, SetupAuthorization authorization, TenantAccessState? access)
    {
        Db = db;
        Transaction = transaction;
        Authorization = authorization;
        Access = access;
    }

    public CorfedoDbContext Db { get; }
    public IDbContextTransaction Transaction { get; }
    public SetupAuthorization Authorization { get; }
    public SetupSession Session => Authorization.Session;
    /// <summary>The workspace's locked access state; null before the setup workspace exists.</summary>
    public TenantAccessState? Access { get; }

    public TenantAccessState RequireWorkspace() =>
        Access ?? throw new OperationFailure(FailureCode.Conflict, "Create the workspace before configuring its sign-in.");

    public SecretStorage Secrets(SecretEncryption encryption) => new(Db, encryption);

    /// <summary>Begins a change; <paramref name="exclusive"/> locks the installation row and the workspace's access state.</summary>
    public static async Task<SetupScope> BeginAsync(CorfedoDbContext db, ICurrentActor caller, ISetupAuthority authority, SetupPurpose? purpose,
        bool exclusive, CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var authorization = await authority.RequireAsync(db, purpose, exclusive, cancellationToken);
            var access = exclusive ? await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken)
                : await db.TenantAccessStates.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            return new(db, transaction, authorization, access);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => Transaction.DisposeAsync();
}
