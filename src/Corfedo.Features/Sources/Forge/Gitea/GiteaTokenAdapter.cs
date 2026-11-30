using System.Globalization;
using System.Net;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>A scoped access token and the account it belongs to; Git authenticates with the account name and the token.</summary>
public sealed record GiteaTokenCredential : ForgeCredential
{
    public required string Username { get; init; }
    public required string Token { get; init; }
    public override string ToString() => "GiteaTokenCredential { [redacted] }";
    public void Validate()
    {
        if (!ValidToken(Token) || Username is not { Length: >= 1 and <= ForgeCloneCredential.MaximumUsernameLength } || Username.Any(char.IsControl)
            || Username.Trim() != Username)
            throw new OperationFailure(FailureCode.InvalidArgument, "A Gitea or Forgejo account name and a token of printable characters are required.");
    }
}

/// <summary>Gitea and Forgejo access tokens (the same API v1 on both). Origins are deployment-configured; there is no default.</summary>
public sealed class GiteaTokenAdapter(ForgeHttp http, ForgeOrigins origins) : IForgeAdapter
{
    public const int PageSize = 50;
    /// <summary>Gitea and Forgejo document no allowance: only a hard wait limits <c>api</c>.</summary>
    private static readonly ForgeBucket Api = new() { Name = "api", Reader = ForgeLimitReaders.RetryAfterOnly };
    public ForgeCredentialKind Kind => ForgeCredentialKind.GiteaToken;
    public ForgeCapabilities Capabilities => ForgeCapabilities.None;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) => ForgeCredential.Read<GiteaTokenCredential>(payload, x => x.Validate());
    public byte[] Encode(ForgeCredential credential) => JsonSerializer.SerializeToUtf8Bytes(Token(credential));

    // The token must belong to the configured account, which is also the Git username. Reading the user needs the read:user scope.
    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        var token = Token(credential);
        var response = await SendAsync(origin, credential, "user", cancellationToken);
        var (login, id) = response.Read(root => (root.GetProperty("login").GetString(), root.GetProperty("id").GetInt64()));
        if (!string.Equals(login, token.Username, StringComparison.OrdinalIgnoreCase)) throw ForgeFailure.Of(ForgeErrorCategory.CredentialRejected);
        return new() { BudgetScope = ForgeCredential.BudgetScope(origin, "gitea-user", id.ToString(CultureInfo.InvariantCulture)) };
    }

    /// <summary>Without an owner the account's repositories (<c>a:{page}</c>); with one the organization's (<c>o:{page}</c>) or,
    /// when no such organization exists, the user's (<c>u:{page}</c>), as the token sees them.</summary>
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var endpoint = Endpoint(origin);
        char listing;
        int page;
        if (cursor is null)
        {
            listing = owner is null ? 'a' : 'o';
            page = 1;
        }
        else if (cursor.Length > 2 && cursor[1] == ':' && (cursor[0] == 'a' ? owner is null : cursor[0] is 'o' or 'u' && owner is not null))
        {
            listing = cursor[0];
            page = ForgeHttp.Page(cursor[2..]);
        }
        else throw new OperationFailure(FailureCode.InvalidArgument, "The Gitea discovery cursor is invalid.");
        if (owner is not null) Segment(owner);
        string Path(char value) => (value switch { 'a' => "user/repos", 'o' => $"orgs/{Uri.EscapeDataString(owner!)}/repos", _ => $"users/{Uri.EscapeDataString(owner!)}/repos" })
            + $"?limit={PageSize}&page={page.ToString(CultureInfo.InvariantCulture)}";
        ForgeResponse response;
        try
        {
            response = await SendAsync(origin, credential, Path(listing), cancellationToken);
        }
        catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound && cursor is null && listing == 'o')
        {
            listing = 'u';
            response = await SendAsync(origin, credential, Path(listing), cancellationToken);
        }
        var repositories = response.Read(root =>
        {
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > PageSize) throw ForgeHttp.InvalidResponse();
            return root.EnumerateArray().Select(x => Map(x, endpoint)).ToArray();
        });
        if (repositories.Select(x => x.ExternalRepositoryId).Distinct().Count() != repositories.Length) throw ForgeHttp.InvalidResponse();
        return new() { Repositories = Array.AsReadOnly(repositories),
            NextCursor = response.HasNextLink && repositories.Length > 0 ? listing + ":" + (page + 1).ToString(CultureInfo.InvariantCulture) : null };
    }

    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        RepositoryIndexSettings.ValidateRef(reference);
        var (current, defaultBranch, empty) = await RepositoryAsync(origin, credential, repository.ExternalRepositoryId, cancellationToken);
        if (empty) throw ForgeHttp.RepositoryEmpty();
        var selector = reference == "HEAD" ? defaultBranch ?? throw new OperationFailure(FailureCode.Conflict, "The forge repository has no default branch.") : reference;
        // The commit listing resolves branch, tag (peeled) and full ref names as well as commit IDs; one entry is the target commit.
        var response = await SendAsync(origin, credential,
            $"repos/{Escape(current.Name)}/commits?sha={Uri.EscapeDataString(selector)}&limit=1&stat=false&verification=false&files=false",
            cancellationToken);
        var commit = response.Read(root => root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1
            ? root[0].GetProperty("sha").GetString()
            : throw ForgeHttp.InvalidResponse());
        return new() { Repository = current, Commit = ForgeHttp.Commit(commit, reference) };
    }

    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var (current, _, _) = await RepositoryAsync(origin, credential, repository.ExternalRepositoryId, cancellationToken);
        var token = Token(credential);
        return new() { Repository = current, Credential = new() { Username = token.Username, Password = token.Token } };
    }

    public string ParseReference(string origin, string text) =>
        ForgeReferences.Parse(origin, text, 2, 2, name => { foreach (var segment in name.Split('/')) Segment(segment); });

    public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken) =>
        ForgeLookup.RunAsync(names, proceed, async (name, ct) =>
        {
            var response = await SendAsync(origin, credential, "repos/" + Escape(name), ct);
            return response.Read(root => Map(root, Endpoint(origin)));
        }, cancellationToken);

    private async Task<(ForgeRepository Repository, string? DefaultBranch, bool Empty)> RepositoryAsync(string origin, ForgeCredential credential, string id,
        CancellationToken cancellationToken)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive Gitea repository identity is required.");
        var response = await ForgeHttp.ById(SendAsync(origin, credential, "repositories/" + id, cancellationToken));
        var endpoint = Endpoint(origin);
        var (repository, branch, empty) = response.Read(root => (Map(root, endpoint),
            root.TryGetProperty("default_branch", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            root.TryGetProperty("empty", out var flag) && flag.GetBoolean()));
        if (repository.ExternalRepositoryId != id) throw ForgeHttp.InvalidResponse();
        return (repository, branch, empty);
    }

    internal static ForgeRepository Map(JsonElement root, ForgeOrigin endpoint)
    {
        var id = root.GetProperty("id").GetInt64();
        if (id <= 0) throw ForgeHttp.InvalidResponse();
        // Organization-internal repositories are private to outside readers.
        var isPrivate = root.GetProperty("private").GetBoolean() || root.TryGetProperty("internal", out var value) && value.GetBoolean();
        return new()
        {
            ExternalRepositoryId = id.ToString(CultureInfo.InvariantCulture), Name = ForgeHttp.Name(root.GetProperty("full_name").GetString(), 2, 2),
            CloneUrl = ForgeHttp.CloneUrl(root.GetProperty("clone_url").GetString(), endpoint), Archived = root.GetProperty("archived").GetBoolean(),
            Disabled = false, Fork = root.GetProperty("fork").GetBoolean(), Visibility = isPrivate ? RepositoryVisibility.Private : RepositoryVisibility.Public
        };
    }

    private async Task<ForgeResponse> SendAsync(string origin, ForgeCredential credential, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint(origin).ApiBase, path));
        request.Headers.TryAddWithoutValidation("Authorization", "token " + Token(credential).Token);
        request.Headers.Accept.ParseAdd("application/json");
        return await http.SendAsync(request, HttpStatusCode.OK, response => ForgeHttp.Classify(response.Status), Api, cancellationToken);
    }

    // A connection's provider is Gitea or Forgejo; both share this adapter and their origins are configured per provider.
    // Gitea and Forgejo share the API layout, so either provider derives the same endpoint.
    private ForgeOrigin Endpoint(string origin) => origins.Get(ForgeProvider.Gitea, origin);
    private static string Escape(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));
    private static void Segment(string value)
    {
        if (value.Length is 0 or > 255 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new OperationFailure(FailureCode.InvalidArgument, "A Gitea or Forgejo owner or repository name has letters, digits, '-', '_' or '.'.");
    }
    private static GiteaTokenCredential Token(ForgeCredential credential) => credential as GiteaTokenCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "A Gitea token credential is required.");
}
