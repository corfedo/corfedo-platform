using Corfedo.Contracts.Authorization;
using System.Data;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using System.Globalization;
using Corfedo.Features.Sources.Connections;
using Corfedo.Features.Sources.Sync;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Sources.Discovery;

public sealed class SaveDiscoveryRuleHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, ForgeAdapters adapters,
    AuditLog audit, AuditSource source, TimeProvider time) : IOperationHandler<SaveDiscoveryRuleRequest, SaveDiscoveryRuleResponse>
{
    public async ValueTask<SaveDiscoveryRuleResponse> Handle(SaveDiscoveryRuleRequest request, CancellationToken cancellationToken)
    {
        var input = request.Canonicalize();
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await db.ForgeConnections.AsNoTracking().SingleOrDefaultAsync(x => x.ForgeConnectionId == input.ForgeConnectionId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The forge connection is not available in this tenant.");
        if (input.Owner is { } owner && owner.Split('/').Length > ForgeCredentialKinds.OwnerSegments(connection.CredentialKind))
            throw new OperationFailure(FailureCode.InvalidArgument, "The owner has more path segments than this forge supports.");
        _ = new DiscoveryPatterns(input.Include!, input.Exclude!); // Compiling rejects invalid escapes.
        var names = input.Repositories is { } lines ? DiscoveryRuleEntries.Parse(adapters.Get(connection.Provider, connection.CredentialKind),
            connection.ForgeOrigin, lines) : null;
        DiscoveryRule rule;
        if (input.RuleId is { } id)
        {
            rule = await db.DiscoveryRules.SingleOrDefaultAsync(x => x.RuleId == id, cancellationToken)
                ?? throw new OperationFailure(FailureCode.PermissionDenied, "The discovery rule is not available in this tenant.");
            if (rule.Revision != input.ExpectedRevision) throw new OperationFailure(FailureCode.RevisionChanged, "The discovery rule changed. Reload before editing.");
            if (rule.ForgeConnectionId != input.ForgeConnectionId)
                throw new OperationFailure(FailureCode.InvalidArgument, "A discovery rule's connection cannot change.");
            rule.Revision = checked(rule.Revision + 1);
        }
        else
        {
            if (await db.DiscoveryRules.CountAsync(cancellationToken) >= 100)
                throw new OperationFailure(FailureCode.Conflict, "The tenant discovery rule limit is reached.");
            rule = new() { RuleId = Guid.NewGuid(), TenantId = authority.TenantId, ForgeConnectionId = input.ForgeConnectionId };
            db.DiscoveryRules.Add(rule);
        }

        var subject = AuditRef.DiscoveryRule(rule.RuleId, input.Name);
        var entry = input.RuleId.HasValue
            ? AuditActions.DiscoveryRuleChanged.For(subject, new()
            {
                Name = AuditChange.Of(rule.Name, input.Name), Owner = AuditChange.Of(rule.Owner, input.Owner), Enabled = AuditChange.Of(rule.Enabled, input.Enabled),
                IncludeArchived = AuditChange.Of(rule.IncludeArchived, input.IncludeArchived),
                IndexAutomatically = AuditChange.Of(rule.IndexAutomatically, input.IndexAutomatically),
                IncludeChanged = !rule.Include.SequenceEqual(input.Include!), ExcludeChanged = !rule.Exclude.SequenceEqual(input.Exclude!),
                ListSize = AuditChange.Of(rule.ListSize, names?.Length)
            })
            : AuditActions.DiscoveryRuleCreated.For(subject, new()
            {
                Owner = input.Owner, Enabled = input.Enabled, IncludeArchived = input.IncludeArchived, IndexAutomatically = input.IndexAutomatically,
                IncludePatterns = input.Include!.Count, ExcludePatterns = input.Exclude!.Count, ListSize = names?.Length
            });
        rule.Name = input.Name;
        rule.Owner = input.Owner;
        rule.IncludeArchived = input.IncludeArchived;
        rule.Enabled = input.Enabled;
        rule.Include = [.. input.Include!];
        rule.Exclude = [.. input.Exclude!];
        var automatic = input.IndexAutomatically && !rule.IndexAutomatically;
        rule.IndexAutomatically = input.IndexAutomatically;
        // A list is replaced as a whole; entry outcomes start again with the next run.
        if (input.RuleId.HasValue) await db.DiscoveryRuleEntries.Where(x => x.RuleId == rule.RuleId).ExecuteDeleteAsync(cancellationToken);
        rule.ListSize = names?.Length;
        if (names is not null)
            db.DiscoveryRuleEntries.AddRange(names.Select((name, position) => new DiscoveryRuleEntry { TenantId = authority.TenantId, RuleId = rule.RuleId,
                Position = position, Name = name }));
        audit.Append(db, source, entry);
        await db.SaveChangesAsync(cancellationToken);
        // Turning automatic indexing on applies to the repositories the rule already links: a change check gives them their first build.
        var snapshot = await DiscoveryValues.SnapshotAsync(db, rule, cancellationToken);
        if (automatic && rule.Enabled && connection.Enabled && snapshot.NeverIndexedRepositories > 0)
        {
            var tracked = await db.ForgeConnections.SingleAsync(x => x.ForgeConnectionId == connection.ForgeConnectionId, cancellationToken);
            (await SyncRuns.RequestCheckAsync(db, tracked, authority.ActorId, SourceValues.Now(time), cancellationToken)).NotBefore = null;
            tracked.SyncNotBefore = null;
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new() { Rule = snapshot };
    }
}

public sealed class ListDiscoveryRulesHandler(CorfedoDbContext db)
    : IOperationHandler<ListDiscoveryRulesRequest, ListDiscoveryRulesResponse>
{
    public async ValueTask<ListDiscoveryRulesResponse> Handle(ListDiscoveryRulesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var rows = await db.DiscoveryRules.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.RuleId).Take(100).ToArrayAsync(cancellationToken);
        var rules = new List<DiscoveryRuleSnapshot>(rows.Length);
        foreach (var row in rows) rules.Add(await DiscoveryValues.SnapshotAsync(db, row, cancellationToken));
        return new() { Rules = rules.AsReadOnly() };
    }
}

public sealed class DeleteDiscoveryRuleHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, AuditLog audit,
    AuditSource source)
    : IOperationHandler<DeleteDiscoveryRuleRequest, DeleteDiscoveryRuleResponse>
{
    public async ValueTask<DeleteDiscoveryRuleResponse> Handle(DeleteDiscoveryRuleRequest request, CancellationToken cancellationToken)
    {
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var rule = await db.DiscoveryRules.SingleOrDefaultAsync(x => x.RuleId == request.RuleId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The discovery rule is not available in this tenant.");
        if (rule.Revision != request.ExpectedRevision) throw new OperationFailure(FailureCode.RevisionChanged, "The discovery rule changed. Reload before deleting.");
        var links = await db.DiscoveryLinks.Where(x => x.RuleId == rule.RuleId).ExecuteDeleteAsync(cancellationToken);
        var runs = await db.DiscoveryRuns.Where(x => x.RuleId == rule.RuleId).ExecuteDeleteAsync(cancellationToken);
        await db.DiscoveryRuleEntries.Where(x => x.RuleId == rule.RuleId).ExecuteDeleteAsync(cancellationToken);
        await db.DiscoveryRules.Where(x => x.RuleId == rule.RuleId).ExecuteDeleteAsync(cancellationToken);
        audit.Append(db, source, AuditActions.DiscoveryRuleDeleted.For(AuditRef.DiscoveryRule(rule.RuleId, rule.Name)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { RemovedRunCount = runs, RemovedLinkCount = links };
    }
}

public sealed class PreviewDiscoveryRuleHandler(OperationSteps steps, ForgeAdapters adapters, ForgeExecutionOptions execution)
    : IOperationHandler<PreviewDiscoveryRuleRequest, PreviewDiscoveryRuleResponse>
{
    public async ValueTask<PreviewDiscoveryRuleResponse> Handle(PreviewDiscoveryRuleRequest request, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(execution.OperationBudget);
        cancellationToken = budget.Token;
        var input = request.Canonicalize();
        var patterns = new DiscoveryPatterns(input.Include!, input.Exclude!);
        var prepared = await steps.InvokeAsync(new PrepareForgeConnectionUse { ForgeConnectionId = input.ForgeConnectionId }, cancellationToken);
        ForgeRepositoryPage page;
        using var limits = ForgeLimitScope.Begin(prepared.Budget);
        if (input.Owner is { } owner && owner.Split('/').Length > ForgeCredentialKinds.OwnerSegments(prepared.Kind))
            throw new OperationFailure(FailureCode.InvalidArgument, "The owner has more path segments than this forge supports.");
        try
        {
            page = await adapters.Get(prepared.Provider, prepared.Kind).DiscoverAsync(prepared.Origin, prepared.Credential, input.Owner, null, cancellationToken);
        }
        catch (ForgeFailure error)
        {
            await steps.InvokeAsync(new RecordForgeConnectionCheck { ForgeConnectionId = input.ForgeConnectionId, Failure = error.Category,
                Limits = limits.Observations }, cancellationToken);
            throw error.Failure;
        }
        catch (ForgeBudgetRefusal)
        {
            await steps.InvokeAsync(new RecordForgeConnectionCheck { ForgeConnectionId = input.ForgeConnectionId, Refused = true,
                Limits = limits.Observations }, cancellationToken);
            throw ForgeThrottles.Refused();
        }
        await steps.InvokeAsync(new RecordForgeConnectionCheck { ForgeConnectionId = input.ForgeConnectionId, Limits = limits.Observations }, cancellationToken);
        return new() { More = page.NextCursor is not null, Repositories = Array.AsReadOnly(page.Repositories
            .Where(x => DiscoveryPages.Selects(x, input.Owner, input.IncludeArchived, patterns))
            .Select(x => new DiscoveredRepositoryPreview { Name = x.Name, Archived = x.Archived, Fork = x.Fork, Public = x.Visibility == RepositoryVisibility.Public })
            .ToArray()) };
    }
}

public sealed class ListDiscoveryRuleEntriesHandler(CorfedoDbContext db)
    : IOperationHandler<ListDiscoveryRuleEntriesRequest, ListDiscoveryRuleEntriesResponse>
{
    public async ValueTask<ListDiscoveryRuleEntriesResponse> Handle(ListDiscoveryRuleEntriesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (!await db.DiscoveryRules.AnyAsync(x => x.RuleId == request.RuleId, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "The discovery rule is not available in this tenant.");
        var entries = await db.DiscoveryRuleEntries.AsNoTracking().Where(x => x.RuleId == request.RuleId).OrderBy(x => x.Position).ToArrayAsync(cancellationToken);
        return new() { Entries = Array.AsReadOnly(entries.Select(x => new DiscoveryRuleEntrySnapshot { Repository = x.Name,
            Outcome = x.Outcome is { } outcome ? (DiscoveryEntryOutcome)outcome : null, RepositoryId = x.RepositoryId, CheckedAt = x.CheckedAt }).ToArray()) };
    }
}

internal static class DiscoveryRuleEntries
{
    /// <summary>The full names of a list rule's lines, without duplicates; all invalid lines are reported with their line numbers.</summary>
    public static string[] Parse(IForgeAdapter adapter, string origin, IReadOnlyList<string> lines)
    {
        var names = new List<string>(lines.Count);
        var invalid = new List<int>();
        for (var index = 0; index < lines.Count; index++)
        {
            try
            {
                names.Add(adapter.ParseReference(origin, lines[index]));
            }
            catch (OperationFailure error) when (error.Code == FailureCode.InvalidArgument)
            {
                invalid.Add(index + 1);
            }
        }
        if (invalid.Count > 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "These lines are not repository names or URLs on this connection's origin: "
                + string.Join(", ", invalid.Take(50).Select(x => x.ToString(CultureInfo.InvariantCulture))) + (invalid.Count > 50 ? ", …" : "") + ".");
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

internal static class DiscoveryValues
{
    public static async Task<DiscoveryRuleSnapshot> SnapshotAsync(CorfedoDbContext db, DiscoveryRule value, CancellationToken cancellationToken) => new()
    {
        RuleId = value.RuleId, Revision = value.Revision, ForgeConnectionId = value.ForgeConnectionId, Name = value.Name, Owner = value.Owner,
        IncludeArchived = value.IncludeArchived, Enabled = value.Enabled, ListedRepositories = value.ListSize, Include = Array.AsReadOnly(value.Include),
        Exclude = Array.AsReadOnly(value.Exclude), IndexAutomatically = value.IndexAutomatically,
        NeverIndexedRepositories = await SyncCandidates.NeverIndexedAsync(db, value, cancellationToken)
    };
}
