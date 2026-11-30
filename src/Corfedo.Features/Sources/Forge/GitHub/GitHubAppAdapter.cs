using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

public sealed class GitHubAppAdapter(GitHubForgeClient client) : IForgeAdapter
{
    public ForgeCredentialKind Kind => ForgeCredentialKind.GitHubApp;
    public ForgeCapabilities Capabilities => ForgeCapabilities.Webhooks;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<GitHubAppCredential>(payload) ?? throw new InvalidOperationException("The forge credential is invalid.");
    public byte[] Encode(ForgeCredential credential) => JsonSerializer.SerializeToUtf8Bytes(App(credential));

    // An installation token with metadata access proves the App ID, key and installation; installation tokens are not stored. The
    // resolution path is probed with the first repository of the installation, read as a batch reads it: a private one with a token
    // that lists it.
    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        var app = App(credential);
        var token = await client.IssueTokenAsync(origin, app, [], cancellationToken);
        var first = (await client.ListAsync(origin, token.Value, GitHubListing.Installation, null, 1, cancellationToken)).Repositories.FirstOrDefault();
        var resolution = await ForgeRevisions.ProbeAsync(ForgeOrigins.Cloud(ForgeProvider.GitHub, origin), first is null ? null : GitHubForgeClient.Map(first),
            async (request, ct) =>
            {
                var reader = first!.Visibility == RepositoryVisibility.Private ? await client.IssueTokenAsync(origin, app, [first.ExternalRepositoryId], ct) : token;
                return await client.ResolveRevisionsAsync(origin, reader.Value, [request], ct);
            }, cancellationToken);
        return new() { BudgetScope = BudgetScope(origin, credential), Resolution = resolution };
    }
    public string BudgetScope(string origin, ForgeCredential credential) =>
        ForgeCredential.BudgetScope(origin, "github-installation", App(credential).InstallationId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var app = App(credential);
        var token = await client.IssueTokenAsync(origin, app, [], cancellationToken);
        return await client.DiscoverAsync(origin, token.Value, owner, cursor, GitHubListing.Installation,
            ct => client.InstallationAccountAsync(origin, app, ct), cancellationToken);
    }
    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        var id = GitHubForgeClient.RepositoryId(repository.ExternalRepositoryId);
        var token = await RepositoryTokenAsync(origin, App(credential), id, cancellationToken);
        var result = await client.ResolveRevisionAsync(origin, token.Value, id, reference, cancellationToken);
        return new() { Repository = GitHubForgeClient.Map(result.Repository), Commit = result.Commit };
    }

    /// <summary>
    /// Batches of <see cref="GitHubForgeClient.GraphQLBatchSize"/>, each with one installation token that reads only the batch:
    /// metadata and contents of its repositories stored as private, while public repositories are readable with any installation
    /// token. A batch without private repositories uses a metadata token. The batch is one GraphQL query, or one REST resolution per
    /// repository for a forge without a usable GraphQL API. When GitHub refuses the token because a listed repository left the
    /// installation (422), the batch is resolved with a token per repository, which reports that repository alone. A repository
    /// stored as public that is not found may have become private and is resolved again alone with its own token. Tokens are kept only
    /// for their batch. A budget refusal ends the resolution with the leading results; a token minted before it is dropped.
    /// </summary>
    public Task<IReadOnlyList<ForgeRevisionResult>> ResolveRevisionsAsync(string origin, ForgeCredential credential, IReadOnlyList<ForgeRevisionRequest> requests,
        RevisionResolution resolution, Func<bool> proceed, CancellationToken cancellationToken)
    {
        var app = App(credential);
        Task<ForgeRevision> Alone(ForgeRevisionRequest request, CancellationToken ct) => ResolveRevisionAsync(origin, app, request.Repository, request.Reference, ct);
        async Task<IReadOnlyList<ForgeRevisionResult>> WithBatchToken(IReadOnlyList<ForgeRevisionRequest> batch,
            Func<string, CancellationToken, Task<IReadOnlyList<ForgeRevisionResult>>> resolve, CancellationToken ct)
        {
            long[] scoped;
            try
            {
                scoped = [.. batch.Where(x => x.Repository.Visibility == RepositoryVisibility.Private)
                    .Select(x => GitHubForgeClient.RepositoryId(x.Repository.ExternalRepositoryId))];
            }
            catch (OperationFailure)
            {
                return await ForgeRevisions.ResolveEachAsync(batch, proceed, Alone, ct);
            }
            IReadOnlyList<ForgeRevisionResult> results;
            try
            {
                GitHubInstallationToken token;
                try
                {
                    token = await client.IssueTokenAsync(origin, app, scoped, ct);
                }
                catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound && scoped.Length > 0)
                {
                    return await ForgeRevisions.ResolveEachAsync(batch, proceed, Alone, ct);
                }
                results = await resolve(token.Value, ct);
            }
            catch (ForgeFailure error)
            {
                return [.. batch.Select(x => new ForgeRevisionResult { Repository = x.Repository, Failure = error.Category })];
            }
            var current = new List<ForgeRevisionResult>(results.Count);
            try
            {
                foreach (var result in results)
                    current.Add(result is { Missing: true, Repository.Visibility: RepositoryVisibility.Public }
                        ? await ForgeRevisions.ResolveOneAsync(batch[current.Count], Alone, ct) : result);
            }
            catch (ForgeBudgetRefusal) { }
            return current;
        }
        return ForgeRevisions.ResolveBatchesAsync(requests, GitHubForgeClient.GraphQLBatchSize, proceed, (batch, ct) => resolution == RevisionResolution.Rest
            ? WithBatchToken(batch, (token, ct) => ForgeRevisions.ResolveEachAsync(batch, proceed, async (request, ct) =>
                {
                    var result = await client.ResolveRevisionAsync(origin, token, GitHubForgeClient.RepositoryId(request.Repository.ExternalRepositoryId), request.Reference, ct);
                    return new ForgeRevision { Repository = GitHubForgeClient.Map(result.Repository), Commit = result.Commit };
                }, ct), ct)
            : ForgeRevisions.ResolveAddressedAsync(batch, proceed,
                (addressed, ct) => WithBatchToken(addressed, (token, ct) => client.ResolveRevisionsAsync(origin, token, addressed, ct), ct), Alone, ct), cancellationToken);
    }
    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var id = GitHubForgeClient.RepositoryId(repository.ExternalRepositoryId);
        var token = await RepositoryTokenAsync(origin, App(credential), id, cancellationToken);
        var current = await client.GetRepositoryAsync(origin, token.Value, id, cancellationToken);
        if (current.Disabled) throw ForgeHttp.RepositoryDisabled();
        // GitHub accepts installation tokens over HTTP Basic with the username x-access-token. A public repository outside the
        // installation is cloned anonymously, because the installation cannot issue a token for it.
        return new() { Repository = GitHubForgeClient.Map(current), Credential = token.RepositoryIds.Count == 0 ? null
            : new() { Username = "x-access-token", Password = token.Value, ExpiresAt = token.ExpiresAt } };
    }
    public string ParseReference(string origin, string text) => GitHubForgeClient.ParseReference(origin, text);
    public async Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken)
    {
        var token = await client.IssueTokenAsync(origin, App(credential), [], cancellationToken);
        return await ForgeLookup.RunAsync(names, proceed,
            async (name, ct) => GitHubForgeClient.Map(await client.GetRepositoryAsync(origin, token.Value, name, ct)), cancellationToken);
    }

    // A repository-scoped token when the installation covers the repository. Otherwise (422, mapped to NotFound) an unscoped
    // installation token reads it, which is accepted only for public repositories.
    private async Task<GitHubInstallationToken> RepositoryTokenAsync(string origin, GitHubAppCredential app, long id, CancellationToken cancellationToken)
    {
        try
        {
            return await client.IssueTokenAsync(origin, app, [id], cancellationToken);
        }
        catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound)
        {
            var token = await client.IssueTokenAsync(origin, app, [], cancellationToken);
            if ((await client.GetRepositoryAsync(origin, token.Value, id, cancellationToken)).Visibility != RepositoryVisibility.Public) throw;
            return token;
        }
    }
    private static GitHubAppCredential App(ForgeCredential credential) => credential as GitHubAppCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub App credential is required.");
}
