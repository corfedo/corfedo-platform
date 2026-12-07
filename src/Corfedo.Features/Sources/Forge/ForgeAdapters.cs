using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

public abstract record ForgeCredential
{
    public override string ToString() => "ForgeCredential { [redacted] }";

    /// <summary>A budget scope for a provider identity: the origin, the kind of identity and its provider identifier.</summary>
    public static string BudgetScope(string origin, string identity, string id) => $"{origin} {identity}:{id}";

    /// <summary>A budget scope for a token whose account cannot be read: equal tokens share it. Only a truncated hash is kept.</summary>
    public static string TokenBudgetScope(string origin, string context, string token) =>
        BudgetScope(origin, "token", context + "/" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..32]);

    /// <summary>An access token usable as an HTTP header value and a Git password: printable ASCII within the engine's bound.</summary>
    public static bool ValidToken(string? token) => token is { Length: >= 1 and <= ForgeCloneCredential.MaximumPasswordLength } && token.All(c => c is > ' ' and <= '~');

    /// <summary>A stored credential of the given type, validated as at save.</summary>
    public static T Read<T>(ReadOnlySpan<byte> payload, Action<T> validate) where T : ForgeCredential
    {
        var credential = System.Text.Json.JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidOperationException("The forge credential is invalid.");
        validate(credential);
        return credential;
    }
}

public sealed record ForgeRepository
{
    public required string ExternalRepositoryId { get; init; }
    /// <summary>The provider's GraphQL global ID; null for forges without a GraphQL API.</summary>
    public string? ExternalGlobalId { get; init; }
    public required string Name { get; init; }
    public required string CloneUrl { get; init; }
    public required bool Archived { get; init; }
    public required bool Disabled { get; init; }
    public required bool Fork { get; init; }
    public required RepositoryVisibility Visibility { get; init; }
}
public sealed record ForgeRepositoryPage
{
    public required IReadOnlyList<ForgeRepository> Repositories { get; init; }
    public string? NextCursor { get; init; }
}
public sealed record ForgeRevision
{
    public required ForgeRepository Repository { get; init; }
    public required string Commit { get; init; }
}

/// <summary>What a worker needs to fetch a repository: the clone URL and, unless the clone is anonymous, a credential.</summary>
public sealed record ForgeCloneAccess
{
    public required ForgeRepository Repository { get; init; }
    public ForgeCloneCredential? Credential { get; init; }
    public override string ToString() => "ForgeCloneAccess { [redacted] }";

    /// <summary>Whether the engine accepts this access: a credential-free https clone URL, and credential values without control
    /// characters that remain valid for at least the margin. A credential without an expiry is bounded by the build lease.</summary>
    public bool Acceptable(DateTimeOffset now, TimeSpan margin) =>
        Uri.TryCreate(Repository.CloneUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
        && url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0
        && (Credential is null || Credential.Username.Length is >= 1 and <= ForgeCloneCredential.MaximumUsernameLength
            && Credential.Password.Length is >= 1 and <= ForgeCloneCredential.MaximumPasswordLength
            && !Credential.Username.Any(char.IsControl) && !Credential.Password.Any(char.IsControl)
            && (Credential.ExpiresAt is null || Credential.ExpiresAt > now + margin));
}

/// <summary>HTTP Basic credential for Git. The username is kind-specific and confidential; the password is the secret.</summary>
public sealed record ForgeCloneCredential
{
    public const int MaximumUsernameLength = 256;
    public const int MaximumPasswordLength = 4096;
    public required string Username { get; init; }
    public required string Password { get; init; }
    /// <summary>Expiry of a short-lived secret; null for a stored secret, which the build lease bounds instead.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    public override string ToString() => "ForgeCloneCredential { [redacted] }";
}

/// <summary>A successful credential check; failures are thrown as <see cref="ForgeFailure"/>.</summary>
public sealed record ForgeCheck
{
    public const int MaximumBudgetScopeLength = 600;
    /// <summary>The provider identity whose rate limits the credential spends: connections with equal scopes share one budget.</summary>
    public required string BudgetScope { get; init; }

    /// <summary>Expiry of the stored credential itself, when the forge reports one.</summary>
    public DateTimeOffset? CredentialExpiresAt { get; init; }

    /// <summary>How change checks resolve revisions, found by resolving one repository the credential reads; null when the kind has
    /// no GraphQL path or the credential reads no repository.</summary>
    public RevisionResolution? Resolution { get; init; }
}

[Flags]
public enum ForgeCapabilities
{
    None = 0,
    /// <summary>The kind can receive live change events from its forge.</summary>
    Webhooks = 1,
    /// <summary>The stored credential expires and must be rotated.</summary>
    ExpiringCredential = 2
}

/// <summary>A failed forge call with its classified category. Feature code records the category and reports <see cref="Failure"/>.</summary>
public sealed class ForgeFailure(ForgeErrorCategory category, OperationFailure failure) : Exception(failure.Message, failure)
{
    public ForgeErrorCategory Category { get; } = category;
    public OperationFailure Failure { get; } = failure;
    /// <summary>A NotFound answer to a lookup of the repository by its forge ID with a credential the forge accepted.</summary>
    public bool RepositoryMissing { get; init; }
    /// <summary>An InvalidResponse because the forge has no GraphQL endpoint or its schema rejects the resolution query.</summary>
    public bool QueryUnsupported { get; init; }

    /// <summary>The failure of a category with its standard message; provider details are never included.</summary>
    public static ForgeFailure Of(ForgeErrorCategory category) => new(category, category switch
    {
        ForgeErrorCategory.CredentialRejected => new(FailureCode.PermissionDenied, "The forge rejected the credential."),
        ForgeErrorCategory.CredentialExpired => new(FailureCode.PermissionDenied, "The forge credential has expired."),
        ForgeErrorCategory.InsufficientAccess => new(FailureCode.PermissionDenied, "The forge did not authorize this operation."),
        ForgeErrorCategory.NotFound => new(FailureCode.PermissionDenied, "The forge did not find the owner, installation or repository."),
        ForgeErrorCategory.RateLimited => new(FailureCode.Unavailable, "The forge rate limit is exhausted. Retry later."),
        ForgeErrorCategory.Unreachable => new(FailureCode.Unavailable, "The forge request was not completed."),
        _ => new(FailureCode.Unavailable, "The forge returned an invalid or unsupported response.")
    });
}

/// <summary>The outcome of looking up one named repository: the repository, or NotFound, InsufficientAccess or InvalidResponse.</summary>
public sealed record ForgeLookup
{
    public const int Parallelism = 4;
    public required string Name { get; init; }
    public ForgeRepository? Repository { get; init; }
    public ForgeErrorCategory? Failure { get; init; }

    /// <summary>
    /// Looks names up with bounded parallelism. Failures about one repository (missing, inaccessible or an unexpected response) become
    /// its outcome; failures of the credential, the limit or the transport propagate, as do cancellation and other errors. Each name after the first
    /// starts only while <paramref name="proceed"/> allows it and no earlier name was refused by the budget (<see cref="ForgeBudgetRefusal"/>);
    /// names before a refused one still start, so which names complete does not depend on when the refusal happened. Lookups in flight
    /// finish, and the result is the leading run of completed names, so a lookup that completed after an unstarted or refused one is
    /// discarded.
    /// </summary>
    public static async Task<IReadOnlyList<ForgeLookup>> RunAsync(IReadOnlyList<string> names, Func<bool> proceed,
        Func<string, CancellationToken, Task<ForgeRepository>> lookup, CancellationToken cancellationToken)
    {
        var results = new ForgeLookup?[names.Count];
        // The lowest index the budget refused; names after it do not start.
        var refused = int.MaxValue;
        await Parallel.ForEachAsync(Enumerable.Range(0, names.Count), new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                if (index > Volatile.Read(ref refused) || (index > 0 && !proceed())) return;
                try
                {
                    results[index] = new() { Name = names[index], Repository = await lookup(names[index], ct) };
                }
                catch (ForgeFailure error) when (error.Category is ForgeErrorCategory.NotFound or ForgeErrorCategory.InsufficientAccess
                    or ForgeErrorCategory.InvalidResponse)
                {
                    results[index] = new() { Name = names[index], Failure = error.Category };
                }
                catch (ForgeBudgetRefusal)
                {
                    for (var lowest = Volatile.Read(ref refused); index < lowest; lowest = Volatile.Read(ref refused))
                        if (Interlocked.CompareExchange(ref refused, index, lowest) == lowest) break;
                }
            });
        return [.. results.TakeWhile(x => x is not null).Select(x => x!)];
    }
}

/// <summary>A catalogued repository as adapters receive it: the stable external ID, the global ID that GraphQL batches address and
/// the current name, which some forges need to address the repository (Bitbucket looks repositories up within their workspace).</summary>
public sealed record ForgeRepositoryKey
{
    public required string ExternalRepositoryId { get; init; }
    public string? ExternalGlobalId { get; init; }
    public required string Name { get; init; }
    /// <summary>The stored visibility. GitHub App batches list private repositories in their token; a public one may be read without.</summary>
    public RepositoryVisibility Visibility { get; init; }
}

public sealed record ForgeRevisionRequest
{
    public required ForgeRepositoryKey Repository { get; init; }
    public required string Reference { get; init; }
}
/// <summary>One repository's outcome of a batch resolution: exactly one of a revision, disabled, empty or a failure category.</summary>
public sealed record ForgeRevisionResult
{
    public required ForgeRepositoryKey Repository { get; init; }
    public ForgeRevision? Revision { get; init; }
    public bool Disabled { get; init; }
    /// <summary>The repository has no commits yet.</summary>
    public bool Empty { get; init; }
    public ForgeErrorCategory? Failure { get; init; }
    /// <summary>With a NotFound failure: the forge found no repository with the forge ID, as opposed to a missing reference.</summary>
    public bool Missing { get; init; }
}

/// <summary>Provider-specific external work for one credential kind. Implementations never own a product database scope.</summary>
public interface IForgeAdapter
{
    ForgeCredentialKind Kind { get; }
    ForgeCapabilities Capabilities { get; }
    ForgeCredential Decode(ReadOnlySpan<byte> payload);
    byte[] Encode(ForgeCredential credential);
    Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken);
    /// <summary>The budget scope the credential spends when it follows from the credential alone; null when the provider identity
    /// must be read first, which <see cref="TestAsync"/> does.</summary>
    string? BudgetScope(string origin, ForgeCredential credential) => null;
    /// <summary>One page of repositories: the credential's own repositories without an owner, otherwise the owner's namespace as
    /// the credential sees it. The cursor is adapter-defined and continues the same listing.</summary>
    Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken);
    Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken);
    /// <summary>The commit of a reference. A repository without commits fails with <see cref="ForgeHttp.RepositoryEmpty"/> whatever the
    /// reference.</summary>
    Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves the reference of each repository, in order, with one result per repository: the revision (whose repository carries
    /// the current name), a disabled or empty repository or a failure category. Each repository after the first starts only while
    /// <paramref name="proceed"/> allows it, so the results may cover only the leading requests. Only a cancellation fails the whole
    /// batch. Selectors keep the meaning of <see cref="ResolveRevisionAsync"/>; a provider batch API may replace this only where it is
    /// proven to match. Adapters with a GraphQL batch resolve through REST when <paramref name="resolution"/> says so; the others
    /// always do.
    /// </summary>
    Task<IReadOnlyList<ForgeRevisionResult>> ResolveRevisionsAsync(string origin, ForgeCredential credential, IReadOnlyList<ForgeRevisionRequest> requests,
        RevisionResolution resolution, Func<bool> proceed, CancellationToken cancellationToken) =>
        ForgeRevisions.ResolveEachAsync(requests, proceed, (request, ct) => ResolveRevisionAsync(origin, credential, request.Repository, request.Reference, ct), cancellationToken);
    /// <summary>The full repository name of a pasted reference (name or URL on the origin); invalid input is an invalid argument.</summary>
    string ParseReference(string origin, string text);
    /// <summary>Repositories by full name, as returned by <see cref="ParseReference"/>, in the given order. A missing or inaccessible
    /// repository or an unexpected response about one is reported per name; any other failure fails the whole lookup. Names after the first
    /// start only while <paramref name="proceed"/> allows it (<see cref="ForgeLookup.RunAsync"/>), so the results may cover only the
    /// leading names.</summary>
    Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names, Func<bool> proceed,
        CancellationToken cancellationToken);
}

/// <summary>The outcome rules of <see cref="IForgeAdapter.ResolveRevisionsAsync"/>, shared by the per-repository loop and provider batches.</summary>
public static class ForgeRevisions
{
    /// <summary>A failure that fails every later call of the credential too: the rest of a batch reports it without calling.</summary>
    public static bool Stops(ForgeErrorCategory? category) =>
        category is ForgeErrorCategory.CredentialRejected or ForgeErrorCategory.CredentialExpired or ForgeErrorCategory.RateLimited;

    /// <summary>The validation codes GitHub and GitLab (both graphql-ruby) give a query naming a field, argument or type their schema
    /// lacks.</summary>
    private static readonly string[] SchemaErrors = ["undefinedField", "argumentNotAccepted", "undefinedType"];

    /// <summary>The failure of a forge without a GraphQL endpoint or whose schema rejects the resolution query.</summary>
    public static ForgeFailure QueryUnsupported() =>
        new(ForgeErrorCategory.InvalidResponse, ForgeFailure.Of(ForgeErrorCategory.InvalidResponse).Failure) { QueryUnsupported = true };

    /// <summary>Whether GraphQL errors are all schema validation errors, which a forge older than the query gives.</summary>
    public static bool Unsupported(System.Text.Json.JsonElement errors) =>
        errors.ValueKind == System.Text.Json.JsonValueKind.Array && errors.GetArrayLength() > 0 && errors.EnumerateArray().All(x =>
            x.TryGetProperty("extensions", out var extensions) && extensions.ValueKind == System.Text.Json.JsonValueKind.Object
            && extensions.TryGetProperty("code", out var code) && code.ValueKind == System.Text.Json.JsonValueKind.String && SchemaErrors.Contains(code.GetString()));

    /// <summary>
    /// The resolution path of a connection, found by resolving <c>HEAD</c> of one repository the credential reads with the provider
    /// batch: GraphQL when the forge answers the query with a valid outcome for it. A self-hosted forge without the endpoint or with
    /// an older schema resolves through REST. The cloud services run the current schema, so there the same answer, like any malformed
    /// one, fails the check. Null without a repository to resolve.
    /// </summary>
    public static async Task<RevisionResolution?> ProbeAsync(bool cloud, ForgeRepository? repository,
        Func<ForgeRevisionRequest, CancellationToken, Task<IReadOnlyList<ForgeRevisionResult>>> resolve, CancellationToken cancellationToken)
    {
        if (repository is null) return null;
        if (repository.ExternalGlobalId is null) throw ForgeHttp.InvalidResponse();
        var request = new ForgeRevisionRequest { Reference = "HEAD", Repository = new() { ExternalRepositoryId = repository.ExternalRepositoryId,
            ExternalGlobalId = repository.ExternalGlobalId, Name = repository.Name, Visibility = repository.Visibility } };
        try
        {
            if (await resolve(request, cancellationToken) is not [{ Failure: not ForgeErrorCategory.InvalidResponse }]) throw ForgeHttp.InvalidResponse();
            return RevisionResolution.GraphQL;
        }
        catch (ForgeFailure error) when (error.QueryUnsupported && !cloud)
        {
            return RevisionResolution.Rest;
        }
    }

    /// <summary>One repository's result of a single resolution: its revision, disabled, empty or the failure category. A budget
    /// refusal (<see cref="ForgeBudgetRefusal"/>) is not a result and propagates.</summary>
    public static async Task<ForgeRevisionResult> ResolveOneAsync(ForgeRevisionRequest request,
        Func<ForgeRevisionRequest, CancellationToken, Task<ForgeRevision>> resolve, CancellationToken cancellationToken)
    {
        try
        {
            return new() { Repository = request.Repository, Revision = await resolve(request, cancellationToken) };
        }
        catch (ForgeFailure error)
        {
            return new() { Repository = request.Repository, Failure = error.Category, Missing = error.RepositoryMissing };
        }
        catch (OperationFailure error) when (ForgeHttp.IsRepositoryDisabled(error))
        {
            return new() { Repository = request.Repository, Disabled = true };
        }
        catch (OperationFailure error) when (ForgeHttp.IsRepositoryEmpty(error))
        {
            return new() { Repository = request.Repository, Empty = true };
        }
        // A repository without the ref (no default branch, an unknown selector) or one that changed while it was resolved.
        catch (OperationFailure error) when (error.Code is FailureCode.Conflict or FailureCode.InvalidArgument)
        {
            return new() { Repository = request.Repository, Failure = ForgeErrorCategory.NotFound };
        }
    }

    /// <summary>Resolves each repository in turn, as <see cref="IForgeAdapter.ResolveRevisionsAsync"/> describes. A budget refusal
    /// ends the resolution like <paramref name="proceed"/> returning false: the leading results are returned.</summary>
    public static async Task<IReadOnlyList<ForgeRevisionResult>> ResolveEachAsync(IReadOnlyList<ForgeRevisionRequest> requests, Func<bool> proceed,
        Func<ForgeRevisionRequest, CancellationToken, Task<ForgeRevision>> resolve, CancellationToken cancellationToken)
    {
        var results = new List<ForgeRevisionResult>(requests.Count);
        ForgeErrorCategory? stopped = null;
        foreach (var request in requests)
        {
            if (results.Count > 0 && stopped is null && !proceed()) break;
            if (stopped is { } category)
            {
                results.Add(new() { Repository = request.Repository, Failure = category });
                continue;
            }
            ForgeRevisionResult result;
            try
            {
                result = await ResolveOneAsync(request, resolve, cancellationToken);
            }
            catch (ForgeBudgetRefusal)
            {
                break;
            }
            results.Add(result);
            if (Stops(result.Failure)) stopped = result.Failure;
        }
        return results;
    }

    /// <summary>
    /// Resolves the requests in provider batches of at most <paramref name="size"/>, as <see cref="IForgeAdapter.ResolveRevisionsAsync"/>
    /// describes. Each batch after the first starts only while <paramref name="proceed"/> allows it. A batch may return only its leading
    /// results, which ends the resolution; so does a budget refusal. A stopping failure is reported for every later request.
    /// </summary>
    public static async Task<IReadOnlyList<ForgeRevisionResult>> ResolveBatchesAsync(IReadOnlyList<ForgeRevisionRequest> requests, int size, Func<bool> proceed,
        Func<IReadOnlyList<ForgeRevisionRequest>, CancellationToken, Task<IReadOnlyList<ForgeRevisionResult>>> resolve, CancellationToken cancellationToken)
    {
        var results = new List<ForgeRevisionResult>(requests.Count);
        for (var offset = 0; offset < requests.Count; offset += size)
        {
            if (offset > 0 && !proceed()) break;
            var batch = requests.Skip(offset).Take(size).ToArray();
            IReadOnlyList<ForgeRevisionResult> resolved;
            try
            {
                resolved = await resolve(batch, cancellationToken);
            }
            catch (ForgeBudgetRefusal)
            {
                break;
            }
            results.AddRange(resolved);
            if (resolved.FirstOrDefault(x => Stops(x.Failure)) is { Failure: { } category })
            {
                results.AddRange(requests.Skip(results.Count).Select(x => new ForgeRevisionResult { Repository = x.Repository, Failure = category }));
                break;
            }
            if (resolved.Count < batch.Length) break;
        }
        return results;
    }

    /// <summary>
    /// Resolves the requests that carry a global ID in one provider batch and the others one by one, keeping the request order. A
    /// stopping failure of the batch is reported for the others without calling. A budget refusal of the batch resolves nothing
    /// more; the results are the leading ones.
    /// </summary>
    public static async Task<IReadOnlyList<ForgeRevisionResult>> ResolveAddressedAsync(IReadOnlyList<ForgeRevisionRequest> requests, Func<bool> proceed,
        Func<IReadOnlyList<ForgeRevisionRequest>, CancellationToken, Task<IReadOnlyList<ForgeRevisionResult>>> batch,
        Func<ForgeRevisionRequest, CancellationToken, Task<ForgeRevision>> resolve, CancellationToken cancellationToken)
    {
        var addressed = requests.Where(x => x.Repository.ExternalGlobalId is not null).ToArray();
        var results = new Dictionary<ForgeRevisionRequest, ForgeRevisionResult>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<ForgeRevisionResult> batched;
        try
        {
            batched = addressed.Length == 0 ? [] : await batch(addressed, cancellationToken);
        }
        catch (ForgeBudgetRefusal)
        {
            batched = [];
        }
        for (var index = 0; index < batched.Count; index++) results[addressed[index]] = batched[index];
        var stopped = batched.FirstOrDefault(x => Stops(x.Failure))?.Failure;
        var others = requests.Where(x => x.Repository.ExternalGlobalId is null).ToArray();
        var each = stopped is { } category ? [.. others.Select(x => new ForgeRevisionResult { Repository = x.Repository, Failure = category })]
            : others.Length == 0 || batched.Count < addressed.Length ? [] : await ResolveEachAsync(others, proceed, resolve, cancellationToken);
        for (var index = 0; index < each.Count; index++) results[others[index]] = each[index];
        return [.. requests.TakeWhile(results.ContainsKey).Select(x => results[x])];
    }
}

/// <summary>The providers and secret purpose of each credential kind. Nothing else names kinds.</summary>
public static class ForgeCredentialKinds
{
    public static IReadOnlyList<ForgeProvider> Providers(ForgeCredentialKind kind) => kind switch
    {
        ForgeCredentialKind.GitHubApp or ForgeCredentialKind.GitHubToken => [ForgeProvider.GitHub],
        ForgeCredentialKind.GitLabToken => [ForgeProvider.GitLab],
        ForgeCredentialKind.GiteaToken => [ForgeProvider.Gitea, ForgeProvider.Forgejo],
        ForgeCredentialKind.BitbucketCloudToken => [ForgeProvider.BitbucketCloud],
        ForgeCredentialKind.AzureDevOpsToken => [ForgeProvider.AzureDevOps],
        ForgeCredentialKind.GerritToken => [ForgeProvider.Gerrit],
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>The number of path segments an owner selector may have: GitLab nests groups, Azure DevOps names organization/project and
    /// a Gerrit owner is a project name prefix of any depth that the 256-character owner bound allows.</summary>
    public static int OwnerSegments(ForgeCredentialKind kind) => kind switch
    {
        ForgeCredentialKind.GitLabToken => 20,
        ForgeCredentialKind.AzureDevOpsToken => 2,
        ForgeCredentialKind.GerritToken => 128,
        _ => 1
    };

    /// <summary>The envelope purpose binds each stored credential to its kind.</summary>
    public static string SecretPurpose(ForgeCredentialKind kind) => kind switch
    {
        ForgeCredentialKind.GitHubApp => "forge.github-app",
        ForgeCredentialKind.GitHubToken => "forge.github-token",
        ForgeCredentialKind.GitLabToken => "forge.gitlab-token",
        ForgeCredentialKind.GiteaToken => "forge.gitea-token",
        ForgeCredentialKind.BitbucketCloudToken => "forge.bitbucket-cloud-token",
        ForgeCredentialKind.AzureDevOpsToken => "forge.azure-devops-token",
        ForgeCredentialKind.GerritToken => "forge.gerrit-token",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

public sealed class ForgeAdapters(IEnumerable<IForgeAdapter> adapters)
{
    private readonly IReadOnlyDictionary<ForgeCredentialKind, IForgeAdapter> _adapters = adapters.ToDictionary(x => x.Kind);

    /// <summary>The capabilities of a kind; none when this installation has no adapter for it.</summary>
    public ForgeCapabilities CapabilitiesOf(ForgeCredentialKind kind) => _adapters.TryGetValue(kind, out var adapter) ? adapter.Capabilities : ForgeCapabilities.None;

    /// <summary>The adapter of a connection's kind; the provider must be one the kind serves.</summary>
    public IForgeAdapter Get(ForgeProvider provider, ForgeCredentialKind kind) =>
        _adapters.TryGetValue(kind, out var adapter) && ForgeCredentialKinds.Providers(kind).Contains(provider) ? adapter
            : throw new OperationFailure(FailureCode.InvalidArgument, "This forge provider and credential kind are not enabled for this installation.");
}
