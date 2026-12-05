using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Settings;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories;

/// <summary>A workspace's effective build inputs and their hash.</summary>
public sealed record WorkspaceBuildInputs
{
    public required bool MaskCredentials { get; init; }
    public required byte[] Hash { get; init; }
}

/// <summary>
/// The platform's build policy: constants of the running platform that every assignment sends. A repository's exclude and include
/// overrides apply on top of the default patterns; the engine has no defaults of its own.
/// </summary>
public sealed record BuildPolicy
{
    // The engine accepts 1 byte to 8 MiB per dependency manifest or lock file; the platform requests the engine maximum.
    public int MaxDependencyFileBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    /// Dropped: version control, third-party copies and tool or IDE state, and files that may hold credentials (masking replaces
    /// detected values, not whole state or archive files). Directories that commonly hold committed source (build, bin, out,
    /// target, coverage) stay indexed: a clean checkout has no build output. Binary content is excluded by detection, not by name.
    /// </summary>
    public IReadOnlyList<string> BaseExcludes { get; init; } =
    [
        .. new[]
        {
            ".git", "node_modules", "bower_components", "vendor", "dist", ".venv", "__pycache__", ".next", ".nuxt", ".gradle", ".m2",
            ".nuget", ".bundle", ".cache", ".vs", ".idea", "obj", ".yarn/releases", ".yarn/plugins"
        }.Select(x => $"**/{x}/**"),
        "**/*.tfstate", "**/*.har"
    ];

    /// <summary>
    /// Stored: the content is kept for reading and only the path is searched. Lockfiles (also parsed as dependency evidence),
    /// generated or minified output and data files, whose text would only add noise to search.
    /// </summary>
    public IReadOnlyList<string> StoredPatterns { get; init; } =
    [
        .. new[]
        {
            "yarn.lock", "package-lock.json", "pnpm-lock.yaml", "composer.lock", "Gemfile.lock", "poetry.lock",
            "Pipfile.lock", "go.sum", "Cargo.lock", "packages.lock.json", "npm-shrinkwrap.json", "bun.lock", "uv.lock",
            "*.min.js", "*.min.css", "*.bundle.js", "*.chunk.js", "*.chunk.css", "*.map", "*.Designer.cs", "*.generated.cs",
            "*.g.cs", "*.g.dart", "*.freezed.dart", "*.svg", "*.snap", "*.snapshot", "*.ambr", "*.pbxproj",
            "vocab.json", "tokenizer.json", "tokenizer_config.json", "merges.txt", "*.tiktoken", "*.csv", "*.tsv",
            "*.jsonl", "*.ndjson"
        }.Select(x => $"**/{x}")
    ];

    /// <summary>
    /// Dense text files are stored like <see cref="StoredPatterns"/>: at least <see cref="DenseMinFileBytes"/> long, with lines of at
    /// least <see cref="DenseLongLineBytes"/> making up at least <see cref="DenseLongLinePercent"/> of the bytes, or base64 runs of 100+
    /// characters making up at least <see cref="DenseEncodedPercent"/> (encoded fixtures, minified bundles under other names). Ordinary
    /// source with one long literal stays searched. An include override keeps a dense file searched; 0 turns a threshold off.
    /// </summary>
    public int DenseMinFileBytes { get; init; } = 32 * 1024;
    public int DenseLongLineBytes { get; init; } = 20_000;
    public int DenseLongLinePercent { get; init; } = 30;
    public int DenseEncodedPercent { get; init; } = 30;
}

/// <summary>
/// The hash of each build input scope, the build policy revision, the repository's current name and the targeted engine output revision,
/// compared with a build's recorded values by <c>BuildCommits.Matches</c>.
/// </summary>
public sealed record BuildInputHashes
{
    public required byte[] SettingsHash { get; init; }
    public required byte[] WorkspaceInputsHash { get; init; }
    public required byte[] PolicyHash { get; init; }
    public required int PolicyRevision { get; init; }
    public required string RepositoryName { get; init; }
    public required int OutputRevision { get; init; }
}

/// <summary>A repository's current build inputs: the hash of each scope and the values a build captures and sends.</summary>
public sealed record BuildInputValues
{
    public required BuildInputHashes Hashes { get; init; }
    public required CapturedIndexingSettings Captured { get; init; }
}

/// <summary>
/// The inputs that shape a build's output for its commit, per scope: the repository's index settings (hashed on the configuration row), the
/// workspace's effective values and the platform build policy (both computed when needed), the repository's name (the shard's module
/// records hold it) and the engine output revision builds target (<c>Indexing:Builds:OutputRevision</c>). Builds record each scope's hash,
/// the policy revision, the name, the output revision and the values sent; the ref selector selects commits and is not an input.
/// </summary>
public static class BuildInputs
{
    public static BuildPolicy Policy { get; } = new();
    public static byte[] PolicyHash { get; } = HashPolicy(Policy);

    /// <summary>
    /// The ordered identity of <see cref="Policy"/>: it rises with every change of <see cref="BuildPolicy"/>'s values or of how they are
    /// hashed. Releases running side by side compare it, since the hash has no order: a build at a newer policy revision than this
    /// release's was requested by a newer release and counts as matching.
    /// </summary>
    public const int PolicyRevision = 1;

    public static byte[] HashPolicy(BuildPolicy policy) => Hash(new PolicyFingerprint { Policy = policy });

    public static byte[] Settings(RepositoryIndexSettings settings) => Hash(new SettingsFingerprint { Settings = settings.Canonicalize() });

    /// <summary>The effective workspace inputs: masking is on when the installation forces it, otherwise the stored choice.</summary>
    public static WorkspaceBuildInputs Workspace(bool storedMaskCredentials, RepositoryOptions options)
    {
        var mask = options.CredentialMasking == CredentialMaskingCeiling.Always || storedMaskCredentials;
        return new() { MaskCredentials = mask, Hash = Hash(new WorkspaceFingerprint { MaskCredentials = mask }) };
    }

    public static async Task<WorkspaceBuildInputs> WorkspaceAsync(CorfedoDbContext db, RepositoryOptions options, Guid tenantId, CancellationToken cancellationToken) =>
        Workspace((await TenantSettingsSource.ReadAsync(db, tenantId, cancellationToken)).MaskCredentials, options);

    /// <summary>The current inputs of a repository named <paramref name="repositoryName"/> whose configuration has <paramref name="settingsHash"/>,
    /// for builds targeting <paramref name="outputRevision"/>.</summary>
    public static BuildInputHashes Hashes(byte[] settingsHash, string repositoryName, WorkspaceBuildInputs workspace, int outputRevision) =>
        new() { SettingsHash = settingsHash.ToArray(), WorkspaceInputsHash = workspace.Hash, PolicyHash = PolicyHash, PolicyRevision = PolicyRevision,
            RepositoryName = repositoryName, OutputRevision = outputRevision };

    /// <summary>The effective workspace inputs of every active workspace: a reviewed cross-tenant read for the rebuild reconciler.</summary>
    public static async Task<Dictionary<Guid, WorkspaceBuildInputs>> ActiveWorkspacesAsync(CorfedoDbContext db, RepositoryOptions options,
        CancellationToken cancellationToken)
    {
        var tenants = await db.AcrossTenants(db.Tenants).Where(x => x.State == TenantState.Active)
            .Select(x => x.TenantId).ToArrayAsync(cancellationToken);
        var settings = await TenantSettingsSource.ReadManyAsync(db, tenants, cancellationToken);
        return settings.ToDictionary(x => x.Key, x => Workspace(x.Value.MaskCredentials, options));
    }

    public static BuildInputValues For(RepositoryIndexConfiguration configuration, string repositoryName, WorkspaceBuildInputs workspace, int outputRevision)
    {
        var settings = configuration.Settings;
        return new()
        {
            Hashes = Hashes(configuration.SettingsHash, repositoryName, workspace, outputRevision),
            Captured = new()
            {
                BaseExcludes = [.. Policy.BaseExcludes], StoredPatterns = [.. Policy.StoredPatterns],
                ExcludeOverrides = [.. settings.ExcludeOverrides], IncludeOverrides = [.. settings.IncludeOverrides],
                MaxFileBytes = settings.MaxFileBytes, MaxPartitionBytes = settings.MaxPartitionBytes,
                IdentifierBudgetPerModule = settings.IdentifierBudgetPerModule, ImportBudgetPerModule = settings.ImportBudgetPerModule,
                DependenciesEnabled = settings.DependenciesEnabled, IncludeDependencyFiles = settings.IncludeDependencyFiles,
                MaskCredentials = workspace.MaskCredentials, MaxDependencyFileBytes = Policy.MaxDependencyFileBytes,
                DenseMinFileBytes = Policy.DenseMinFileBytes, DenseLongLineBytes = Policy.DenseLongLineBytes,
                DenseLongLinePercent = Policy.DenseLongLinePercent, DenseEncodedPercent = Policy.DenseEncodedPercent
            }
        };
    }

    private static byte[] Hash<T>(T fingerprint) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fingerprint));

    private sealed record SettingsFingerprint
    {
        public int Version { get; init; } = 1;
        public required RepositoryIndexSettings Settings { get; init; }
    }
    private sealed record WorkspaceFingerprint
    {
        public int Version { get; init; } = 1;
        public required bool MaskCredentials { get; init; }
    }
    private sealed record PolicyFingerprint
    {
        public int Version { get; init; } = 1;
        public required BuildPolicy Policy { get; init; }
    }
}
