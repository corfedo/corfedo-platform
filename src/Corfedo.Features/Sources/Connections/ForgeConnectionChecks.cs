using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Sources.Connections;

public sealed class TestForgeConnectionHandler(OperationSteps steps, ForgeAdapters adapters, ForgeExecutionOptions execution)
    : IOperationHandler<TestForgeConnectionRequest, TestForgeConnectionResponse>
{
    public async ValueTask<TestForgeConnectionResponse> Handle(TestForgeConnectionRequest request, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(execution.OperationBudget);
        cancellationToken = budget.Token;
        var prepared = await steps.InvokeAsync(new PrepareForgeConnectionUse { ForgeConnectionId = request.ForgeConnectionId }, cancellationToken);
        ForgeCheck? check = null;
        ForgeErrorCategory? failure = null;
        // A test is a forge call like any other: the scope's budget admits it without a reserve, and a refusal records no health.
        using var limits = ForgeLimitScope.Begin(prepared.Budget);
        try
        {
            check = await adapters.Get(prepared.Provider, prepared.Kind).TestAsync(prepared.Origin, prepared.Credential, cancellationToken);
        }
        catch (ForgeFailure error)
        {
            failure = error.Category;
        }
        catch (ForgeBudgetRefusal)
        {
            await steps.InvokeAsync(new RecordForgeConnectionCheck { ForgeConnectionId = request.ForgeConnectionId, Refused = true, Limits = limits.Observations },
                cancellationToken);
            throw ForgeThrottles.Refused();
        }
        var connection = await steps.InvokeAsync(new RecordForgeConnectionCheck { ForgeConnectionId = request.ForgeConnectionId, Check = check,
            Failure = failure, Tested = true, Limits = limits.Observations }, cancellationToken);
        return new() { Succeeded = failure is null, ErrorCategory = failure is { } category ? SourceValues.Category(category) : null, Connection = connection };
    }
}

/// <summary>Reads a connection's credential for one forge call made outside the product transaction.</summary>
[Operation("catalog.forge_connections.prepare_use", PlatformRole.Gateway)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
public sealed record PrepareForgeConnectionUse : IOperationStep<PreparedForgeConnectionUse>
{
    public required Guid ForgeConnectionId { get; init; }
}
public sealed record PreparedForgeConnectionUse
{
    public required ForgeProvider Provider { get; init; }
    public required ForgeCredentialKind Kind { get; init; }
    public required string Origin { get; init; }
    public required ForgeCredential Credential { get; init; }
    /// <summary>The admission budget of the connection's scope, without a reserve.</summary>
    public required ForgeBudget Budget { get; init; }
    public override string ToString() => "PreparedForgeConnectionUse { [redacted] }";
}

/// <summary>Records the outcome of a forge call as the connection's health: a check on success, a failure category otherwise. A call
/// the budget refused records only its limit observations.</summary>
[Operation("catalog.forge_connections.record_check", PlatformRole.Gateway)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
public sealed record RecordForgeConnectionCheck : IOperationStep<ForgeConnectionSnapshot>
{
    public required Guid ForgeConnectionId { get; init; }
    public ForgeCheck? Check { get; init; }
    public ForgeErrorCategory? Failure { get; init; }
    /// <summary>The check is an explicit test, which is audited; checks made as part of another operation are not.</summary>
    public bool Tested { get; init; }
    /// <summary>The budget refused a forge request: neither health nor an audited test is recorded.</summary>
    public bool Refused { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
}

public sealed class PrepareForgeConnectionUseHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    SecretStorage secrets, ForgeAdapters adapters, TimeProvider time) : IOperationHandler<PrepareForgeConnectionUse, PreparedForgeConnectionUse>
{
    public async ValueTask<PreparedForgeConnectionUse> Handle(PrepareForgeConnectionUse request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionReads.ConnectionAsync(db, request.ForgeConnectionId, cancellationToken);
        var adapter = adapters.Get(connection.Provider, connection.CredentialKind);
        return new() { Provider = connection.Provider, Kind = connection.CredentialKind, Origin = connection.ForgeOrigin,
            Credential = await ForgeCredentialReader.ReadAsync(secrets, adapter, connection, cancellationToken),
            Budget = await ForgeThrottles.BudgetAsync(db, connection.BudgetScope, 0, time.GetUtcNow(), cancellationToken) };
    }
}

public sealed class RecordForgeConnectionCheckHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    ForgeAdapters adapters, ForgeSyncOptions sync, AuditLog audit, AuditSource source, TimeProvider time) : IOperationHandler<RecordForgeConnectionCheck, ForgeConnectionSnapshot>
{
    public async ValueTask<ForgeConnectionSnapshot> Handle(RecordForgeConnectionCheck request, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionReads.ConnectionAsync(db, request.ForgeConnectionId, cancellationToken);
        if (request.Failure is { } failure) ForgeHealth.Failed(connection, failure, now);
        else if (!request.Refused) ForgeHealth.Succeeded(connection, now, request.Check);
        // A successful credential check refreshes the provider identity whose limits the credential spends, and the resolution path
        // when it could probe one.
        if (request.Check is { } check)
        {
            connection.BudgetScope = check.BudgetScope;
            if (check.Resolution is { } resolution) connection.RevisionResolution = resolution;
        }
        await db.SaveChangesAsync(cancellationToken);
        await ForgeThrottles.RecordAsync(db, connection.BudgetScope, request.Limits, cancellationToken);
        if (request.Tested && !request.Refused)
            audit.Append(db, source, AuditActions.ForgeConnectionTested.For(AuditRef.ForgeConnection(connection.ForgeConnectionId, connection.Name)).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ForgeConnectionReads.SnapshotAsync(db, adapters, sync, connection, now, cancellationToken);
    }
}
