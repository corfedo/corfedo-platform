using Corfedo.Contracts.Authorization;
using System.Data;
using System.Security.Cryptography;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Sources.Connections;

public sealed class SaveForgeConnectionHandler(OperationSteps steps, ForgeAdapters adapters, ForgeOrigins origins, ForgeExecutionOptions execution)
    : IOperationHandler<SaveForgeConnectionRequest, SaveForgeConnectionResponse>
{
    public async ValueTask<SaveForgeConnectionResponse> Handle(SaveForgeConnectionRequest request, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(execution.OperationBudget);
        cancellationToken = budget.Token;
        var input = request.Canonicalize();
        var provider = SourceValues.Provider(input.Provider);
        var adapter = adapters.Get(provider, SourceValues.Kind(input.CredentialKind));
        if (input.ForgeOrigin is { } origin) input = input with { ForgeOrigin = origins.Get(provider, origin).Origin };
        else if (input.ForgeConnectionId is null) input = input with { ForgeOrigin = origins.Default(provider).Origin };
        // A change without an origin keeps the connection's origin.
        var prepared = await steps.InvokeAsync(new PrepareForgeConnectionChange { Input = input }, cancellationToken);
        input = input with { ForgeOrigin = prepared.Origin };
        ForgeCheck? check = null;
        using var limits = ForgeLimitScope.Begin(prepared.Budget);
        if (input.Credential is { } credential)
        {
            try
            {
                check = await adapter.TestAsync(input.ForgeOrigin!, SourceValues.Credential(credential), cancellationToken);
            }
            catch (Exception error) when (error is ForgeFailure or ForgeBudgetRefusal)
            {
                // The change is not saved; the observations are kept when the credential's scope is known without its identity.
                if (prepared.BudgetScope is { } scope && limits.Observations.Count > 0)
                    await steps.InvokeAsync(new RecordForgeConnectionLimits { BudgetScope = scope, Limits = limits.Observations }, cancellationToken);
                throw error is ForgeFailure failure ? failure.Failure : ForgeThrottles.Refused();
            }
        }
        return new() { Connection = await steps.InvokeAsync(new CommitForgeConnectionChange { Input = input, Check = check, Limits = limits.Observations }, cancellationToken) };
    }
}

[Operation("catalog.forge_connections.prepare_change", PlatformRole.Gateway)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
public sealed record PrepareForgeConnectionChange : IOperationStep<PreparedForgeConnectionChange>
{
    public required SaveForgeConnectionRequest Input { get; init; }
}
public sealed record PreparedForgeConnectionChange
{
    public required string Origin { get; init; }
    /// <summary>The scope the supplied credential spends when it follows from the credential alone; null without a credential or
    /// when the provider identity must be read first.</summary>
    public string? BudgetScope { get; init; }
    /// <summary>The admission budget, without a reserve, of that scope; without one it admits every request, so the identity request
    /// is sent like a request of a bucket never observed.</summary>
    public required ForgeBudget Budget { get; init; }
}
/// <summary>Records the limit observations of a save whose forge check failed or was refused; the change itself is not saved.</summary>
[Operation("catalog.forge_connections.record_limits", PlatformRole.Gateway)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
public sealed record RecordForgeConnectionLimits : IOperationStep<Unit>
{
    public required string BudgetScope { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
}
[Operation("catalog.forge_connections.commit_change", PlatformRole.Gateway)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
public sealed record CommitForgeConnectionChange : IOperationStep<ForgeConnectionSnapshot>
{
    public required SaveForgeConnectionRequest Input { get; init; }
    /// <summary>The forge check of the supplied credential; null when the credential is kept.</summary>
    public ForgeCheck? Check { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
}

public sealed class PrepareForgeConnectionChangeHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, ForgeAdapters adapters,
    TimeProvider time) : IOperationHandler<PrepareForgeConnectionChange, PreparedForgeConnectionChange>
{
    /// <summary>Checks the change and returns the connection's origin and the budget of the supplied credential's scope.</summary>
    public async ValueTask<PreparedForgeConnectionChange> Handle(PrepareForgeConnectionChange request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var current = await ForgeConnectionChanges.CheckAsync(db, request.Input, cancellationToken);
        var origin = current?.ForgeOrigin ?? request.Input.ForgeOrigin
            ?? throw new OperationFailure(FailureCode.InvalidArgument, "A forge origin is required for a new connection.");
        // The save's forge requests spend the supplied credential's allowance, whatever scope the connection spent before.
        var scope = request.Input.Credential is { } credential
            ? adapters.Get(SourceValues.Provider(request.Input.Provider), SourceValues.Kind(request.Input.CredentialKind)).BudgetScope(origin, SourceValues.Credential(credential))
            : null;
        return new() { Origin = origin, BudgetScope = scope, Budget = await ForgeThrottles.BudgetAsync(db, scope ?? "", 0, time.GetUtcNow(), cancellationToken) };
    }
}

public sealed class RecordForgeConnectionLimitsHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation)
    : IOperationHandler<RecordForgeConnectionLimits, Unit>
{
    public async ValueTask<Unit> Handle(RecordForgeConnectionLimits request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        await ForgeThrottles.RecordAsync(db, request.BudgetScope, request.Limits, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return default;
    }
}

public sealed class CommitForgeConnectionChangeHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    SecretStorage secrets, ForgeAdapters adapters, ForgeSyncOptions sync, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<CommitForgeConnectionChange, ForgeConnectionSnapshot>
{
    public async ValueTask<ForgeConnectionSnapshot> Handle(CommitForgeConnectionChange request, CancellationToken cancellationToken)
    {
        var input = request.Input;
        var authority = invocation;
        var now = SourceValues.Now(time);
        var provider = SourceValues.Provider(input.Provider);
        var kind = SourceValues.Kind(input.CredentialKind);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionChanges.CheckAsync(db, input, cancellationToken);
        if (connection is null)
        {
            connection = new() { ForgeConnectionId = Guid.NewGuid(), TenantId = authority.TenantId, Provider = provider, CredentialKind = kind,
                ForgeOrigin = input.ForgeOrigin ?? throw new OperationFailure(FailureCode.InvalidArgument, "A forge origin is required for a new connection.") };
            // New connections check for changes every 15 minutes and discover every 6 hours, or at the provider's minimum.
            var minimums = sync.Minimums(provider);
            connection.ChangeCheckMinutes = Math.Max(15, (int)minimums.ChangeCheck.TotalMinutes);
            connection.DiscoveryMinutes = Math.Max(360, (int)minimums.Discovery.TotalMinutes);
            db.ForgeConnections.Add(connection);
        }
        else connection.Revision = checked(connection.Revision + 1);
        var name = AuditChange.Of(connection.Name, input.Name);
        var enabled = AuditChange.Of(connection.Enabled, input.Enabled);
        connection.Name = input.Name;
        connection.Enabled = input.Enabled;
        Guid? superseded = null;
        if (input.Credential is { } credential)
        {
            if (request.Check is null) throw new OperationFailure(FailureCode.Internal, "A new credential requires a forge check.");
            var bytes = adapters.Get(provider, kind).Encode(SourceValues.Credential(credential));
            try
            {
                if (connection.CredentialRef != Guid.Empty) superseded = connection.CredentialRef;
                connection.CredentialRef = secrets.AddTenant(connection.TenantId, ForgeCredentialKinds.SecretPurpose(kind), bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }

            connection.CredentialRotatedAt = now;
            connection.CredentialExpiresAt = null;
            connection.BudgetScope = request.Check.BudgetScope;
            if (request.Check.Resolution is { } resolution) connection.RevisionResolution = resolution;
            ForgeHealth.Succeeded(connection, now, request.Check);
        }

        var subject = AuditRef.ForgeConnection(connection.ForgeConnectionId, connection.Name);
        audit.Append(db, source, (input.ForgeConnectionId.HasValue
            ? AuditActions.ForgeConnectionChanged.For(subject, new() { Name = name, Enabled = enabled, CredentialReplaced = input.Credential is not null })
            : AuditActions.ForgeConnectionCreated.For(subject, new()
            {
                Provider = AuditNames.Of(connection.Provider), Origin = connection.ForgeOrigin, CredentialKind = AuditNames.Of(connection.CredentialKind)
            })).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        if (superseded is { } previous) await secrets.DeleteTenantAsync(previous, cancellationToken);
        await ForgeThrottles.RecordAsync(db, connection.BudgetScope, request.Limits, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ForgeConnectionReads.SnapshotAsync(db, adapters, sync, connection, now, cancellationToken);
    }
}

public sealed class ListForgeConnectionsHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, ForgeAdapters adapters,
    ForgeSyncOptions sync, TimeProvider time) : IOperationHandler<ListForgeConnectionsRequest, ListForgeConnectionsResponse>
{
    public async ValueTask<ListForgeConnectionsResponse> Handle(ListForgeConnectionsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connections = await db.ForgeConnections.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.ForgeConnectionId)
            .Take(ForgeConnectionChanges.MaximumConnections).ToArrayAsync(cancellationToken);
        return new() { Connections = Array.AsReadOnly(await ForgeConnectionReads.SnapshotsAsync(db, adapters, sync, connections, time.GetUtcNow(), cancellationToken)) };
    }
}

public sealed class GetForgeConnectionHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, ForgeAdapters adapters,
    ForgeSyncOptions sync, TimeProvider time) : IOperationHandler<GetForgeConnectionRequest, GetForgeConnectionResponse>
{
    public async ValueTask<GetForgeConnectionResponse> Handle(GetForgeConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionReads.ConnectionAsync(db, request.ForgeConnectionId, cancellationToken);
        return new() { Connection = await ForgeConnectionReads.SnapshotAsync(db, adapters, sync, connection, time.GetUtcNow(), cancellationToken) };
    }
}

public sealed class DeleteForgeConnectionHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, SecretStorage secrets,
    AuditLog audit, AuditSource source, PlatformEvents events) : IOperationHandler<DeleteForgeConnectionRequest, DeleteForgeConnectionResponse>
{
    public async ValueTask<DeleteForgeConnectionResponse> Handle(DeleteForgeConnectionRequest request, CancellationToken cancellationToken)
    {
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionReads.ConnectionAsync(db, request.ForgeConnectionId, cancellationToken);
        if (connection.Revision != request.ExpectedRevision) throw new OperationFailure(FailureCode.RevisionChanged, "The forge connection changed. Reload before deleting.");
        var rules = await db.DiscoveryRules.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId).Select(x => x.RuleId).ToArrayAsync(cancellationToken);
        var discoveryLinks = await db.DiscoveryLinks.Where(x => rules.Contains(x.RuleId)).ExecuteDeleteAsync(cancellationToken);
        var runs = await db.DiscoveryRuns.Where(x => rules.Contains(x.RuleId)).ExecuteDeleteAsync(cancellationToken)
            + await db.ChangeCheckRuns.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId).ExecuteDeleteAsync(cancellationToken);
        await db.DiscoveryRuleEntries.Where(x => rules.Contains(x.RuleId)).ExecuteDeleteAsync(cancellationToken);
        await db.DiscoveryRules.Where(x => rules.Contains(x.RuleId)).ExecuteDeleteAsync(cancellationToken);
        var linked = await db.RepositoryConnections.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId).Select(x => x.RepositoryId).ToArrayAsync(cancellationToken);
        var links = await db.RepositoryConnections.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId).ExecuteDeleteAsync(cancellationToken);
        await RepositoryForgePresence.UpdateAsync(db, events, authority.TenantId, linked, cancellationToken);
        await db.ForgeConnections.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId).ExecuteDeleteAsync(cancellationToken);
        await secrets.DeleteTenantAsync(connection.CredentialRef, cancellationToken);
        audit.Append(db, source, AuditActions.ForgeConnectionDeleted.For(AuditRef.ForgeConnection(connection.ForgeConnectionId, connection.Name)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { RemovedRuleCount = rules.Length, RemovedRunCount = runs, RemovedDiscoveryLinkCount = discoveryLinks, RemovedRepositoryLinkCount = links };
    }
}

internal static class ForgeConnectionChanges
{
    public const int MaximumConnections = 100;
    public static async Task<ForgeConnection?> CheckAsync(CorfedoDbContext db, SaveForgeConnectionRequest input, CancellationToken cancellationToken)
    {
        if (input.ForgeConnectionId is { } id)
        {
            var current = await ForgeConnectionReads.ConnectionAsync(db, id, cancellationToken);
            if (current.Revision != input.ExpectedRevision) throw new OperationFailure(FailureCode.RevisionChanged, "The forge connection changed. Reload before editing.");
            if (input.ForgeOrigin is not null && current.ForgeOrigin != input.ForgeOrigin || current.Provider != SourceValues.Provider(input.Provider)
                || current.CredentialKind != SourceValues.Kind(input.CredentialKind))
                throw new OperationFailure(FailureCode.InvalidArgument, "A forge connection's provider, origin and credential kind cannot change.");
            return current;
        }
        if (await db.ForgeConnections.CountAsync(cancellationToken) >= MaximumConnections)
            throw new OperationFailure(FailureCode.Conflict, "The tenant forge connection limit is reached.");
        return null;
    }
}
