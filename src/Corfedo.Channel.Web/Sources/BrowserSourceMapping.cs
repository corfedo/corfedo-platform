using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;

namespace Corfedo.Channel.Web;

internal static class BrowserSourceMapping
{
    internal static BrowserForgeConnection Connection(ForgeConnectionSnapshot connection) => new()
    {
        ForgeConnectionId = connection.ForgeConnectionId, Provider = BrowserSearchMapping.As<BrowserForgeProvider>(connection.Provider),
        CredentialKind = BrowserSearchMapping.As<BrowserForgeCredentialKind>(connection.CredentialKind), Name = connection.Name,
        ForgeOrigin = connection.ForgeOrigin, Enabled = connection.Enabled, Revision = BrowserMapping.Revision(connection.Revision),
        Health = BrowserSearchMapping.As<BrowserForgeHealth>(connection.Health), LastCheckedAt = connection.LastCheckedAt,
        LastSucceededAt = connection.LastSucceededAt, LastErrorCategory = Category(connection.LastErrorCategory), LastErrorAt = connection.LastErrorAt,
        CredentialExpiresAt = connection.CredentialExpiresAt, CredentialRotatedAt = connection.CredentialRotatedAt,
        LiveSync = BrowserSearchMapping.As<BrowserForgeLiveSync>(connection.LiveSync), RepositoryCount = connection.RepositoryCount,
        LastDiscoveryAt = connection.LastDiscoveryAt, ChangeCheckMinutes = connection.ChangeCheckMinutes, DiscoveryMinutes = connection.DiscoveryMinutes,
        MinimumChangeCheckMinutes = connection.MinimumChangeCheckMinutes, MinimumDiscoveryMinutes = connection.MinimumDiscoveryMinutes,
        LastChangeCheckAt = connection.LastChangeCheckAt, NextChangeCheckAt = connection.NextChangeCheckAt, NextDiscoveryAt = connection.NextDiscoveryAt,
        RateLimitedUntil = connection.RateLimitedUntil
    };

    internal static SaveForgeConnectionRequest Save(Guid? connectionId, BrowserForgeConnectionSave request) => new()
    {
        ForgeConnectionId = connectionId, ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision),
        Provider = BrowserSearchMapping.Input<SourceProvider>(request.Provider), CredentialKind = BrowserSearchMapping.Input<SourceCredentialKind>(request.CredentialKind),
        Name = request.Name, ForgeOrigin = request.ForgeOrigin, Enabled = request.Enabled, Credential = Credential(request.Credential)
    };

    // Exactly one credential object is set; the contract checks that it matches the connection's credential kind.
    private static SourceCredentialInput? Credential(BrowserForgeCredential? credential)
    {
        if (credential is null) return null;
        if (new object?[] { credential.GitHubApp, credential.GitHubToken, credential.GitLabToken, credential.GiteaToken, credential.BitbucketCloudToken,
                credential.AzureDevOpsToken, credential.GerritToken }.Count(x => x is not null) != 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "Exactly one credential object, for the connection's credential kind, is required.");
        return credential switch
        {
            { GitHubApp: { } app } => new GitHubAppCredentialInput { AppId = Identifier(app.AppId), InstallationId = Identifier(app.InstallationId),
                PrivateKeyPem = app.PrivateKeyPem },
            { GitHubToken: { } token } => new GitHubTokenCredentialInput { Token = token.Token },
            { GitLabToken: { } token } => new GitLabTokenCredentialInput { Token = token.Token },
            { GiteaToken: { } token } => new GiteaTokenCredentialInput { Username = token.Username, Token = token.Token },
            { BitbucketCloudToken: { } token } => new BitbucketCloudTokenCredentialInput { Workspace = token.Workspace, Token = token.Token },
            { AzureDevOpsToken: { } token } => new AzureDevOpsTokenCredentialInput { Organization = token.Organization, Token = token.Token },
            { GerritToken: { } token } => new GerritTokenCredentialInput { Username = token.Username, Token = token.Token },
            _ => throw new OperationFailure(FailureCode.InvalidArgument, "A credential object for the connection's credential kind is required.")
        };
    }

    internal static BrowserForgeErrorCategory? Category(SourceErrorCategory? category) =>
        category is { } value ? BrowserSearchMapping.As<BrowserForgeErrorCategory>(value) : null;

    private static BrowserRepositoryBuild? CurrentBuild(RepositoryBuild? build) => build is null ? null : new()
    {
        State = BrowserSearchMapping.As<BrowserRepositoryBuildState>(build.State),
        Phase = build.Phase is { } phase ? BrowserSearchMapping.As<BrowserRepositoryIndexingPhase>(phase) : null
    };

    internal static BrowserRepositoryDirectoryEntry DirectoryEntry(RepositoryDirectoryEntry entry) => new()
    {
        RepositoryId = BrowserMapping.Revision(entry.RepositoryId), Name = entry.Name, Provider = entry.Provider, ForgeHost = entry.ForgeHost,
        CodeReadable = entry.CodeReadable, Status = BrowserSearchMapping.As<BrowserRepositoryStatus>(entry.Status),
        Build = CurrentBuild(entry.Build),
        PublishedBuildId = entry.PublishedBuildId, PublishedCommit = entry.PublishedCommit,
        PublishedCommitDate = entry.PublishedCommitDate, PublishedAt = entry.PublishedAt,
        LastCheckedAt = entry.LastCheckedAt, LastSeenCommit = entry.LastSeenCommit, LastCheckFailure = Category(entry.LastCheckFailure),
        LastCheckFailedAt = entry.LastCheckFailedAt, FailedAtLatestCommit = entry.FailedAtLatestCommit, GoneSince = entry.GoneSince,
        Archived = entry.Archived, Fork = entry.Fork, Public = entry.Public, IndexingEnabled = entry.IndexingEnabled
    };

    internal static BrowserRepository Repository(GetRepositoryResponse repository) => new()
    {
        RepositoryId = BrowserMapping.Revision(repository.RepositoryId), Provider = BrowserSearchMapping.As<BrowserForgeProvider>(repository.Provider),
        ForgeOrigin = repository.ForgeOrigin, Name = repository.Name, IndexingEnabled = repository.IndexingEnabled, Archived = repository.Archived,
        Fork = repository.Fork, Public = repository.Public, Revision = BrowserMapping.Revision(repository.Revision), WebUrl = repository.WebUrl,
        Status = BrowserSearchMapping.As<BrowserRepositoryStatus>(repository.Status),
        Build = CurrentBuild(repository.Build),
        PublishedBuildId = repository.PublishedBuildId, PublishedCommit = repository.PublishedCommit,
        PublishedCommitDate = repository.PublishedCommitDate, PublishedRef = repository.PublishedRef,
        PublishedAt = repository.PublishedAt,
        FileWebUrl = repository.FileWebUrl is { } url ? new() { File = url.File, Lines = url.Lines } : null,
        Permissions = PermissionNames.Of(repository.Permissions),
        LastCheckedAt = repository.LastCheckedAt, LastSeenCommit = repository.LastSeenCommit, LastCheckFailure = Category(repository.LastCheckFailure),
        LastCheckFailedAt = repository.LastCheckFailedAt, FailedAtLatestCommit = repository.FailedAtLatestCommit, GoneSince = repository.GoneSince
    };

    internal static BrowserDiscoveryRule Rule(DiscoveryRuleSnapshot rule) => new()
    {
        RuleId = rule.RuleId, Revision = BrowserMapping.Revision(rule.Revision), ForgeConnectionId = rule.ForgeConnectionId, Name = rule.Name,
        Owner = rule.Owner, IncludeArchived = rule.IncludeArchived, Enabled = rule.Enabled, ListedRepositories = rule.ListedRepositories,
        Include = rule.Include, Exclude = rule.Exclude, IndexAutomatically = rule.IndexAutomatically, NeverIndexedRepositories = rule.NeverIndexedRepositories
    };

    internal static BrowserSyncRun Run(SyncActivitySnapshot run) => new()
    {
        RunId = run.RunId, Kind = BrowserSearchMapping.As<BrowserSyncKind>(run.Kind), ForgeConnectionId = run.ForgeConnectionId, RuleId = run.RuleId,
        RuleName = run.RuleName, Trigger = BrowserSearchMapping.As<BrowserSyncTrigger>(run.Trigger), RequestedBy = run.RequestedBy,
        RequestedByName = run.RequestedByName, Status = BrowserSearchMapping.As<BrowserSyncStatus>(run.Status), StartedAt = run.StartedAt,
        CompletedAt = run.CompletedAt, FailureCategory = Category(run.FailureCategory), WaitingUntil = run.WaitingUntil,
        RepositoriesSeen = run.RepositoriesSeen, RepositoriesSelected = run.RepositoriesSelected, RepositoriesAdded = run.RepositoriesAdded,
        RepositoriesNoLongerMatched = run.RepositoriesNoLongerMatched, RepositoriesUnavailable = run.RepositoriesUnavailable,
        RepositoriesChecked = run.RepositoriesChecked, RepositoriesToCheck = run.RepositoriesToCheck, RepositoriesChanged = run.RepositoriesChanged,
        BuildsRequested = run.BuildsRequested, RepositoriesFailed = run.RepositoriesFailed
    };

    internal static BrowserIndexConfiguration Configuration(IndexConfigurationSnapshot configuration) => new()
    {
        RepositoryId = BrowserMapping.Revision(configuration.RepositoryId), Revision = BrowserMapping.Revision(configuration.Revision),
        RefSelector = configuration.RefSelector, Settings = Settings(configuration.Settings)
    };

    internal static BrowserIndexSettings Settings(RepositoryIndexSettings settings) => new()
    {
        ExcludeOverrides = settings.ExcludeOverrides, IncludeOverrides = settings.IncludeOverrides,
        MaxFileBytes = settings.MaxFileBytes, MaxPartitionBytes = settings.MaxPartitionBytes, IdentifierBudgetPerModule = settings.IdentifierBudgetPerModule,
        ImportBudgetPerModule = settings.ImportBudgetPerModule, DependenciesEnabled = settings.DependenciesEnabled,
        IncludeDependencyFiles = settings.IncludeDependencyFiles
    };

    internal static RepositoryIndexSettings Settings(BrowserIndexSettings settings) => new()
    {
        ExcludeOverrides = settings.ExcludeOverrides, IncludeOverrides = settings.IncludeOverrides,
        MaxFileBytes = settings.MaxFileBytes, MaxPartitionBytes = settings.MaxPartitionBytes, IdentifierBudgetPerModule = settings.IdentifierBudgetPerModule,
        ImportBudgetPerModule = settings.ImportBudgetPerModule, DependenciesEnabled = settings.DependenciesEnabled,
        IncludeDependencyFiles = settings.IncludeDependencyFiles
    };

    internal static BrowserIndexBuild Build(IndexBuildSnapshot build) => new()
    {
        BuildId = build.BuildId, RepositoryId = BrowserMapping.Revision(build.RepositoryId), ConfigurationRevision = BrowserMapping.Revision(build.ConfigurationRevision),
        PinnedCommit = build.PinnedCommit, Status = BrowserSearchMapping.As<BrowserIndexBuildStatus>(build.Status),
        CurrentAttemptNumber = build.CurrentAttemptNumber
    };

    internal static BrowserIndexBuildEntry Build(IndexBuildEntry build) => new()
    {
        BuildId = build.BuildId, Origin = BrowserSearchMapping.As<BrowserBuildOrigin>(build.Origin), RequestedBy = build.RequestedBy,
        RequestedByName = build.RequestedByName, RuleId = build.RuleId, RuleName = build.RuleName, ForgeConnectionId = build.ForgeConnectionId,
        ConnectionName = build.ConnectionName, RefSelector = build.RefSelector, PinnedCommit = build.PinnedCommit,
        Status = BrowserSearchMapping.As<BrowserIndexBuildStatus>(build.Status), Published = build.Published, RequestedAt = build.RequestedAt,
        StartedAt = build.StartedAt, FinishedAt = build.FinishedAt, ArtifactBytes = build.ArtifactBytes, Attempts = build.Attempts,
        Failure = build.Failure is { } failure ? BrowserSearchMapping.As<BrowserBuildFailureReason>(failure) : null,
        Diagnostics = build.Diagnostics.Select(x => new BrowserBuildDiagnostic { Code = x.Code, Message = x.Message, Path = x.Path }).ToArray()
    };

    internal static BrowserRepositoryConnection Connection(RepositoryConnectionEntry connection) => new()
    {
        ForgeConnectionId = connection.ForgeConnectionId, Name = connection.Name, Provider = BrowserSearchMapping.As<BrowserForgeProvider>(connection.Provider),
        Enabled = connection.Enabled, UsedForBuilds = connection.UsedForBuilds, MissingSince = connection.MissingSince
    };

    private static long Identifier(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
        ? id : throw new OperationFailure(FailureCode.InvalidArgument, "Forge identifiers are positive decimal numbers.");
}
