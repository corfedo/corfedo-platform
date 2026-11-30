using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>A personal, group or project access token. A group is selected by a discovery rule's owner, not by the credential.</summary>
public sealed record GitLabTokenCredential : ForgeCredential
{
    public required string Token { get; init; }
    public override string ToString() => "GitLabTokenCredential { [redacted] }";
    public void Validate()
    {
        if (!ValidToken(Token)) throw new OperationFailure(FailureCode.InvalidArgument, "A GitLab token of printable characters is required.");
    }
}

/// <summary>GitLab access tokens (SaaS and self-managed, API v4). The API takes the token in <c>PRIVATE-TOKEN</c>; Git accepts
/// any non-empty username with the token as password.</summary>
public sealed class GitLabTokenAdapter(ForgeHttp http, ForgeOrigins origins, TimeProvider time) : IForgeAdapter
{
    public const int PageSize = 100;
    /// <summary>REST and GraphQL requests spend the one authenticated <c>api</c> allowance of the token's user.</summary>
    private static readonly ForgeBucket Api = new() { Name = "api", Reader = ForgeLimitReaders.GitLab };
    /// <summary>Projects per GraphQL resolution query. Each scores 14 against GitLab's authenticated complexity limit of 250.</summary>
    public const int GraphQLBatchSize = 16;
    private const int MaximumSegments = 21;
    public ForgeCredentialKind Kind => ForgeCredentialKind.GitLabToken;
    public ForgeCapabilities Capabilities => ForgeCapabilities.ExpiringCredential;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) => ForgeCredential.Read<GitLabTokenCredential>(payload, x => x.Validate());
    public byte[] Encode(ForgeCredential credential) => JsonSerializer.SerializeToUtf8Bytes(Token(credential));

    // Group and project access tokens are personal access tokens of a bot user, so the self endpoint describes every supported
    // token. Classic scopes must allow API reads and Git reads; tokens with granular scopes are checked by each later call.
    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        var response = await SendAsync(origin, credential, "personal_access_tokens/self", cancellationToken);
        var (active, expires, scopes, granular, user) = response.Read(root => (
            root.GetProperty("active").GetBoolean() && !root.GetProperty("revoked").GetBoolean(),
            root.GetProperty("expires_at") is { ValueKind: JsonValueKind.String } date
                ? new DateTimeOffset(DateOnly.ParseExact(date.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
                : (DateTimeOffset?)null,
            root.TryGetProperty("scopes", out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().Select(x => x.GetString()).ToArray() : [],
            root.TryGetProperty("granular_scopes", out var fine) && fine.ValueKind == JsonValueKind.Array,
            root.GetProperty("user_id").GetInt64()));
        // A token expires at 00:00 UTC on its expiry date.
        if (expires <= time.GetUtcNow()) throw ForgeFailure.Of(ForgeErrorCategory.CredentialExpired);
        if (!active) throw ForgeFailure.Of(ForgeErrorCategory.CredentialRejected);
        if (!granular && !(scopes.Contains("api") || scopes.Contains("read_api") && scopes.Contains("read_repository")))
            throw ForgeFailure.Of(ForgeErrorCategory.InsufficientAccess);
        if (user <= 0) throw ForgeHttp.InvalidResponse();
        // The resolution path is probed with the first project of the token's own listing.
        var first = (await DiscoverAsync(origin, credential, null, null, cancellationToken)).Repositories.FirstOrDefault();
        var resolution = await ForgeRevisions.ProbeAsync(ForgeOrigins.Cloud(ForgeProvider.GitLab, origin), first,
            (request, ct) => ResolveBatchAsync(origin, credential, [request], ct), cancellationToken);
        // Authenticated API limits apply per user; group and project tokens belong to their bot user.
        return new() { CredentialExpiresAt = expires, Resolution = resolution,
            BudgetScope = ForgeCredential.BudgetScope(origin, "gitlab-user", user.ToString(CultureInfo.InvariantCulture)) };
    }

    /// <summary>
    /// Without an owner: projects the token is a member of, keyset-paged by ID (cursor <c>m:{last ID}</c>). With an owner: the
    /// group's projects including subgroups (<c>g:{page}</c>), or for a single-segment owner that is no group, the user's projects
    /// (<c>u:{page}</c>). Owner listings include public projects outside the token's memberships.
    /// </summary>
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var endpoint = origins.Get(ForgeProvider.GitLab, origin);
        var (listing, position) = cursor is null ? (owner is null ? 'm' : 'g', owner is null ? 0L : 1L) : Cursor(cursor, owner);
        if (owner is not null) Owner(owner);
        const string order = "order_by=id&sort=asc&per_page=100";
        var path = listing switch
        {
            'm' => $"projects?membership=true&{order}" + (position > 0 ? "&id_after=" + position.ToString(CultureInfo.InvariantCulture) : ""),
            'g' => $"groups/{Uri.EscapeDataString(owner!)}/projects?include_subgroups=true&with_shared=false&{order}&page={position.ToString(CultureInfo.InvariantCulture)}",
            _ => $"users/{Uri.EscapeDataString(owner!)}/projects?{order}&page={position.ToString(CultureInfo.InvariantCulture)}"
        };
        ForgeResponse response;
        try
        {
            response = await SendAsync(origin, credential, path, cancellationToken);
        }
        catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound && cursor is null && listing == 'g' && !owner!.Contains('/'))
        {
            listing = 'u';
            response = await SendAsync(origin, credential, $"users/{Uri.EscapeDataString(owner)}/projects?{order}&page=1", cancellationToken);
        }
        var repositories = response.Read(root =>
        {
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > PageSize) throw ForgeHttp.InvalidResponse();
            return root.EnumerateArray().Select(x => Map(x, endpoint)).ToArray();
        });
        if (repositories.Select(x => x.ExternalRepositoryId).Distinct().Count() != repositories.Length) throw ForgeHttp.InvalidResponse();
        string? next = null;
        if (response.HasNextLink && repositories.Length > 0)
            next = listing == 'm' ? "m:" + repositories[^1].ExternalRepositoryId
                : listing + ":" + (position + 1).ToString(CultureInfo.InvariantCulture);
        return new() { Repositories = Array.AsReadOnly(repositories), NextCursor = next };
    }

    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        RepositoryIndexSettings.ValidateRef(reference);
        var (current, defaultBranch, empty) = await ProjectAsync(origin, credential, ProjectId(repository.ExternalRepositoryId), cancellationToken);
        if (empty) throw ForgeHttp.RepositoryEmpty();
        var selector = reference == "HEAD" ? defaultBranch ?? throw new OperationFailure(FailureCode.Conflict, "The forge repository has no default branch.") : reference;
        var response = await SendAsync(origin, credential, $"projects/{current.ExternalRepositoryId}/repository/commits/{Uri.EscapeDataString(selector)}", cancellationToken);
        return new() { Repository = current, Commit = ForgeHttp.Commit(response.Read(root => root.GetProperty("id").GetString()), reference) };
    }

    /// <summary>GraphQL batches of <see cref="GraphQLBatchSize"/>; a project without a global ID is resolved alone. A forge without a
    /// usable GraphQL API resolves every project alone.</summary>
    public Task<IReadOnlyList<ForgeRevisionResult>> ResolveRevisionsAsync(string origin, ForgeCredential credential, IReadOnlyList<ForgeRevisionRequest> requests,
        RevisionResolution resolution, Func<bool> proceed, CancellationToken cancellationToken) => resolution == RevisionResolution.Rest
        ? ForgeRevisions.ResolveEachAsync(requests, proceed,
            (request, ct) => ResolveRevisionAsync(origin, credential, request.Repository, request.Reference, ct), cancellationToken)
        : ForgeRevisions.ResolveBatchesAsync(requests, GraphQLBatchSize, proceed, (batch, ct) => ForgeRevisions.ResolveAddressedAsync(batch, proceed,
            async (addressed, ct) =>
            {
                try
                {
                    return await ResolveBatchAsync(origin, credential, addressed, ct);
                }
                catch (ForgeFailure error)
                {
                    return [.. addressed.Select(x => new ForgeRevisionResult { Repository = x.Repository, Failure = error.Category })];
                }
            },
            (request, ct) => ResolveRevisionAsync(origin, credential, request.Repository, request.Reference, ct), ct), cancellationToken);

    /// <summary>
    /// Resolves projects, addressed by their global IDs, in one GraphQL query: each project's identity and state with
    /// <c>repository.commit(ref:)</c>, which gives the commit the REST commits endpoint gives (HEAD is the default branch, annotated
    /// tags are peeled). Refs are query variables. A project the token cannot see is left out of the answer and is not found; a
    /// project whose code the token cannot read has no repository. Any error fails the whole query; a server without the endpoint or
    /// whose schema rejects the query fails it with <see cref="ForgeFailure.QueryUnsupported"/>.
    /// </summary>
    internal async Task<IReadOnlyList<ForgeRevisionResult>> ResolveBatchAsync(string origin, ForgeCredential credential, IReadOnlyList<ForgeRevisionRequest> requests,
        CancellationToken cancellationToken)
    {
        if (requests.Count is < 1 or > GraphQLBatchSize) throw new OperationFailure(FailureCode.InvalidArgument, "A GitLab resolution batch has 1 to 16 projects.");
        var query = new StringBuilder("query(");
        var selections = new StringBuilder();
        var variables = new Dictionary<string, string>();
        var results = new ForgeRevisionResult?[requests.Count];
        for (var index = 0; index < requests.Count; index++)
        {
            var request = requests[index];
            // An invalid ref or identity is that project's outcome, as on the per-project path.
            try
            {
                RepositoryIndexSettings.ValidateRef(request.Reference);
                if (request.Repository.ExternalGlobalId != GlobalId(long.Parse(ProjectId(request.Repository.ExternalRepositoryId), CultureInfo.InvariantCulture)))
                    throw new OperationFailure(FailureCode.InvalidArgument, "The GitLab global ID does not name the project.");
            }
            catch (OperationFailure)
            {
                results[index] = new() { Repository = request.Repository, Failure = ForgeErrorCategory.NotFound };
                continue;
            }
            var n = index.ToString(CultureInfo.InvariantCulture);
            variables["i" + n] = request.Repository.ExternalGlobalId!;
            variables["r" + n] = request.Reference;
            query.Append(variables.Count > 2 ? ", " : "").Append($"$i{n}: ID!, $r{n}: String!");
            selections.Append($" p{n}: projects(ids: [$i{n}], first: 1) {{ nodes {{ ...P repository {{ empty commit(ref: $r{n}) {{ sha }} }} }} }}");
        }
        if (variables.Count == 0) return [.. results.Select(x => x!)];
        query.Append(") {").Append(selections).Append(" } fragment P on Project { id fullPath httpUrlToRepo archived isForked visibility }");
        var endpoint = origins.Get(ForgeProvider.GitLab, origin);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.ApiBase, "../graphql"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(credential).Token);
        message.Headers.Accept.ParseAdd("application/json");
        message.Content = JsonContent.Create(new { query = query.ToString(), variables });
        var response = await http.SendAsync(message, HttpStatusCode.OK,
            error => error.Status == HttpStatusCode.NotFound ? ForgeRevisions.QueryUnsupported() : Classify(error), Api, cancellationToken);
        return response.Read(root =>
        {
            // Complexity, authorization and query errors all come as top-level errors without a per-project meaning. Errors that only
            // name fields, arguments or types the schema lacks come from a server older than the query.
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null)
                throw ForgeRevisions.Unsupported(errors) ? ForgeRevisions.QueryUnsupported() : ForgeHttp.InvalidResponse();
            var data = root.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object) throw ForgeHttp.InvalidResponse();
            for (var index = 0; index < requests.Count; index++)
            {
                if (results[index] is not null) continue;
                var request = requests[index];
                var nodes = data.GetProperty("p" + index.ToString(CultureInfo.InvariantCulture)).GetProperty("nodes");
                if (nodes.GetArrayLength() > 1) throw ForgeHttp.InvalidResponse();
                // A project the token cannot see by its global ID is missing, as a REST lookup by ID reports it.
                if (nodes.GetArrayLength() == 0)
                {
                    results[index] = new() { Repository = request.Repository, Failure = ForgeErrorCategory.NotFound, Missing = true };
                    continue;
                }
                try
                {
                    results[index] = ReadRevision(nodes[0], request, endpoint);
                }
                catch (Exception error) when (error is ForgeFailure || ForgeResponse.Unreadable(error))
                {
                    results[index] = new() { Repository = request.Repository, Failure = ForgeErrorCategory.InvalidResponse };
                }
            }
            return (IReadOnlyList<ForgeRevisionResult>)[.. results.Select(x => x!)];
        });
    }

    // One project of a GraphQL resolution, checked as REST payloads are: its ID, path and clone URL on the origin.
    private static ForgeRevisionResult ReadRevision(JsonElement node, ForgeRevisionRequest request, ForgeOrigin endpoint)
    {
        if (node.GetProperty("id").GetString() != request.Repository.ExternalGlobalId) throw ForgeHttp.InvalidResponse();
        var repository = new ForgeRepository
        {
            ExternalRepositoryId = request.Repository.ExternalRepositoryId, ExternalGlobalId = request.Repository.ExternalGlobalId,
            Name = ForgeHttp.Name(node.GetProperty("fullPath").GetString(), 2, MaximumSegments),
            CloneUrl = ForgeHttp.CloneUrl(node.GetProperty("httpUrlToRepo").GetString(), endpoint),
            Archived = node.GetProperty("archived").GetBoolean(), Disabled = false, Fork = node.GetProperty("isForked").GetBoolean(),
            Visibility = Visibility(node.GetProperty("visibility").GetString())
        };
        var code = node.GetProperty("repository");
        // GraphQL does not say whether the repository feature is disabled or the token may not read code; both leave no repository.
        if (code.ValueKind == JsonValueKind.Null) return new() { Repository = request.Repository, Failure = ForgeErrorCategory.InsufficientAccess };
        if (code.GetProperty("empty").GetBoolean()) return new() { Repository = request.Repository, Empty = true };
        var commit = code.GetProperty("commit");
        if (commit.ValueKind == JsonValueKind.Null) return new() { Repository = request.Repository, Failure = ForgeErrorCategory.NotFound };
        return new() { Repository = request.Repository, Revision = new() { Repository = repository,
            Commit = ForgeHttp.Commit(commit.GetProperty("sha").GetString(), request.Reference) } };
    }

    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var (current, _, _) = await ProjectAsync(origin, credential, ProjectId(repository.ExternalRepositoryId), cancellationToken);
        // GitLab ignores the username for token authentication over HTTPS; "oauth2" is the documented convention.
        return new() { Repository = current, Credential = new() { Username = "oauth2", Password = Token(credential).Token } };
    }

    public string ParseReference(string origin, string text) => ForgeReferences.Parse(origin, text, 2, MaximumSegments, Owner);

    public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken) =>
        ForgeLookup.RunAsync(names, proceed, async (name, ct) =>
        {
            var response = await SendAsync(origin, credential, "projects/" + Uri.EscapeDataString(name), ct);
            return response.Read(root => Map(root, origins.Get(ForgeProvider.GitLab, origin)));
        }, cancellationToken);

    private async Task<(ForgeRepository Repository, string? DefaultBranch, bool Empty)> ProjectAsync(string origin, ForgeCredential credential, string id,
        CancellationToken cancellationToken)
    {
        var response = await ForgeHttp.ById(SendAsync(origin, credential, "projects/" + id, cancellationToken));
        var endpoint = origins.Get(ForgeProvider.GitLab, origin);
        var (repository, branch, empty) = response.Read(root => (Map(root, endpoint),
            root.TryGetProperty("default_branch", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            root.TryGetProperty("empty_repo", out var flag) && flag.GetBoolean()));
        if (repository.ExternalRepositoryId != id) throw ForgeHttp.InvalidResponse();
        if (repository.Disabled) throw ForgeHttp.RepositoryDisabled();
        return (repository, branch, empty);
    }

    internal static ForgeRepository Map(JsonElement root, ForgeOrigin endpoint)
    {
        var id = root.GetProperty("id").GetInt64();
        if (id <= 0) throw ForgeHttp.InvalidResponse();
        // Internal projects are private to outside readers. A project whose repository feature is disabled cannot be cloned.
        return new()
        {
            ExternalRepositoryId = id.ToString(CultureInfo.InvariantCulture),
            ExternalGlobalId = GlobalId(id),
            Name = ForgeHttp.Name(root.GetProperty("path_with_namespace").GetString(), 2, MaximumSegments),
            CloneUrl = ForgeHttp.CloneUrl(root.GetProperty("http_url_to_repo").GetString(), endpoint),
            Archived = root.GetProperty("archived").GetBoolean(),
            Disabled = root.TryGetProperty("repository_access_level", out var access) && access.GetString() == "disabled",
            Fork = root.TryGetProperty("forked_from_project", out var parent) && parent.ValueKind == JsonValueKind.Object,
            Visibility = Visibility(root.GetProperty("visibility").GetString())
        };
    }

    private static RepositoryVisibility Visibility(string? value) => value switch
    {
        "public" => RepositoryVisibility.Public, "internal" or "private" => RepositoryVisibility.Private, _ => throw ForgeHttp.InvalidResponse()
    };

    private async Task<ForgeResponse> SendAsync(string origin, ForgeCredential credential, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origins.Get(ForgeProvider.GitLab, origin).ApiBase, path));
        request.Headers.Add("PRIVATE-TOKEN", Token(credential).Token);
        request.Headers.Accept.ParseAdd("application/json");
        return await http.SendAsync(request, HttpStatusCode.OK, Classify, Api, cancellationToken);
    }

    // GitLab answers an expired token with 401 and an "invalid_token" error whose description says the token is expired.
    private static ForgeFailure Classify(ForgeErrorResponse response) =>
        response.Status == HttpStatusCode.Unauthorized && response.Body.Contains("Token is expired", StringComparison.OrdinalIgnoreCase)
            ? ForgeFailure.Of(ForgeErrorCategory.CredentialExpired) : ForgeHttp.Classify(response.Status);

    private static (char Listing, long Position) Cursor(string cursor, string? owner)
    {
        if (cursor.Length > 2 && cursor[1] == ':' && long.TryParse(cursor.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var position)
            && (cursor[0] == 'm' && owner is null && position > 0 || cursor[0] is 'g' or 'u' && owner is not null && position is >= 1 and <= 1000))
            return (cursor[0], position);
        throw new OperationFailure(FailureCode.InvalidArgument, "The GitLab discovery cursor is invalid.");
    }

    /// <summary>The documented GraphQL global ID of a project.</summary>
    internal static string GlobalId(long projectId) => "gid://gitlab/Project/" + projectId.ToString(CultureInfo.InvariantCulture);

    private static string ProjectId(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
        ? id.ToString(CultureInfo.InvariantCulture) : throw new OperationFailure(FailureCode.InvalidArgument, "A positive GitLab project identity is required.");

    private static void Owner(string path)
    {
        if (path.Split('/').Any(x => x.Length is 0 or > 255 || x.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
            throw new OperationFailure(FailureCode.InvalidArgument, "A GitLab namespace path has letters, digits, '-', '_' or '.'.");
    }

    private static GitLabTokenCredential Token(ForgeCredential credential) => credential as GitLabTokenCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "A GitLab token credential is required.");
}
