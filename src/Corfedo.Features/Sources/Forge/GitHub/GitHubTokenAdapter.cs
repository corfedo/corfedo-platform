using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>A fine-grained or classic personal access token.</summary>
public sealed record GitHubTokenCredential : ForgeCredential
{
    public required string Token { get; init; }
    public override string ToString() => "GitHubTokenCredential { [redacted] }";
    public void Validate()
    {
        if (!ValidToken(Token)) throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub token of printable characters is required.");
    }
}

/// <summary>Personal access tokens. The REST API takes the token as a bearer token; Git ignores the username for tokens.</summary>
public sealed class GitHubTokenAdapter(GitHubForgeClient client) : IForgeAdapter
{
    public ForgeCredentialKind Kind => ForgeCredentialKind.GitHubToken;
    public ForgeCapabilities Capabilities => ForgeCapabilities.ExpiringCredential;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) => ForgeCredential.Read<GitHubTokenCredential>(payload, x => x.Validate());
    public byte[] Encode(ForgeCredential credential) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Token(credential));

    // GitHub reports the expiry of an expiring token on every authenticated response; tokens without expiry have no header.
    // Primary rate limits apply per user, so the budget scope is the token's account. The resolution path is probed with the first
    // repository of the token's own listing.
    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        var token = Token(credential).Token;
        var user = await client.UserAsync(origin, token, cancellationToken);
        var first = (await client.ListAsync(origin, token, GitHubListing.Authenticated, null, 1, cancellationToken)).Repositories.FirstOrDefault();
        var resolution = await ForgeRevisions.ProbeAsync(ForgeOrigins.Cloud(ForgeProvider.GitHub, origin), first is null ? null : GitHubForgeClient.Map(first),
            (request, ct) => client.ResolveRevisionsAsync(origin, token, [request], ct), cancellationToken);
        return new() { CredentialExpiresAt = user.TokenExpiresAt, Resolution = resolution,
            BudgetScope = ForgeCredential.BudgetScope(origin, "github-user", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
    }

    public Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var token = Token(credential).Token;
        return client.DiscoverAsync(origin, token, owner, cursor, GitHubListing.Authenticated,
            async ct => (await client.UserAsync(origin, token, ct)).Login, cancellationToken);
    }
    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        var result = await client.ResolveRevisionAsync(origin, Token(credential).Token,
            GitHubForgeClient.RepositoryId(repository.ExternalRepositoryId), reference, cancellationToken);
        return new() { Repository = GitHubForgeClient.Map(result.Repository), Commit = result.Commit };
    }
    /// <summary>GraphQL batches of <see cref="GitHubForgeClient.GraphQLBatchSize"/>; a repository without a global ID is resolved alone. A
    /// forge without a usable GraphQL API resolves every repository alone.</summary>
    public Task<IReadOnlyList<ForgeRevisionResult>> ResolveRevisionsAsync(string origin, ForgeCredential credential, IReadOnlyList<ForgeRevisionRequest> requests,
        RevisionResolution resolution, Func<bool> proceed, CancellationToken cancellationToken)
    {
        if (resolution == RevisionResolution.Rest)
            return ForgeRevisions.ResolveEachAsync(requests, proceed,
                (request, ct) => ResolveRevisionAsync(origin, credential, request.Repository, request.Reference, ct), cancellationToken);
        var token = Token(credential).Token;
        return ForgeRevisions.ResolveBatchesAsync(requests, GitHubForgeClient.GraphQLBatchSize, proceed, (batch, ct) => ForgeRevisions.ResolveAddressedAsync(batch, proceed,
            async (addressed, ct) =>
            {
                try
                {
                    return await client.ResolveRevisionsAsync(origin, token, addressed, ct);
                }
                catch (ForgeFailure error)
                {
                    return [.. addressed.Select(x => new ForgeRevisionResult { Repository = x.Repository, Failure = error.Category })];
                }
            },
            (request, ct) => ResolveRevisionAsync(origin, credential, request.Repository, request.Reference, ct), ct), cancellationToken);
    }
    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var token = Token(credential).Token;
        var current = await client.GetRepositoryAsync(origin, token, GitHubForgeClient.RepositoryId(repository.ExternalRepositoryId), cancellationToken);
        if (current.Disabled) throw ForgeHttp.RepositoryDisabled();
        return new() { Repository = GitHubForgeClient.Map(current), Credential = new() { Username = "x-access-token", Password = token } };
    }
    public string ParseReference(string origin, string text) => GitHubForgeClient.ParseReference(origin, text);
    public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken) =>
        ForgeLookup.RunAsync(names, proceed,
            async (name, ct) => GitHubForgeClient.Map(await client.GetRepositoryAsync(origin, Token(credential).Token, name, ct)),
            cancellationToken);

    private static GitHubTokenCredential Token(ForgeCredential credential) => credential as GitHubTokenCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub token credential is required.");
}
