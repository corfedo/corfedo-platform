using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Ai.Spending;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Ai.Providers;

public sealed class ListAiProvidersHandler(CorfedoDbContext db) : IOperationHandler<ListAiProvidersRequest, ListAiProvidersResponse>
{
    public async ValueTask<ListAiProvidersResponse> Handle(ListAiProvidersRequest request, CancellationToken cancellationToken)
    {
        var connections = await db.AiProviderConnections.AsNoTracking().Where(x => !x.IsDeleted).OrderBy(x => x.Name).ToArrayAsync(cancellationToken);
        var prices = (await db.AiModelPrices.AsNoTracking().ToArrayAsync(cancellationToken)).ToLookup(x => x.ProviderConnectionId);
        var limits = (await db.AiModelLimits.AsNoTracking().ToArrayAsync(cancellationToken)).ToLookup(x => x.ProviderConnectionId);
        return new() { Providers = connections.Select(x => ProviderViews.Of(x, prices[x.ProviderConnectionId], limits[x.ProviderConnectionId])).ToArray() };
    }
}

public sealed class CreateAiProviderHandler(CorfedoDbContext db, ICurrentActor invocation, SecretStorage secrets, TimeProvider time, ProviderEgress egress,
    AuditLog audit, AuditSource source)
    : IOperationHandler<CreateAiProviderRequest, CreateAiProviderResponse>
{
    public async ValueTask<CreateAiProviderResponse> Handle(CreateAiProviderRequest request, CancellationToken cancellationToken)
    {
        var settings = ProviderContracts.Settings(request.Settings);
        var service = ProviderServices.Of(settings.Kind);
        var protocol = service.Protocol(request.Protocol is { } requested ? ProviderContracts.Protocol(requested) : null);
        var credential = ProviderContracts.Credential(request.Credential);
        service.RequireCredential(credential.Kind);
        ProviderEndpoints.RequireAllowed(settings, egress);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.AiProviderConnections.AnyAsync(x => x.Name == request.Name && !x.IsDeleted, cancellationToken))
            throw new OperationFailure(FailureCode.AlreadyExists, "A provider connection with this name exists.");
        var now = time.GetUtcNow();
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = invocation.TenantId, Name = request.Name, Settings = settings, Protocol = protocol,
            CredentialKind = credential.Kind, CredentialRef = ProviderCredentials.Add(secrets, invocation.TenantId, credential), CreatedAt = now
        };
        db.AiProviderConnections.Add(connection);
        audit.Append(db, source, AuditActions.AiProviderCreated.For(ProviderViews.Subject(connection)).WithTime(now));
        await ProviderViews.SaveAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Provider = ProviderViews.Of(connection, [], []) };
    }
}

public sealed class ChangeAiProviderHandler(CorfedoDbContext db, ICurrentActor invocation, SecretStorage secrets, TimeProvider time, ProviderEgress egress,
    AuditLog audit, AuditSource source)
    : IOperationHandler<ChangeAiProviderRequest, ChangeAiProviderResponse>
{
    public async ValueTask<ChangeAiProviderResponse> Handle(ChangeAiProviderRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var connection = await ProviderViews.LockAsync(db, invocation.TenantId, request.ProviderConnectionId, request.ExpectedRevision, cancellationToken);
        var settings = request.Settings is null ? connection.Settings : ProviderContracts.Settings(request.Settings);
        if (settings.Kind != connection.Kind) throw new OperationFailure(FailureCode.InvalidArgument, "The settings are for another provider.");
        var moved = settings != connection.Settings;
        if (moved) ProviderEndpoints.RequireAllowed(settings, egress);
        // A credential is only ever sent where it was entered for.
        if (moved && request.Credential is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Changing the provider's settings requires a new credential.");
        var credential = request.Credential is null ? null : ProviderContracts.Credential(request.Credential);
        if (credential is not null) ProviderServices.Of(connection.Kind).RequireCredential(credential.Kind);
        if (connection.Name != request.Name && await db.AiProviderConnections.AnyAsync(x => x.Name == request.Name && !x.IsDeleted, cancellationToken))
            throw new OperationFailure(FailureCode.AlreadyExists, "A provider connection with this name exists.");
        var now = time.GetUtcNow();
        var action = connection.Enabled == request.Enabled ? AuditActions.AiProviderChanged
            : request.Enabled ? AuditActions.AiProviderEnabled : AuditActions.AiProviderDisabled;
        var detail = new AiProviderChangedDetail
            { Name = AuditChange.Of(connection.Name, request.Name), SettingsChanged = moved, CredentialReplaced = credential is not null };
        var replaced = credential is null ? (Guid?)null : connection.CredentialRef;
        // A test result and model list belong to the settings and credential they were obtained with.
        if (moved || credential is not null) ProviderViews.ClearTest(connection);
        connection.Name = request.Name; connection.Enabled = request.Enabled;
        if (moved) connection.Settings = settings;
        if (credential is not null)
        {
            connection.CredentialKind = credential.Kind;
            connection.CredentialRef = ProviderCredentials.Add(secrets, invocation.TenantId, credential);
        }
        connection.Revision++;
        audit.Append(db, source, action.For(ProviderViews.Subject(connection), detail).WithTime(now));
        await ProviderViews.SaveAsync(db, cancellationToken);
        // The replaced credential is removed once nothing references it.
        if (replaced is { } secret) await secrets.DeleteTenantAsync(secret, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Provider = await ProviderViews.ViewAsync(db, connection, cancellationToken) };
    }
}

public sealed class TestAiProviderHandler(CorfedoDbContext db, ICurrentActor invocation, SecretEncryption encryption, TimeProvider time,
    ProviderEgress egress, ProviderHttp http, EntraTokens entra, GoogleTokens google)
    : IOperationHandler<TestAiProviderRequest, TestAiProviderResponse>
{
    public async ValueTask<TestAiProviderResponse> Handle(TestAiProviderRequest request, CancellationToken cancellationToken)
    {
        var (tested, credential) = await ProviderCredentials.ReadAsync(db, encryption, request.ProviderConnectionId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provider connection does not exist.");
        var endpoint = ProviderEndpoints.ModelList(tested.Settings, egress);
        using var client = http.Client(ProviderAuthentication.ForModelList(tested.Settings, credential, entra, google, time));
        var listing = await ProviderModelList.ListAsync(client, egress, ProviderServices.Of(tested.Kind).ModelList, tested.Protocol, endpoint, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var connection = await db.AiProviderConnections.FromSqlInterpolated(
                $"SELECT * FROM ai.provider_connections WHERE \"TenantId\" = {invocation.TenantId} AND \"ProviderConnectionId\" = {tested.ProviderConnectionId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        if (connection.IsDeleted || connection.Revision != tested.Revision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The provider connection changed while it was tested. Reload and test it again.");
        var now = time.GetUtcNow();
        connection.LastTestedAt = now;
        connection.LastTestFailure = listing.Failure;
        // A service that does not list its models keeps none, and the absent listing time says so.
        if (listing.Failure is null)
        {
            connection.Models = listing.Models; connection.ModelsListedAt = listing.Listed ? now : null; connection.ModelsTruncated = listing.Truncated;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Provider = await ProviderViews.ViewAsync(db, connection, cancellationToken) };
    }
}

public sealed class DeleteAiProviderHandler(CorfedoDbContext db, ICurrentActor invocation, SecretStorage secrets, AuditLog audit, AuditSource source)
    : IOperationHandler<DeleteAiProviderRequest, DeleteAiProviderResponse>
{
    public async ValueTask<DeleteAiProviderResponse> Handle(DeleteAiProviderRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var connection = await ProviderViews.LockAsync(db, invocation.TenantId, request.ProviderConnectionId, request.ExpectedRevision, cancellationToken);
        var profiles = await (from profile in db.AgentProfiles.AsNoTracking()
                              join version in db.AgentProfileVersions.AsNoTracking()
                                  on new { profile.TenantId, profile.ProfileId, Version = profile.CurrentVersion } equals new { version.TenantId, version.ProfileId, version.Version }
                              where !profile.IsDeleted && version.ProviderConnectionId == connection.ProviderConnectionId
                              orderby profile.Name
                              select profile.Name).ToArrayAsync(cancellationToken);
        if (profiles.Length != 0)
            throw new OperationFailure(FailureCode.Conflict,
                $"Profiles use this provider: {string.Join(", ", profiles)}. Move them to another provider or delete them first.");
        if (await db.AgentRuns.AnyAsync(x => x.ProviderConnectionId == connection.ProviderConnectionId && x.Outcome == null, cancellationToken))
            throw new OperationFailure(FailureCode.Conflict, "Runs that use this provider have not finished. Delete it when they finish.");
        var secret = connection.CredentialRef;
        await db.AiModelPrices.Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ExecuteDeleteAsync(cancellationToken);
        await db.AiModelLimits.Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ExecuteDeleteAsync(cancellationToken);
        connection.IsDeleted = true; connection.Enabled = false; connection.CredentialRef = null;
        ProviderViews.ClearTest(connection);
        connection.Revision++;
        audit.Append(db, source, AuditActions.AiProviderDeleted.For(ProviderViews.Subject(connection)));
        await db.SaveChangesAsync(cancellationToken);
        if (secret is { } removed) await secrets.DeleteTenantAsync(removed, cancellationToken);
        await ModelPricing.RequireAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ProviderConnectionId = connection.ProviderConnectionId };
    }
}

public sealed class SetAiProviderPricesHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiProviderPricesRequest, SetAiProviderPricesResponse>
{
    public async ValueTask<SetAiProviderPricesResponse> Handle(SetAiProviderPricesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var connection = await ProviderViews.LockAsync(db, invocation.TenantId, request.ProviderConnectionId, request.ExpectedRevision, cancellationToken);
        var prices = request.Prices.SelectMany(model => model.Tiers.Select(tier => new AiModelPrice
        {
            TenantId = connection.TenantId, ProviderConnectionId = connection.ProviderConnectionId, Model = model.Model,
            FromInputTokens = tier.FromInputTokens, InputPerMillion = tier.InputPerMillion, OutputPerMillion = tier.OutputPerMillion,
            CacheReadPerMillion = tier.CacheReadPerMillion, CacheWritePerMillion = tier.CacheWritePerMillion, ReasoningPerMillion = tier.ReasoningPerMillion
        })).ToArray();
        var current = await db.AiModelPrices.AsNoTracking().Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ToArrayAsync(cancellationToken);
        var detail = ProviderViews.ModelsChanged(current, prices, x => x.Model, x => (x.FromInputTokens, x.InputPerMillion, x.OutputPerMillion,
            x.CacheReadPerMillion, x.CacheWritePerMillion, x.ReasoningPerMillion));
        await db.AiModelPrices.Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ExecuteDeleteAsync(cancellationToken);
        db.AiModelPrices.AddRange(prices);
        connection.Revision++;
        audit.Append(db, source, AuditActions.AiProviderPricesChanged.For(ProviderViews.Subject(connection), detail));
        await db.SaveChangesAsync(cancellationToken);
        await ModelPricing.RequireAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Provider = await ProviderViews.ViewAsync(db, connection, cancellationToken) };
    }
}

public sealed class SetAiProviderModelLimitsHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiProviderModelLimitsRequest, SetAiProviderModelLimitsResponse>
{
    public async ValueTask<SetAiProviderModelLimitsResponse> Handle(SetAiProviderModelLimitsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var connection = await ProviderViews.LockAsync(db, invocation.TenantId, request.ProviderConnectionId, request.ExpectedRevision, cancellationToken);
        var limits = request.Limits.Select(model => new AiModelLimit
        {
            TenantId = connection.TenantId, ProviderConnectionId = connection.ProviderConnectionId, Model = model.Model, ContextWindow = model.ContextWindow,
            MaximumOutputTokens = model.MaximumOutputTokens, StructuredOutput = model.StructuredOutput
        }).ToArray();
        var current = await db.AiModelLimits.AsNoTracking().Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ToArrayAsync(cancellationToken);
        var detail = ProviderViews.ModelsChanged(current, limits, x => x.Model, x => (x.ContextWindow, x.MaximumOutputTokens, x.StructuredOutput));
        await db.AiModelLimits.Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ExecuteDeleteAsync(cancellationToken);
        db.AiModelLimits.AddRange(limits);
        connection.Revision++;
        audit.Append(db, source, AuditActions.AiProviderModelLimitsChanged.For(ProviderViews.Subject(connection), detail));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Provider = await ProviderViews.ViewAsync(db, connection, cancellationToken) };
    }
}

internal static class ProviderViews
{
    public static async Task<AiProviderConnection> LockAsync(CorfedoDbContext db, Guid tenantId, Guid id, long expectedRevision,
        CancellationToken cancellationToken)
    {
        var connection = await db.AiProviderConnections.FromSqlInterpolated(
            $"SELECT * FROM ai.provider_connections WHERE \"TenantId\" = {tenantId} AND \"ProviderConnectionId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provider connection does not exist.");
        if (connection.IsDeleted) throw new OperationFailure(FailureCode.NotFound, "The provider connection does not exist.");
        return connection.Revision == expectedRevision ? connection
            : throw new OperationFailure(FailureCode.RevisionChanged, "The provider connection changed. Reload before changing it.");
    }

    public static async Task SaveAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { throw new OperationFailure(FailureCode.AlreadyExists, "A provider connection with this name exists."); }
    }

    public static void ClearTest(AiProviderConnection connection)
    {
        connection.LastTestedAt = null; connection.LastTestFailure = null;
        connection.Models = []; connection.ModelsListedAt = null; connection.ModelsTruncated = false;
    }

    public static AuditRef Subject(AiProviderConnection connection) => AuditRef.AiProvider(connection.ProviderConnectionId, connection.Name);

    /// <summary>Counts the models a replacement adds, removes and keeps with different values; a model's rows compare in their value order.</summary>
    public static AiProviderModelsChangedDetail ModelsChanged<TRow, TValue>(IEnumerable<TRow> current, IEnumerable<TRow> next, Func<TRow, string> model,
        Func<TRow, TValue> value)
    {
        var before = current.GroupBy(model, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Select(value).Order().ToArray(), StringComparer.Ordinal);
        var after = next.GroupBy(model, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Select(value).Order().ToArray(), StringComparer.Ordinal);
        return new()
        {
            ModelsAdded = after.Keys.Count(x => !before.ContainsKey(x)), ModelsRemoved = before.Keys.Count(x => !after.ContainsKey(x)),
            ModelsChanged = after.Count(x => before.TryGetValue(x.Key, out var old) && !old.SequenceEqual(x.Value))
        };
    }

    public static async Task<AiProviderConnectionView> ViewAsync(CorfedoDbContext db, AiProviderConnection connection, CancellationToken cancellationToken)
    {
        var prices = await db.AiModelPrices.AsNoTracking().Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ToArrayAsync(cancellationToken);
        var limits = await db.AiModelLimits.AsNoTracking().Where(x => x.ProviderConnectionId == connection.ProviderConnectionId).ToArrayAsync(cancellationToken);
        return Of(connection, prices, limits);
    }

    public static AiProviderConnectionView Of(AiProviderConnection connection, IEnumerable<AiModelPrice> prices, IEnumerable<AiModelLimit> limits) => new()
    {
        ProviderConnectionId = connection.ProviderConnectionId, Name = connection.Name, Settings = ProviderContracts.Settings(connection.Settings),
        Protocol = ProviderContracts.Protocol(connection.Protocol), CredentialType = ProviderContracts.CredentialType(connection.CredentialKind),
        Enabled = connection.Enabled, Revision = connection.Revision,
        LastTest = connection.LastTestedAt is { } tested ? new() { TestedAt = tested, Failure = (AiProviderTestFailure?)connection.LastTestFailure } : null,
        Models = connection.Models, ModelsListedAt = connection.ModelsListedAt, ModelsTruncated = connection.ModelsTruncated,
        Prices = prices.GroupBy(x => x.Model, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal).Select(model => new AiModelPrices
        {
            Model = model.Key, Tiers = model.OrderBy(x => x.FromInputTokens).Select(x => new AiModelPriceTier
            {
                FromInputTokens = x.FromInputTokens, InputPerMillion = x.InputPerMillion, OutputPerMillion = x.OutputPerMillion,
                CacheReadPerMillion = x.CacheReadPerMillion, CacheWritePerMillion = x.CacheWritePerMillion, ReasoningPerMillion = x.ReasoningPerMillion
            }).ToArray()
        }).ToArray(),
        Limits = limits.OrderBy(x => x.Model, StringComparer.Ordinal).Select(x => new AiModelLimits
        {
            Model = x.Model, ContextWindow = x.ContextWindow, MaximumOutputTokens = x.MaximumOutputTokens, StructuredOutput = x.StructuredOutput
        }).ToArray()
    };
}
