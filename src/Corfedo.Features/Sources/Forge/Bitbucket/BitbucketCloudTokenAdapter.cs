using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>A workspace, project or repository access token, or a scoped API token, with the workspace discovery lists.</summary>
public sealed record BitbucketCloudTokenCredential : ForgeCredential
{
    public required string Workspace { get; init; }
    public required string Token { get; init; }
    public override string ToString() => "BitbucketCloudTokenCredential { [redacted] }";
    public void Validate()
    {
        if (!ValidToken(Token) || !BitbucketCloudTokenAdapter.ValidSlug(Workspace))
            throw new OperationFailure(FailureCode.InvalidArgument, "A Bitbucket workspace slug and a token of printable characters are required.");
    }
}

/// <summary>Bitbucket Cloud tokens. The API accepts both token types as bearer tokens and Git accepts both with the username
/// <c>x-token-auth</c>, so neither the token type nor the account email is needed. Token expiry is not readable.</summary>
public sealed class BitbucketCloudTokenAdapter(ForgeHttp http, ForgeOrigins origins) : IForgeAdapter
{
    public const int PageSize = 100;
    /// <summary>Every call is under <c>/2.0/repositories/*</c>, one documented allowance (repository data, scaled for access tokens).</summary>
    private static readonly ForgeBucket Api = new() { Name = "api", Reader = ForgeLimitReaders.Bitbucket };
    public ForgeCredentialKind Kind => ForgeCredentialKind.BitbucketCloudToken;
    public ForgeCapabilities Capabilities => ForgeCapabilities.None;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) => ForgeCredential.Read<BitbucketCloudTokenCredential>(payload, x => x.Validate());
    public byte[] Encode(ForgeCredential credential) => JsonSerializer.SerializeToUtf8Bytes(Token(credential));

    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        await SendAsync(origin, credential, $"repositories/{Token(credential).Workspace}?pagelen=1", cancellationToken);
        return new() { BudgetScope = BudgetScope(origin, credential) };
    }
    // Access tokens have no readable account; scaled limits apply per token, so equal tokens share a budget.
    public string BudgetScope(string origin, ForgeCredential credential)
    {
        var token = Token(credential);
        return ForgeCredential.TokenBudgetScope(origin, token.Workspace, token.Token);
    }

    /// <summary>The repositories of the credential's workspace, or of the owner workspace, that the token can see. The cursor is
    /// the page number; the provider's next link is not followed.</summary>
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var workspace = owner ?? Token(credential).Workspace;
        if (!ValidSlug(workspace)) throw new OperationFailure(FailureCode.InvalidArgument, "A Bitbucket owner is a workspace slug.");
        var page = ForgeHttp.Page(cursor);
        var endpoint = origins.Get(ForgeProvider.BitbucketCloud, origin);
        var response = await SendAsync(origin, credential,
            $"repositories/{workspace}?pagelen={PageSize}&page={page.ToString(CultureInfo.InvariantCulture)}&sort=full_name", cancellationToken);
        var (repositories, more) = response.Read(root =>
        {
            var values = root.GetProperty("values");
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > PageSize) throw ForgeHttp.InvalidResponse();
            return (values.EnumerateArray().Select(x => Map(x, endpoint)).ToArray(), root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String);
        });
        if (repositories.Select(x => x.ExternalRepositoryId).Distinct().Count() != repositories.Length) throw ForgeHttp.InvalidResponse();
        return new() { Repositories = Array.AsReadOnly(repositories),
            NextCursor = more && repositories.Length > 0 ? (page + 1).ToString(CultureInfo.InvariantCulture) : null };
    }

    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        RepositoryIndexSettings.ValidateRef(reference);
        var (current, mainBranch) = await RepositoryAsync(origin, credential, repository, cancellationToken);
        // Bitbucket reports a main branch for every repository with commits.
        if (mainBranch is null) throw ForgeHttp.RepositoryEmpty();
        var root = $"repositories/{Workspace(current.Name)}/{Uri.EscapeDataString(current.ExternalRepositoryId)}/";
        var path = reference switch
        {
            "HEAD" => "refs/branches/" + Escape(mainBranch),
            _ when reference.StartsWith("refs/heads/", StringComparison.Ordinal) => "refs/branches/" + Escape(reference["refs/heads/".Length..]),
            _ when reference.StartsWith("refs/tags/", StringComparison.Ordinal) => "refs/tags/" + Escape(reference["refs/tags/".Length..]),
            _ => "commit/" + reference
        };
        var response = await SendAsync(origin, credential, root + path, cancellationToken);
        var commit = response.Read(value => (path.StartsWith("commit/", StringComparison.Ordinal) ? value : value.GetProperty("target")).GetProperty("hash").GetString());
        return new() { Repository = current, Commit = ForgeHttp.Commit(commit, reference) };
    }

    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var (current, _) = await RepositoryAsync(origin, credential, repository, cancellationToken);
        return new() { Repository = current, Credential = new() { Username = "x-token-auth", Password = Token(credential).Token } };
    }

    public string ParseReference(string origin, string text) => ForgeReferences.Parse(origin, text, 2, 2, name =>
    {
        if (!name.Split('/').All(ValidSlug)) throw new OperationFailure(FailureCode.InvalidArgument, "A Bitbucket repository is named workspace/slug.");
    });

    public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken) =>
        ForgeLookup.RunAsync(names, proceed, async (name, ct) =>
        {
            var response = await SendAsync(origin, credential, "repositories/" + name, ct);
            return response.Read(root => Map(root, origins.Get(ForgeProvider.BitbucketCloud, origin)));
        }, cancellationToken);

    // Repositories are addressed by UUID with Bitbucket's empty workspace placeholder, so renames and transfers keep finding them.
    private async Task<(ForgeRepository Repository, string? MainBranch)> RepositoryAsync(string origin, ForgeCredential credential, ForgeRepositoryKey key,
        CancellationToken cancellationToken)
    {
        if (!ValidUuid(key.ExternalRepositoryId)) throw new OperationFailure(FailureCode.InvalidArgument, "A Bitbucket repository UUID is required.");
        var response = await ForgeHttp.ById(SendAsync(origin, credential, $"repositories/%7B%7D/{Uri.EscapeDataString(key.ExternalRepositoryId)}", cancellationToken));
        var endpoint = origins.Get(ForgeProvider.BitbucketCloud, origin);
        var (repository, branch) = response.Read(root => (Map(root, endpoint),
            root.TryGetProperty("mainbranch", out var main) && main.ValueKind == JsonValueKind.Object ? main.GetProperty("name").GetString() : null));
        if (repository.ExternalRepositoryId != key.ExternalRepositoryId) throw ForgeHttp.InvalidResponse();
        return (repository, branch);
    }

    internal static ForgeRepository Map(JsonElement root, ForgeOrigin endpoint)
    {
        var uuid = root.GetProperty("uuid").GetString();
        if (!ValidUuid(uuid)) throw ForgeHttp.InvalidResponse();
        var name = ForgeHttp.Name(root.GetProperty("full_name").GetString(), 2, 2);
        if (!name.Split('/').All(ValidSlug)) throw ForgeHttp.InvalidResponse();
        var https = root.GetProperty("links").GetProperty("clone").EnumerateArray().Where(x => x.GetProperty("name").GetString() == "https").ToArray();
        if (https.Length != 1) throw ForgeHttp.InvalidResponse();
        return new()
        {
            ExternalRepositoryId = uuid!, Name = name, CloneUrl = ForgeHttp.CloneUrl(https[0].GetProperty("href").GetString(), endpoint),
            Archived = false, Disabled = false, Fork = root.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object,
            Visibility = root.GetProperty("is_private").GetBoolean() ? RepositoryVisibility.Private : RepositoryVisibility.Public
        };
    }

    private async Task<ForgeResponse> SendAsync(string origin, ForgeCredential credential, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origins.Get(ForgeProvider.BitbucketCloud, origin).ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(credential).Token);
        request.Headers.Accept.ParseAdd("application/json");
        return await http.SendAsync(request, HttpStatusCode.OK, response => ForgeHttp.Classify(response.Status), Api, cancellationToken);
    }

    internal static bool ValidSlug(string? value) =>
        value is { Length: >= 1 and <= 128 } && value is not ("." or "..") && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidUuid(string? value) => value is { Length: 38 } && value[0] == '{' && value[^1] == '}' && Guid.TryParseExact(value[1..^1], "D", out _);
    private static string Workspace(string name) => name.Split('/')[0] is var workspace && ValidSlug(workspace) ? workspace
        : throw new OperationFailure(FailureCode.InvalidArgument, "A Bitbucket repository is named workspace/slug.");
    private static string Escape(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));
    private static BitbucketCloudTokenCredential Token(ForgeCredential credential) => credential as BitbucketCloudTokenCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "A Bitbucket Cloud token credential is required.");
}
