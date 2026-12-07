using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>A Gerrit access token or HTTP password and the account name it belongs to; REST and Git authenticate with both.</summary>
public sealed record GerritTokenCredential : ForgeCredential
{
    public required string Username { get; init; }
    public required string Token { get; init; }
    public override string ToString() => "GerritTokenCredential { [redacted] }";
    public void Validate()
    {
        // HTTP Basic separates the account name from the secret with a colon.
        if (!ValidToken(Token) || Username is not { Length: >= 1 and <= ForgeCloneCredential.MaximumUsernameLength } || Username.Any(char.IsControl)
            || Username.Contains(':') || Username.Trim() != Username)
            throw new OperationFailure(FailureCode.InvalidArgument, "A Gerrit account name without a colon and a token of printable characters are required.");
    }
}

/// <summary>
/// Gerrit access tokens and HTTP passwords. Authenticated REST is under <c>/a/</c> with HTTP Basic, and every JSON body starts with the
/// <c>)]}'</c> prefix. A project's name is its identity: Gerrit has no other project ID and renames only through a plugin. Code
/// projects only: discovery lists <c>type=CODE</c>, which leaves out the permission-only projects whatever they are named. Read access
/// is set per ref, so every project is Private. Origins are deployment-configured and served at the host root; there is no default.
/// </summary>
public sealed class GerritTokenAdapter(ForgeHttp http, ForgeOrigins origins) : IForgeAdapter
{
    public const int PageSize = 100;
    /// <summary>Gerrit sends no limit headers; a quota plugin answers 429 with <c>Retry-After</c>.</summary>
    private static readonly ForgeBucket Api = new() { Name = "api", Reader = ForgeLimitReaders.RetryAfterOnly };
    private static readonly byte[] Prefix = ")]}'"u8.ToArray();
    public ForgeCredentialKind Kind => ForgeCredentialKind.GerritToken;
    public ForgeCapabilities Capabilities => ForgeCapabilities.None;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) => ForgeCredential.Read<GerritTokenCredential>(payload, x => x.Validate());
    public byte[] Encode(ForgeCredential credential) => JsonSerializer.SerializeToUtf8Bytes(Token(credential));

    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        var account = Read(await SendAsync(origin, credential, "accounts/self", cancellationToken), root => root.GetProperty("_account_id").GetInt64());
        if (account <= 0) throw ForgeHttp.InvalidResponse();
        return new() { BudgetScope = ForgeCredential.BudgetScope(origin, "gerrit-account", account.ToString(CultureInfo.InvariantCulture)) };
    }

    /// <summary>The code projects the account sees, or with an owner those whose name starts with <c>owner/</c>, by name in windows of
    /// <see cref="PageSize"/> projects. A window may hold fewer code projects, or none.</summary>
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var page = ForgeHttp.Page(cursor, maximum: 100_000);
        if (owner is not null) Name(owner);
        var prefix = owner is null ? "" : "&p=" + Uri.EscapeDataString(owner + "/");
        var path = $"projects/?d&type=CODE&n={PageSize}&S={Offset(page - 1)}" + prefix;
        var endpoint = Endpoint(origin);
        var (repositories, more) = Read(await SendAsync(origin, credential, path, cancellationToken), root =>
        {
            if (root.ValueKind != JsonValueKind.Object) throw ForgeHttp.InvalidResponse();
            var entries = root.EnumerateObject().ToArray();
            if (entries.Length > PageSize) throw ForgeHttp.InvalidResponse();
            // Gerrit marks a truncated listing on its last entry.
            var truncated = entries.Length > 0 && entries[^1].Value.TryGetProperty("_more_projects", out var flag) && flag.GetBoolean();
            return (entries.Select(x => Map(x.Name, x.Value, endpoint)).ToArray(), truncated);
        });
        if (owner is not null && repositories.Any(x => !x.Name.StartsWith(owner + "/", StringComparison.Ordinal))) throw ForgeHttp.InvalidResponse();
        // The type filter applies after the window, so a window of only permission projects is empty and carries no marker; whether any
        // project follows it is read without the filter.
        if (repositories.Length == 0)
            more = Read(await SendAsync(origin, credential, $"projects/?n=1&S={Offset(page)}" + prefix, cancellationToken),
                root => root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Any() : throw ForgeHttp.InvalidResponse());
        return new() { Repositories = Array.AsReadOnly(repositories),
            NextCursor = more ? (page + 1).ToString(CultureInfo.InvariantCulture) : null };
    }

    /// <summary>
    /// <c>HEAD</c> and <c>refs/heads/…</c> resolve through the branch, <c>refs/tags/…</c> through the tag (an annotated tag's
    /// <c>object</c> is its commit) and a commit ID through the commit. A reference that does not exist, the default branch included, is
    /// NotFound while the project has a branch; a project without branches has no commits yet.
    /// </summary>
    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        RepositoryIndexSettings.ValidateRef(reference);
        var current = await RepositoryAsync(origin, credential, repository.ExternalRepositoryId, cancellationToken);
        var project = "projects/" + Uri.EscapeDataString(current.Name) + "/";
        var selector = reference;
        if (reference == "HEAD")
        {
            selector = Read(await SendAsync(origin, credential, project + "HEAD", cancellationToken), root => root.GetString());
            if (selector is null || !selector.StartsWith("refs/heads/", StringComparison.Ordinal)) throw ForgeHttp.InvalidResponse();
        }
        string? commit;
        try
        {
            commit = selector.StartsWith("refs/tags/", StringComparison.Ordinal)
                ? Read(await SendAsync(origin, credential, project + "tags/" + Uri.EscapeDataString(selector), cancellationToken), root =>
                    root.TryGetProperty("object", out var peeled) && peeled.ValueKind == JsonValueKind.String ? peeled.GetString() : root.GetProperty("revision").GetString())
                : selector.StartsWith("refs/heads/", StringComparison.Ordinal)
                    ? Read(await SendAsync(origin, credential, project + "branches/" + Uri.EscapeDataString(selector), cancellationToken), root =>
                        root.GetProperty("ref").GetString() == selector ? root.GetProperty("revision").GetString() : throw ForgeHttp.InvalidResponse())
                    : Read(await SendAsync(origin, credential, project + "commits/" + selector, cancellationToken), root => root.GetProperty("commit").GetString());
        }
        catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound)
        {
            if (!await HasBranchesAsync(origin, credential, project, cancellationToken)) throw ForgeHttp.RepositoryEmpty();
            throw;
        }
        return new() { Repository = current, Commit = ForgeHttp.Commit(commit, reference) };
    }

    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var current = await RepositoryAsync(origin, credential, repository.ExternalRepositoryId, cancellationToken);
        var token = Token(credential);
        return new() { Repository = current, Credential = new() { Username = token.Username, Password = token.Token } };
    }

    /// <summary>A project name, host-qualified name or https URL of the project: <c>https://host/name</c> or the authenticated clone
    /// URL <c>https://host/a/name</c>.</summary>
    public string ParseReference(string origin, string text)
    {
        // Only a URL path carries Gerrit's /a/ prefix; a bare name starting with a/ is a project of that name.
        var url = text?.Contains("://", StringComparison.Ordinal) == true;
        return ForgeReferences.Parse(origin, text!, 1, MaximumSegments, name => Name(name),
            url ? segments => segments is ["a", _, ..] ? segments[1..] : segments : null);
    }

    public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken) =>
        ForgeLookup.RunAsync(names, proceed, async (name, ct) =>
        {
            var response = await SendAsync(origin, credential, "projects/" + Uri.EscapeDataString(name), ct);
            return Read(response, root => Map(root.GetProperty("name").GetString(), root, Endpoint(origin)));
        }, cancellationToken);

    private async Task<ForgeRepository> RepositoryAsync(string origin, ForgeCredential credential, string id, CancellationToken cancellationToken)
    {
        Name(id);
        var response = await ForgeHttp.ById(SendAsync(origin, credential, "projects/" + Uri.EscapeDataString(id), cancellationToken));
        var repository = Read(response, root => Map(root.GetProperty("name").GetString(), root, Endpoint(origin)));
        if (repository.ExternalRepositoryId != id) throw ForgeHttp.InvalidResponse();
        if (repository.Disabled) throw ForgeHttp.RepositoryDisabled();
        return repository;
    }

    // The listing starts with HEAD and, when the account reads it, refs/meta/config; the limit counts both, so three entries include a
    // branch whenever one exists.
    private async Task<bool> HasBranchesAsync(string origin, ForgeCredential credential, string project, CancellationToken cancellationToken) =>
        Read(await SendAsync(origin, credential, project + "branches/?n=3", cancellationToken), root => root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray().Any(x => x.GetProperty("ref").GetString()?.StartsWith("refs/heads/", StringComparison.Ordinal) == true)
            : throw ForgeHttp.InvalidResponse());

    /// <summary>A project: <c>READ_ONLY</c> is archived (it is still read) and <c>HIDDEN</c> disabled (Git refuses it).</summary>
    internal static ForgeRepository Map(string? name, JsonElement project, ForgeOrigin endpoint)
    {
        var value = ForgeHttp.Name(name, 1, MaximumSegments);
        var state = project.TryGetProperty("state", out var field) ? field.GetString() : "ACTIVE";
        if (state is not ("ACTIVE" or "READ_ONLY" or "HIDDEN")) throw ForgeHttp.InvalidResponse();
        return new()
        {
            ExternalRepositoryId = value, Name = value, CloneUrl = ForgeHttp.CloneUrl(endpoint.Origin + "/a/" + Escape(value), endpoint),
            Archived = state == "READ_ONLY", Disabled = state == "HIDDEN", Fork = false, Visibility = RepositoryVisibility.Private
        };
    }

    private async Task<ForgeResponse> SendAsync(string origin, ForgeCredential credential, string path, CancellationToken cancellationToken)
    {
        var token = Token(credential);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint(origin).ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(token.Username + ":" + token.Token)));
        request.Headers.Accept.ParseAdd("application/json");
        return await http.SendAsync(request, HttpStatusCode.OK, response => ForgeHttp.Classify(response.Status), Api, cancellationToken);
    }

    /// <summary>A JSON body after Gerrit's <c>)]}'</c> prefix; a body without it is not a Gerrit REST answer.</summary>
    private static T Read<T>(ForgeResponse response, Func<JsonElement, T> parse) =>
        response.Body.AsSpan().StartsWith(Prefix) ? new ForgeResponse(response.Headers, response.Body[Prefix.Length..]).Read(parse) : throw ForgeHttp.InvalidResponse();

    // A 256-byte name has at most 128 one-character segments.
    private const int MaximumSegments = 128;
    private static string Offset(int pages) => (pages * PageSize).ToString(CultureInfo.InvariantCulture);
    private ForgeOrigin Endpoint(string origin) => origins.Get(ForgeProvider.Gerrit, origin);
    private static string Escape(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));
    /// <summary>A project name or owner from input or storage; invalid input is an invalid argument.</summary>
    private static string Name(string value)
    {
        try
        {
            return ForgeHttp.Name(value, 1, MaximumSegments);
        }
        catch (ForgeFailure)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "A Gerrit project name has non-empty segments other than '.' and '..' and is at most 256 bytes.");
        }
    }
    private static GerritTokenCredential Token(ForgeCredential credential) => credential as GerritTokenCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "A Gerrit token credential is required.");
}
