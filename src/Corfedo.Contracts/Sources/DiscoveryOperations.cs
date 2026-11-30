using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Sources;

/// <summary>
/// Creates or changes a rule. A namespace rule selects the connection's repositories, or with an owner that namespace (an
/// organization, group or user; nested groups and Azure DevOps organization/project are paths). A list rule names up to 1000
/// repositories by name or URL on the connection's origin; invalid lines are rejected with their line numbers. A namespace rule
/// may narrow its selection with include and exclude name patterns (repository globs).
/// </summary>
[Operation("catalog.discovery_rules.save", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SaveDiscoveryRuleRequest : IOperation<SaveDiscoveryRuleResponse>
{
    public const int MaximumListedRepositories = 1000;
    public const int MaximumRepositoryLength = 2048;
    public const int MaximumPatterns = 20;
    [Key(0)] public Guid? RuleId { get; init; }
    [Key(1)] public long ExpectedRevision { get; init; }
    [Key(2)] public required Guid ForgeConnectionId { get; init; }
    [Key(3)] public required string Name { get; init; }
    [Key(4)] public string? Owner { get; init; }
    [Key(5)] public bool IncludeArchived { get; init; }
    [Key(6)] public bool Enabled { get; init; } = true;
    /// <summary>The repositories of a list rule; null for a namespace rule. Exclusive with <see cref="Owner"/>.</summary>
    [Key(7)] public IReadOnlyList<string>? Repositories { get; init; }
    /// <summary>Repository globs a selected name must match one of; empty selects every name.</summary>
    [Key(8)] public IReadOnlyList<string>? Include { get; init; }
    /// <summary>Repository globs a selected name must match none of.</summary>
    [Key(9)] public IReadOnlyList<string>? Exclude { get; init; }
    /// <summary>Repositories the rule links get their first build without Index now, including those it already links.</summary>
    [Key(10)] public bool IndexAutomatically { get; init; }

    public void Validate() => _ = Canonicalize();
    public SaveDiscoveryRuleRequest Canonicalize()
    {
        if (RuleId == Guid.Empty || (RuleId.HasValue ? ExpectedRevision <= 0 : ExpectedRevision != 0)
            || ForgeConnectionId == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 200 || Name.Any(char.IsControl)
            || (Owner is not null && !ValidOwner(Owner)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A discovery rule requires a connection, name, matching revision and optional forge owner.");
        if (Repositories is not null && (Owner is not null || Repositories.Count is < 1 or > MaximumListedRepositories
            || Repositories.Any(x => x is null || x.Length > MaximumRepositoryLength || x.Any(char.IsControl) || x.Trim().Length == 0)))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "A list rule names 1–1000 repositories, one per line without control characters, and has no owner.");
        var include = Patterns(Include);
        var exclude = Patterns(Exclude);
        if (Repositories is not null && include.Length + exclude.Length > 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A list rule has no include or exclude patterns.");
        return this with { Name = Name.Trim(), Owner = Owner?.ToLowerInvariant(), Repositories = Repositories?.Select(x => x.Trim()).ToArray(),
            Include = include, Exclude = exclude };
    }

    // Trimmed, without blank entries or case-insensitive duplicates, in saved order.
    private static string[] Patterns(IReadOnlyList<string>? values)
    {
        if (values is null) return [];
        var patterns = values.Any(x => x is null) ? null
            : values.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (patterns is null || patterns.Length > MaximumPatterns || patterns.Any(x => x.Length > 256 || x.Any(char.IsControl)))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Include and exclude each take up to 20 patterns of 1–256 characters without control characters.");
        return patterns;
    }

    // Owner paths: letters, digits, '-', '_', '.' and spaces (Azure DevOps project names); segments are not empty, dot segments or
    // padded with spaces.
    private static bool ValidOwner(string owner) => owner.Length is >= 1 and <= 256
        && owner.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ' ')
        && owner.Split('/').All(part => part is not ("" or "." or "..") && part.Trim() == part);
}

[MessagePackObject]
public sealed record SaveDiscoveryRuleResponse
{
    [Key(0)] public required DiscoveryRuleSnapshot Rule { get; init; }
}

[MessagePackObject]
public sealed record DiscoveryRuleSnapshot
{
    [Key(0)] public required Guid RuleId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required Guid ForgeConnectionId { get; init; }
    [Key(3)] public required string Name { get; init; }
    [Key(4)] public string? Owner { get; init; }
    [Key(5)] public required bool IncludeArchived { get; init; }
    [Key(6)] public required bool Enabled { get; init; }
    /// <summary>The number of repositories a list rule names; null for a namespace rule.</summary>
    [Key(7)] public int? ListedRepositories { get; init; }
    [Key(8)] public required IReadOnlyList<string> Include { get; init; }
    [Key(9)] public required IReadOnlyList<string> Exclude { get; init; }
    [Key(10)] public required bool IndexAutomatically { get; init; }
    /// <summary>Linked repositories with indexing enabled and no build request that automatic indexing would build.</summary>
    [Key(11)] public required int NeverIndexedRepositories { get; init; }
}

[Operation("catalog.discovery_rules.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesRead)]
[MessagePackObject]
public sealed record ListDiscoveryRulesRequest : IOperation<ListDiscoveryRulesResponse>;
[MessagePackObject]
public sealed record ListDiscoveryRulesResponse
{
    [Key(0)] public required IReadOnlyList<DiscoveryRuleSnapshot> Rules { get; init; }
}

/// <summary>The latest outcome of a list rule entry. Added and AlreadyPresent mean the rule links the repository.</summary>
public enum DiscoveryEntryOutcome { Added, AlreadyPresent, NotFound, NoAccess, Excluded, InvalidResponse }

/// <summary>A list rule's repositories in their saved order with the outcome of the latest run that checked each.</summary>
[Operation("catalog.discovery_rules.entries", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesRead)]
[MessagePackObject]
public sealed record ListDiscoveryRuleEntriesRequest : IOperation<ListDiscoveryRuleEntriesResponse>
{
    [Key(0)] public required Guid RuleId { get; init; }
    public void Validate()
    {
        if (RuleId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A discovery rule is required.");
    }
}
[MessagePackObject]
public sealed record ListDiscoveryRuleEntriesResponse
{
    [Key(0)] public required IReadOnlyList<DiscoveryRuleEntrySnapshot> Entries { get; init; }
}
[MessagePackObject]
public sealed record DiscoveryRuleEntrySnapshot
{
    /// <summary>The full repository name parsed from the saved line.</summary>
    [Key(0)] public required string Repository { get; init; }
    /// <summary>Null until a run checks the entry.</summary>
    [Key(1)] public DiscoveryEntryOutcome? Outcome { get; init; }
    [Key(2)] public long? RepositoryId { get; init; }
    [Key(3)] public DateTimeOffset? CheckedAt { get; init; }
}

/// <summary>Deletes a rule with its runs and links; repositories and their connection links remain.</summary>
[Operation("catalog.discovery_rules.delete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DeleteDiscoveryRuleRequest : IOperation<DeleteDiscoveryRuleResponse>
{
    [Key(0)] public required Guid RuleId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        if (RuleId == Guid.Empty || ExpectedRevision <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A discovery rule and its expected revision are required.");
    }
}
[MessagePackObject]
public sealed record DeleteDiscoveryRuleResponse
{
    [Key(0)] public required int RemovedRunCount { get; init; }
    [Key(1)] public required int RemovedLinkCount { get; init; }
}

/// <summary>
/// Repositories an unsaved rule would select from the connection's first provider page. Nothing is stored; the forge outcome is
/// recorded as the connection's health.
/// </summary>
[Operation("catalog.discovery_rules.preview", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Steps)]
[MessagePackObject]
public sealed record PreviewDiscoveryRuleRequest : IOperation<PreviewDiscoveryRuleResponse>
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    [Key(1)] public string? Owner { get; init; }
    [Key(2)] public bool IncludeArchived { get; init; }
    [Key(3)] public IReadOnlyList<string>? Include { get; init; }
    [Key(4)] public IReadOnlyList<string>? Exclude { get; init; }
    public void Validate() => _ = Canonicalize();
    public PreviewDiscoveryRuleRequest Canonicalize()
    {
        var rule = new SaveDiscoveryRuleRequest { ForgeConnectionId = ForgeConnectionId, Name = "preview", Owner = Owner, IncludeArchived = IncludeArchived,
            Include = Include, Exclude = Exclude }.Canonicalize();
        return this with { Owner = rule.Owner, Include = rule.Include, Exclude = rule.Exclude };
    }
}
[MessagePackObject]
public sealed record PreviewDiscoveryRuleResponse
{
    [Key(0)] public required IReadOnlyList<DiscoveredRepositoryPreview> Repositories { get; init; }
    /// <summary>The provider has further pages that the preview did not read.</summary>
    [Key(1)] public required bool More { get; init; }
}
[MessagePackObject]
public sealed record DiscoveredRepositoryPreview
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required bool Archived { get; init; }
    [Key(2)] public required bool Fork { get; init; }
    [Key(3)] public required bool Public { get; init; }
}
