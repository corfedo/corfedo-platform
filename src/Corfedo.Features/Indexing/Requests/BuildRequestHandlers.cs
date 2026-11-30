using Corfedo.Contracts.Authorization;
using System.Data;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Repositories;
using Corfedo.Features.Sources.Connections;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Indexing.Requests;

public sealed class RequestIndexBuildHandler(OperationSteps steps, ForgeAdapters adapters, ForgeExecutionOptions execution)
    : IOperationHandler<RequestIndexBuildRequest, RequestIndexBuildResponse>
{
    public async ValueTask<RequestIndexBuildResponse> Handle(RequestIndexBuildRequest request, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(execution.OperationBudget);
        cancellationToken = budget.Token;
        var prepared = await steps.InvokeAsync(new PrepareIndexBuild { Input = request }, cancellationToken);
        if (prepared.Recorded is { } recorded) return new() { Build = recorded };
        ForgeRevision resolved;
        using var limits = ForgeLimitScope.Begin(prepared.Budget);
        try { resolved = await adapters.Get(prepared.Provider, prepared.Kind).ResolveRevisionAsync(prepared.Origin!, prepared.Credential!,
            new() { ExternalRepositoryId = prepared.ExternalRepositoryId!, ExternalGlobalId = prepared.ExternalGlobalId, Name = prepared.RepositoryName! }, prepared.RefSelector!, cancellationToken); }
        catch (ForgeFailure error)
        {
            await steps.InvokeAsync(new RecordIndexBuildForgeFailure { Input = request, ConnectionId = prepared.ConnectionId, Failure = error.Category,
                Limits = limits.Observations }, cancellationToken);
            throw error.Failure;
        }
        catch (ForgeBudgetRefusal)
        {
            await steps.InvokeAsync(new RecordIndexBuildForgeFailure { Input = request, ConnectionId = prepared.ConnectionId, Limits = limits.Observations },
                cancellationToken);
            throw ForgeThrottles.Refused();
        }
        return new() { Build = await steps.InvokeAsync(new CommitIndexBuild { Input = request, Prepared = prepared, Resolved = resolved,
            Limits = limits.Observations }, cancellationToken) };
    }
}

[Operation("indexing.builds.prepare_request", PlatformRole.Gateway)]
[RequiresRepository(RepositoryPermissions.IndexingWrite, Check = EntitlementCheck.Locked)]
public sealed record PrepareIndexBuild : IOperationStep<PreparedIndexBuild>
{
    public required RequestIndexBuildRequest Input { get; init; }
    [RepositoryTarget] public long RepositoryId => Input.RepositoryId;
    public void Validate() => Input.Validate();
}
public sealed record PreparedIndexBuild
{
    public IndexBuildSnapshot? Recorded { get; init; }
    public long RepositoryRevision { get; init; }
    public Guid ConnectionId { get; init; }
    public long ConnectionRevision { get; init; }
    public string? Origin { get; init; }
    public ForgeProvider Provider { get; init; }
    public ForgeCredentialKind Kind { get; init; }
    public string? ExternalRepositoryId { get; init; }
    public string? ExternalGlobalId { get; init; }
    public string? RepositoryName { get; init; }
    public string? RefSelector { get; init; }
    public string? SettingsHash { get; init; }
    public ForgeCredential? Credential { get; init; }
    /// <summary>The admission budget of the connection's scope, without a reserve.</summary>
    public ForgeBudget? Budget { get; init; }
    public override string ToString() => "PreparedIndexBuild { [redacted] }";
}
[Operation("indexing.builds.commit_request", PlatformRole.Gateway)]
[RequiresRepository(RepositoryPermissions.IndexingWrite, Check = EntitlementCheck.Locked)]
public sealed record CommitIndexBuild : IOperationStep<IndexBuildSnapshot>
{
    public required RequestIndexBuildRequest Input { get; init; }
    public required PreparedIndexBuild Prepared { get; init; }
    public required ForgeRevision Resolved { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
    [RepositoryTarget] public long RepositoryId => Input.RepositoryId;
    public void Validate() => Input.Validate();
}

/// <summary>Records the limit observations of a revision resolution that failed, and its failure as the connection's health; a request
/// the budget refused has no failure and records no health. The build request itself is not stored.</summary>
[Operation("indexing.builds.record_forge_failure", PlatformRole.Gateway)]
[RequiresRepository(RepositoryPermissions.IndexingWrite, Check = EntitlementCheck.Locked)]
public sealed record RecordIndexBuildForgeFailure : IOperationStep<Unit>
{
    public required RequestIndexBuildRequest Input { get; init; }
    public required Guid ConnectionId { get; init; }
    public ForgeErrorCategory? Failure { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
    [RepositoryTarget] public long RepositoryId => Input.RepositoryId;
    public void Validate() => Input.Validate();
}

public sealed class RecordIndexBuildForgeFailureHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, TimeProvider time)
    : IOperationHandler<RecordIndexBuildForgeFailure, Unit>
{
    public async ValueTask<Unit> Handle(RecordIndexBuildForgeFailure request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        await ForgeThrottles.RecordAsync(db, request.ConnectionId, request.Limits, cancellationToken);
        if (request.Failure is { } failure) await ForgeHealth.RecordAsync(db, request.ConnectionId, failure, time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return default;
    }
}

public sealed class PrepareIndexBuildHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, SecretStorage secrets, ForgeAdapters adapters,
    TimeProvider time)
    : IOperationHandler<PrepareIndexBuild, PreparedIndexBuild>
{
    public async ValueTask<PreparedIndexBuild> Handle(PrepareIndexBuild request, CancellationToken cancellationToken)
    {
        var input = request.Input;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        await RepositoryLock.AcquireAsync(db, invocation.TenantId, input.RepositoryId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var existing = await BuildRequests.RecordedAsync(db, input, cancellationToken);
        if (existing is not null) return new() { Recorded = BuildRequests.Snapshot(existing) };
        var repository = await db.Repositories.AsNoTracking().SingleAsync(x => x.RepositoryId == input.RepositoryId, cancellationToken);
        if (!repository.IndexingEnabled) throw new OperationFailure(FailureCode.Conflict, "Indexing is disabled for this repository.");
        var configuration = await BuildRequests.ConfigurationAsync(db, input, cancellationToken);
        var connection = await BuildRequests.ConnectionAsync(db, repository, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Conflict, "An eligible forge connection is required for indexing.");
        return new() { Budget = await ForgeThrottles.BudgetAsync(db, connection.BudgetScope, 0, time.GetUtcNow(), cancellationToken), RepositoryRevision = repository.Revision, ConnectionId = connection.ForgeConnectionId, ConnectionRevision = connection.Revision,
            Provider = connection.Provider, Kind = connection.CredentialKind, Origin = connection.ForgeOrigin, ExternalRepositoryId = repository.ExternalRepositoryId,
            ExternalGlobalId = repository.ExternalGlobalId, RepositoryName = repository.CurrentName, RefSelector = configuration.RefSelector, SettingsHash = Convert.ToHexStringLower(configuration.SettingsHash),
            Credential = await ForgeCredentialReader.ReadAsync(secrets, adapters.Get(connection.Provider, connection.CredentialKind), connection, cancellationToken) };
    }
}

public sealed class CommitIndexBuildHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, TimeProvider time,
    AuditLog audit, AuditSource source, RepositoryOptions options, EngineIndexingOptions engine, PlatformEvents events)
    : IOperationHandler<CommitIndexBuild, IndexBuildSnapshot>
{
    public async ValueTask<IndexBuildSnapshot> Handle(CommitIndexBuild request, CancellationToken cancellationToken)
    {
        var input = request.Input; var captured = request.Prepared; var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Build intent reads tenant access; the repository lock serializes its generation changes.
        await TenantAccessLock.AcquireSharedAsync(db, authority.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, authority.TenantId, input.RepositoryId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var existing = await BuildRequests.RecordedAsync(db, input, cancellationToken);
        if (existing is not null) return BuildRequests.Snapshot(existing);
        if (repository is null || !repository.IndexingEnabled || repository.Revision != captured.RepositoryRevision)
            throw new OperationFailure(FailureCode.Conflict, "Repository indexing authority changed. Retry the build request.");
        var configuration = await BuildRequests.ConfigurationAsync(db, input, cancellationToken);
        if (Convert.ToHexStringLower(configuration.SettingsHash) != captured.SettingsHash
            || !await (from link in db.RepositoryConnections
                join connection in db.ForgeConnections on new { link.TenantId, link.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
                where link.RepositoryId == input.RepositoryId && link.Eligible && connection.ForgeConnectionId == captured.ConnectionId
                    && connection.Enabled && connection.Revision == captured.ConnectionRevision
                select link).AnyAsync(cancellationToken))
            throw new OperationFailure(FailureCode.Conflict, "Build inputs or connection authority changed. Retry the build request.");
        // A build that is still pending or running at the same commit and inputs answers the request, so repeated requests do not restart
        // work in progress. The inputs carry the name the forge just reported: a build under an earlier name does not match, and the new
        // build records the rename.
        var inputs = BuildInputs.For(configuration, request.Resolved.Repository.Name,
            await BuildInputs.WorkspaceAsync(db, options, authority.TenantId, cancellationToken), engine.OutputRevision);
        var build = await BuildCommits.InProgressAsync(db, repository, inputs.Hashes, request.Resolved.Commit, cancellationToken)
            ?? await BuildCommits.CommitAsync(db, events, audit, source, time.GetUtcNow(), new()
            {
                Repository = repository, Configuration = configuration, Inputs = inputs, Source = new ResolvedCommit { Revision = request.Resolved }, IdempotencyKey = input.IdempotencyKey,
                Origin = IndexBuildOrigin.Manual, RequestedBy = authority.ActorId
            }, cancellationToken);
        // The connection row is written last, after the catalogue lock that a repository rename takes at save.
        await ForgeThrottles.RecordAsync(db, captured.ConnectionId, request.Limits, cancellationToken);
        await ForgeHealth.RecordAsync(db, captured.ConnectionId, null, time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return BuildRequests.Snapshot(build);
    }
}

public sealed class GetIndexBuildHandler(CorfedoDbContext db)
    : IOperationHandler<GetIndexBuildRequest, GetIndexBuildResponse>
{
    public async ValueTask<GetIndexBuildResponse> Handle(GetIndexBuildRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        return new() { Build = BuildRequests.Snapshot(await db.IndexBuilds.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == request.RepositoryId && x.BuildId == request.BuildId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The build is not available for this repository.")) };
    }
}

internal static class BuildRequests
{
    public static Task<ForgeConnection?> ConnectionAsync(CorfedoDbContext db, Repository repository, CancellationToken cancellationToken) =>
        (from link in db.RepositoryConnections join connection in db.ForgeConnections
            on new { link.TenantId, link.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
         where link.RepositoryId == repository.RepositoryId && link.Eligible && connection.Enabled
             && connection.Provider == repository.Provider && connection.ForgeOrigin == repository.ForgeOrigin
         orderby link.MissingSince != null, link.Priority, connection.ForgeConnectionId select connection).AsNoTracking().FirstOrDefaultAsync(cancellationToken);

    public static async Task<IndexBuild?> RecordedAsync(CorfedoDbContext db, RequestIndexBuildRequest input, CancellationToken cancellationToken)
    {
        var existing = await db.IndexBuilds.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == input.RepositoryId && x.RequestIdempotencyKey == input.IdempotencyKey, cancellationToken);
        if (existing is not null && existing.ConfigurationRevision != input.ExpectedConfigurationRevision)
            throw new OperationFailure(FailureCode.Conflict, "The idempotency key belongs to a build request with different inputs.");
        return existing;
    }
    public static async Task<RepositoryIndexConfiguration> ConfigurationAsync(CorfedoDbContext db, RequestIndexBuildRequest input, CancellationToken cancellationToken)
    {
        var configuration = await db.RepositoryIndexConfigurations.AsNoTracking().SingleAsync(x => x.RepositoryId == input.RepositoryId, cancellationToken);
        if (configuration.Revision != input.ExpectedConfigurationRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Index configuration changed. Reload before requesting a build.");
        return configuration;
    }
    public static IndexBuildSnapshot Snapshot(IndexBuild value) => new() { BuildId = value.BuildId, RepositoryId = value.RepositoryId, Generation = value.Generation,
        ConfigurationRevision = value.ConfigurationRevision, SettingsHash = Convert.ToHexStringLower(value.SettingsHash), PinnedCommit = value.PinnedCommit,
        Status = (BuildStatus)value.State, CurrentAttemptNumber = checked((int)value.CurrentAttemptNumber) };
}
