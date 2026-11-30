using Corfedo.Data.Entities.Catalog;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Sources.Forge;

/// <summary>Repository listings a GitHub discovery cursor continues.</summary>
public enum GitHubListing { Installation, Authenticated, Organization, User }

/// <summary>GitHub REST calls with a bearer token: an App installation token or a personal access token.</summary>
public sealed class GitHubForgeClient(ForgeHttp http, ForgeOrigins origins, TimeProvider time)
{
    public const string ApiVersion = "2026-03-10";
    public const int PageSize = 100;
    public const string ExpirationHeader = "GitHub-Authentication-Token-Expiration";
    public const string NextGlobalIdHeader = "X-Github-Next-Global-ID";
    /// <summary>Repositories per GraphQL resolution query: 100 approaches GitHub's 10-second query timeout.</summary>
    public const int GraphQLBatchSize = 50;
    /// <summary>GitHub accepts at most 500 repository IDs in an installation token request.</summary>
    public const int MaximumTokenRepositories = 500;
    /// <summary>REST calls spend <c>core</c> and GraphQL queries <c>graphql</c>; App JWT calls spend no allowance.</summary>
    public static readonly ForgeBucket Core = new() { Name = "core", Reader = ForgeLimitReaders.GitHub };
    public static readonly ForgeBucket GraphQL = new() { Name = "graphql", Reader = ForgeLimitReaders.GitHub };

    /// <summary>
    /// An installation token. With repositories it reads their metadata and contents and only them, besides public repositories; without
    /// any it reads metadata of the installation's repositories and public ones. GitHub answers 422 (NotFound) when a listed repository
    /// is outside the installation.
    /// </summary>
    public async Task<GitHubInstallationToken> IssueTokenAsync(string origin, GitHubAppCredential credential,
        IReadOnlyList<long> repositoryIds, CancellationToken cancellationToken)
    {
        if (repositoryIds.Any(x => x <= 0) || repositoryIds.Distinct().Count() != repositoryIds.Count || repositoryIds.Count > MaximumTokenRepositories)
            throw new OperationFailure(FailureCode.InvalidArgument, "Distinct positive external repository IDs are required.");
        var endpoint = origins.Get(ForgeProvider.GitHub, origin);
        var permissions = repositoryIds.Count > 0 ? new Dictionary<string, string> { ["contents"] = "read", ["metadata"] = "read" }
            : new Dictionary<string, string> { ["metadata"] = "read" };
        var body = new Dictionary<string, object> { ["permissions"] = permissions };
        if (repositoryIds.Count > 0) body["repository_ids"] = repositoryIds;
        using var request = Request(endpoint, HttpMethod.Post,
            $"app/installations/{credential.InstallationId.ToString(CultureInfo.InvariantCulture)}/access_tokens", credential.CreateJwt(time.GetUtcNow()));
        request.Content = JsonContent.Create(body);
        var response = await http.SendAsync(request, HttpStatusCode.Created, Classify, ForgeBucket.None, cancellationToken);
        return response.Read(root =>
        {
            var token = root.GetProperty("token").GetString();
            ValidateToken(token);
            // GitHub dates expires_at by its own clock, so the token's lifetime is checked against the response's Date header: a host
            // whose clock runs apart from GitHub's neither rejects a valid token nor accepts an expired one. A response without a Date
            // header is checked against the process clock. The expiry stays GitHub's instant, which the claim compares with the
            // database clock and the engine with its own.
            var expires = root.GetProperty("expires_at").GetDateTimeOffset();
            var lifetime = expires - (response.Headers.Date ?? time.GetUtcNow());
            if (lifetime < TimeSpan.FromMinutes(2) || lifetime > TimeSpan.FromMinutes(65)) throw ForgeHttp.InvalidResponse();
            var granted = root.GetProperty("permissions");
            if (granted.ValueKind != JsonValueKind.Object || granted.EnumerateObject().Any(x =>
                    !permissions.TryGetValue(x.Name, out var permission) || x.Value.GetString() != permission)
                || permissions.Any(x => !granted.TryGetProperty(x.Key, out var value) || value.GetString() != x.Value))
                throw ForgeHttp.InvalidResponse();
            if (repositoryIds.Count > 0)
            {
                var repositories = root.GetProperty("repositories");
                if (repositories.GetArrayLength() != repositoryIds.Count
                    || !repositories.EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).Order().SequenceEqual(repositoryIds.Order()))
                    throw ForgeHttp.InvalidResponse();
            }
            return new GitHubInstallationToken { Value = token!, ExpiresAt = expires, RepositoryIds = repositoryIds };
        });
    }

    /// <summary>The login of the account an App installation belongs to.</summary>
    public async Task<string> InstallationAccountAsync(string origin, GitHubAppCredential credential, CancellationToken cancellationToken)
    {
        var endpoint = origins.Get(ForgeProvider.GitHub, origin);
        using var request = Request(endpoint, HttpMethod.Get,
            $"app/installations/{credential.InstallationId.ToString(CultureInfo.InvariantCulture)}", credential.CreateJwt(time.GetUtcNow()));
        var response = await http.SendAsync(request, HttpStatusCode.OK, Classify, ForgeBucket.None, cancellationToken);
        return response.Read(root => Login(root.GetProperty("account").GetProperty("login").GetString()));
    }

    /// <summary>The token's user and, for an expiring personal access token, its expiry.</summary>
    public async Task<GitHubUser> UserAsync(string origin, string token, CancellationToken cancellationToken)
    {
        using var request = Request(origins.Get(ForgeProvider.GitHub, origin), HttpMethod.Get, "user", token);
        var response = await http.SendAsync(request, HttpStatusCode.OK, Classify, Core, cancellationToken);
        var (login, id) = response.Read(root => (Login(root.GetProperty("login").GetString()), root.GetProperty("id").GetInt64()));
        if (id <= 0) throw ForgeHttp.InvalidResponse();
        return new() { Login = login, Id = id, TokenExpiresAt = response.Headers.TryGetValues(ExpirationHeader, out var values) ? Expiration(values.Single()) : null };
    }

    /// <summary>One page of a listing. Owner listings need the owner; pagination links are not followed.</summary>
    public async Task<GitHubRepositoryPage> ListAsync(string origin, string token, GitHubListing listing, string? owner, int page,
        CancellationToken cancellationToken)
    {
        if (page is < 1 or > 1000) throw new OperationFailure(FailureCode.InvalidArgument, "GitHub discovery page must be between 1 and 1000.");
        var endpoint = origins.Get(ForgeProvider.GitHub, origin);
        var query = $"per_page={PageSize}&page={page.ToString(CultureInfo.InvariantCulture)}";
        var path = listing switch
        {
            GitHubListing.Installation => "installation/repositories?" + query,
            GitHubListing.Authenticated => "user/repos?affiliation=owner,collaborator,organization_member&sort=full_name&" + query,
            GitHubListing.Organization => $"orgs/{Owner(owner)}/repos?type=all&sort=full_name&" + query,
            _ => $"users/{Owner(owner)}/repos?type=owner&sort=full_name&" + query
        };
        using var request = Request(endpoint, HttpMethod.Get, path, token);
        var response = await http.SendAsync(request, HttpStatusCode.OK, Classify, Core, cancellationToken);
        return response.Read(root =>
        {
            var items = listing == GitHubListing.Installation ? root.GetProperty("repositories") : root;
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > PageSize) throw ForgeHttp.InvalidResponse();
            var repositories = items.EnumerateArray().Select(x => ReadRepository(x, endpoint)).ToArray();
            if (repositories.Select(x => x.ExternalRepositoryId).Distinct().Count() != repositories.Length) throw ForgeHttp.InvalidResponse();
            bool more;
            if (listing == GitHubListing.Installation)
            {
                var count = root.GetProperty("total_count").GetInt64();
                if (count < 0 || repositories.Length > count) throw ForgeHttp.InvalidResponse();
                more = count > (long)page * PageSize;
            }
            else more = response.HasNextLink;
            return new GitHubRepositoryPage { Repositories = Array.AsReadOnly(repositories), HasMore = more };
        });
    }

    public async Task<GitHubRepository> GetRepositoryAsync(string origin, string token, long repositoryId, CancellationToken cancellationToken)
    {
        if (repositoryId <= 0) throw new OperationFailure(FailureCode.InvalidArgument, "A positive GitHub repository identity is required.");
        var repository = await ForgeHttp.ById(ReadAsync(origin, token, "repositories/" + repositoryId.ToString(CultureInfo.InvariantCulture), cancellationToken));
        if (repository.ExternalRepositoryId != repositoryId) throw ForgeHttp.InvalidResponse();
        return repository;
    }

    /// <summary>
    /// A repository by its owner/name. GitHub answers the old name of a renamed or transferred repository with a 301 to the
    /// repository's ID address on the API base; only that destination is accepted, and the repository is then read by that ID with a
    /// request built here, so the token never goes to a provider-chosen URL.
    /// </summary>
    public async Task<GitHubRepository> GetRepositoryAsync(string origin, string token, string fullName, CancellationToken cancellationToken)
    {
        var segments = fullName.Split('/');
        if (segments.Length != 2) throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub repository is named owner/name.");
        var endpoint = origins.Get(ForgeProvider.GitHub, origin);
        try
        {
            return await ReadAsync(origin, token, "repos/" + Owner(segments[0]) + "/" + Owner(segments[1]), cancellationToken,
                error => error.Status == HttpStatusCode.MovedPermanently && MovedTo(endpoint, error.Headers.Location) is { } id ? throw new RepositoryMoved(id) : Classify(error));
        }
        catch (RepositoryMoved moved)
        {
            return await GetRepositoryAsync(origin, token, moved.RepositoryId, cancellationToken);
        }
    }

    // The repository ID of a move: exactly the API base followed by repositories/{positive ID}, with nothing after it.
    private static long? MovedTo(ForgeOrigin endpoint, Uri? location)
    {
        var prefix = endpoint.ApiBase.AbsoluteUri + "repositories/";
        return location?.OriginalString is { } value && value.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(value.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    private sealed class RepositoryMoved(long repositoryId) : Exception
    {
        public long RepositoryId { get; } = repositoryId;
    }

    public async Task<ResolvedGitHubRevision> ResolveRevisionAsync(string origin, string token, long repositoryId, string reference,
        CancellationToken cancellationToken)
    {
        RepositoryIndexSettings.ValidateRef(reference);
        var repository = await GetRepositoryAsync(origin, token, repositoryId, cancellationToken);
        if (repository.Disabled) throw ForgeHttp.RepositoryDisabled();
        var selector = reference.StartsWith("refs/", StringComparison.Ordinal) ? reference[5..] : reference;
        using var request = Request(origins.Get(ForgeProvider.GitHub, origin), HttpMethod.Get,
            "repos/" + repository.FullName + "/commits/" + Uri.EscapeDataString(selector), token);
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/vnd.github.sha");
        // GitHub answers 409 Conflict for any reference of a repository without commits.
        var response = await http.SendAsync(request, HttpStatusCode.OK,
            error => error.Status == HttpStatusCode.Conflict ? throw ForgeHttp.RepositoryEmpty() : Classify(error), Core, cancellationToken);
        var commit = Encoding.ASCII.GetString(response.Body).Trim();
        if (commit.Any(c => !char.IsAsciiHexDigitLower(c))) throw ForgeHttp.InvalidResponse();
        commit = ForgeHttp.Commit(commit, reference);
        var current = await GetRepositoryAsync(origin, token, repositoryId, cancellationToken);
        if (current.Disabled || current.FullName != repository.FullName || current.CloneUrl != repository.CloneUrl)
            throw new OperationFailure(FailureCode.Conflict, "The forge repository changed while resolving its revision. Retry the build request.");
        return new() { Repository = repository, Commit = commit };
    }

    /// <summary>
    /// Resolves up to <see cref="GraphQLBatchSize"/> repositories, addressed by their global IDs, in one GraphQL query: each repository's
    /// identity and state with <c>object(expression: "&lt;selector&gt;^{commit}")</c>, which gives the commit the REST commits endpoint
    /// gives, peeling annotated tags. Selectors are query variables. One result per request, in order: a missing or unreadable
    /// repository or a missing ref is that repository's outcome; a rejected credential, an exhausted limit or an unexpected answer
    /// fails the whole query. A server without the endpoint or whose schema rejects the query fails it with
    /// <see cref="ForgeFailure.QueryUnsupported"/>.
    /// </summary>
    public async Task<IReadOnlyList<ForgeRevisionResult>> ResolveRevisionsAsync(string origin, string token, IReadOnlyList<ForgeRevisionRequest> requests,
        CancellationToken cancellationToken)
    {
        if (requests.Count is < 1 or > GraphQLBatchSize) throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub resolution batch has 1 to 50 repositories.");
        var ids = new long[requests.Count];
        var query = new StringBuilder("query(");
        var selections = new StringBuilder();
        var variables = new Dictionary<string, string>();
        var results = new ForgeRevisionResult?[requests.Count];
        for (var index = 0; index < requests.Count; index++)
        {
            var request = requests[index];
            // An invalid selector or identity is that repository's outcome, as on the per-repository path.
            try
            {
                RepositoryIndexSettings.ValidateRef(request.Reference);
                ids[index] = RepositoryId(request.Repository.ExternalRepositoryId);
                GlobalId(request.Repository.ExternalGlobalId);
            }
            catch (Exception error) when (error is OperationFailure or ForgeFailure)
            {
                results[index] = new() { Repository = request.Repository, Failure = ForgeErrorCategory.NotFound };
                continue;
            }
            var n = index.ToString(CultureInfo.InvariantCulture);
            variables["i" + n] = request.Repository.ExternalGlobalId!;
            variables["e" + n] = request.Reference + "^{commit}";
            query.Append(variables.Count > 2 ? ", " : "").Append($"$i{n}: ID!, $e{n}: String!");
            selections.Append($" r{n}: node(id: $i{n}) {{ ... on Repository {{ ...R object(expression: $e{n}) {{ oid }} }} }}");
        }
        if (variables.Count == 0) return [.. results.Select(x => x!)];
        query.Append(") {").Append(selections).Append(" } fragment R on Repository { id databaseId nameWithOwner url isArchived isDisabled isFork visibility isEmpty }");
        var endpoint = origins.Get(ForgeProvider.GitHub, origin);
        // github.com answers at https://api.github.com/graphql, Enterprise Server at <origin>/api/graphql: both beside the REST base.
        using var message = Request(endpoint, HttpMethod.Post, "../graphql", token);
        message.Content = JsonContent.Create(new { query = query.ToString(), variables });
        var response = await http.SendAsync(message, HttpStatusCode.OK,
            error => error.Status == HttpStatusCode.NotFound ? ForgeRevisions.QueryUnsupported() : Classify(error), GraphQL, cancellationToken);
        return response.Read(root =>
        {
            var failures = new ForgeErrorCategory?[requests.Count];
            var listed = root.TryGetProperty("errors", out var errors);
            if (listed && ForgeRevisions.Unsupported(errors)) throw ForgeRevisions.QueryUnsupported();
            if (listed)
                foreach (var error in errors.EnumerateArray())
                {
                    var type = error.TryGetProperty("type", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    if (type == "RATE_LIMITED")
                    {
                        // Usually an exhausted allowance, which the bucket's reading already refuses until its reset; otherwise a secondary
                        // limit that blocks the scope for a minute.
                        var limit = new ForgeLimitResponse { Status = HttpStatusCode.OK, Headers = response.Headers, Now = TimeProvider.System.GetUtcNow() };
                        if (ForgeLimitReaders.GitHub(limit) is not { } reading || !reading.Exhausted(limit.Now))
                            ForgeLimitScope.Observe(GraphQL.Observation(ForgeLimitReaders.GitHubSecondary(limit), limit.Now));
                        throw ForgeFailure.Of(ForgeErrorCategory.RateLimited);
                    }
                    var alias = error.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.Array && path.GetArrayLength() > 0
                        && path[0].ValueKind == JsonValueKind.String ? path[0].GetString() : null;
                    var index = alias is ['r', .. var digits] && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                        && parsed < requests.Count && results[parsed] is null && parsed.ToString(CultureInfo.InvariantCulture) == digits ? parsed : -1;
                    var category = type switch { "NOT_FOUND" => ForgeErrorCategory.NotFound, "FORBIDDEN" => ForgeErrorCategory.InsufficientAccess, _ => (ForgeErrorCategory?)null };
                    if (index < 0 || category is null) throw ForgeHttp.InvalidResponse();
                    failures[index] = failures[index] == ForgeErrorCategory.InsufficientAccess ? failures[index] : category;
                }
            var data = root.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object) throw ForgeHttp.InvalidResponse();
            for (var index = 0; index < requests.Count; index++)
            {
                if (results[index] is not null) continue;
                var request = requests[index];
                var node = data.GetProperty("r" + index.ToString(CultureInfo.InvariantCulture));
                if (failures[index] is { } failure || node.ValueKind == JsonValueKind.Null)
                {
                    // A node the forge does not find by its global ID is missing, as a REST lookup by ID reports it.
                    results[index] = new() { Repository = request.Repository, Failure = failures[index] ?? ForgeErrorCategory.NotFound,
                        Missing = failures[index] is null or ForgeErrorCategory.NotFound };
                    continue;
                }
                try
                {
                    results[index] = ReadRevision(node, request, ids[index], endpoint);
                }
                catch (Exception error) when (error is ForgeFailure || ForgeResponse.Unreadable(error))
                {
                    results[index] = new() { Repository = request.Repository, Failure = ForgeErrorCategory.InvalidResponse };
                }
            }
            return (IReadOnlyList<ForgeRevisionResult>)[.. results.Select(x => x!)];
        });
    }

    // One repository of a GraphQL resolution, checked as REST payloads are: its numeric ID, name and clone URL on the origin.
    private static ForgeRevisionResult ReadRevision(JsonElement node, ForgeRevisionRequest request, long id, ForgeOrigin endpoint)
    {
        if (node.GetProperty("databaseId").GetInt64() != id) throw ForgeHttp.InvalidResponse();
        var name = FullName(node.GetProperty("nameWithOwner").GetString());
        if (!string.Equals(node.GetProperty("url").GetString(), endpoint.Origin + "/" + name, StringComparison.Ordinal)) throw ForgeHttp.InvalidResponse();
        var repository = Map(new GitHubRepository { ExternalRepositoryId = id, GlobalId = GlobalId(node.GetProperty("id").GetString()), FullName = name,
            CloneUrl = endpoint.Origin + "/" + name + ".git", Archived = node.GetProperty("isArchived").GetBoolean(),
            Disabled = node.GetProperty("isDisabled").GetBoolean(), Fork = node.GetProperty("isFork").GetBoolean(),
            Visibility = Visibility(node.GetProperty("visibility").GetString()?.ToLowerInvariant()) });
        var empty = node.GetProperty("isEmpty").GetBoolean();
        if (repository.Disabled) return new() { Repository = request.Repository, Disabled = true };
        if (empty) return new() { Repository = request.Repository, Empty = true };
        var commit = node.GetProperty("object");
        // A missing ref or an unknown commit, as the REST path reports it.
        if (commit.ValueKind == JsonValueKind.Null) return new() { Repository = request.Repository, Failure = ForgeErrorCategory.NotFound };
        return new() { Repository = request.Repository, Revision = new() { Repository = repository,
            Commit = ForgeHttp.Commit(commit.GetProperty("oid").GetString(), request.Reference) } };
    }

    /// <summary>
    /// A discovery page. Without an owner the credential's own listing is read. With one, the organization's repositories as the
    /// token sees them (including public ones), or for a user the user's repositories; when the owner is the credential's own
    /// account, its own listing is read instead so private repositories are included. The cursor records the listing.
    /// </summary>
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, string token, string? owner, string? cursor, GitHubListing own,
        Func<CancellationToken, Task<string>> ownLogin, CancellationToken cancellationToken)
    {
        GitHubListing listing;
        int page;
        if (cursor is null)
        {
            page = 1;
            if (owner is null) listing = own;
            else
            {
                Owner(owner);
                try
                {
                    return Page(await ListAsync(origin, token, GitHubListing.Organization, owner, 1, cancellationToken), GitHubListing.Organization, 1);
                }
                catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound) { }
                listing = string.Equals(await ownLogin(cancellationToken), owner, StringComparison.OrdinalIgnoreCase) ? own : GitHubListing.User;
            }
        }
        else
        {
            var parts = cursor.Split(':');
            if (parts.Length != 2 || !Enum.TryParse(parts[0], ignoreCase: false, out listing) || !Enum.IsDefined(listing)
                || owner is null && listing != own || owner is not null && listing is not (GitHubListing.Organization or GitHubListing.User) && listing != own)
                throw new OperationFailure(FailureCode.InvalidArgument, "The GitHub discovery cursor is invalid.");
            page = ForgeHttp.Page(parts[1]);
        }
        return Page(await ListAsync(origin, token, listing, owner, page, cancellationToken), listing, page);
    }

    private static ForgeRepositoryPage Page(GitHubRepositoryPage result, GitHubListing listing, int page) => new()
    {
        Repositories = Array.AsReadOnly(result.Repositories.Select(Map).ToArray()),
        NextCursor = result.HasMore ? listing + ":" + (page + 1).ToString(CultureInfo.InvariantCulture) : null
    };

    public static ForgeRepository Map(GitHubRepository value) => new() { ExternalRepositoryId = value.ExternalRepositoryId.ToString(CultureInfo.InvariantCulture),
        ExternalGlobalId = value.GlobalId, Name = value.FullName, CloneUrl = value.CloneUrl, Archived = value.Archived, Disabled = value.Disabled,
        Fork = value.Fork, Visibility = value.Visibility };

    public static long RepositoryId(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id
        : throw new OperationFailure(FailureCode.InvalidArgument, "A positive GitHub repository identity is required.");

    /// <summary>The owner/name of a GitHub repository reference: owner/name, a host-qualified path or an https URL on the origin.</summary>
    public static string ParseReference(string origin, string text) =>
        ForgeReferences.Parse(origin, text, 2, 2, name => { Owner(name.Split('/')[0]); Owner(name.Split('/')[1]); });

    private async Task<GitHubRepository> ReadAsync(string origin, string token, string path, CancellationToken cancellationToken,
        Func<ForgeErrorResponse, ForgeFailure>? classify = null)
    {
        var endpoint = origins.Get(ForgeProvider.GitHub, origin);
        using var request = Request(endpoint, HttpMethod.Get, path, token);
        var response = await http.SendAsync(request, HttpStatusCode.OK, classify ?? Classify, Core, cancellationToken);
        return response.Read(root => ReadRepository(root, endpoint));
    }

    private static string Owner(string? owner) =>
        owner is { Length: >= 1 and <= 100 } && owner.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && owner is not ("." or "..")
            ? owner : throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub owner or repository name has letters, digits, '-', '_' or '.'.");
    private static string Login(string? login) => login is { Length: >= 1 and <= 100 } && login.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '[' or ']')
        ? login : throw ForgeHttp.InvalidResponse();

    // GitHub reports the expiry of an expiring personal access token as "2026-12-31 00:00:00 UTC" or with a numeric offset ("-0700").
    internal static DateTimeOffset Expiration(string value)
    {
        if (value.EndsWith(" UTC", StringComparison.Ordinal)
            && DateTime.TryParseExact(value[..^4], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
            return new(utc, TimeSpan.Zero);
        if (DateTimeOffset.TryParseExact(value, "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)
            || value.Length == 25 && DateTimeOffset.TryParseExact(value.Insert(23, ":"), "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out offset))
            return offset.ToUniversalTime();
        throw ForgeHttp.InvalidResponse();
    }

    private static void ValidateToken(string? token)
    {
        if (token is null || token.Length is < 1 or > 16384 || token.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not ('_' or '-' or '.')))
            throw ForgeHttp.InvalidResponse();
    }
    private static string FullName(string? value)
    {
        var name = ForgeHttp.Name(value, 2, 2);
        return name.Length > 256 || name.Split('/').Any(x => x.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            ? throw ForgeHttp.InvalidResponse() : name;
    }
    // Internal repositories are private to outside readers.
    private static RepositoryVisibility Visibility(string? value) => value switch
    {
        "public" => RepositoryVisibility.Public, "private" or "internal" => RepositoryVisibility.Private, _ => throw ForgeHttp.InvalidResponse()
    };
    private static GitHubRepository ReadRepository(JsonElement root, ForgeOrigin endpoint)
    {
        var id = root.GetProperty("id").GetInt64();
        var name = FullName(root.GetProperty("full_name").GetString());
        if (id <= 0) throw ForgeHttp.InvalidResponse();
        var clone = root.GetProperty("clone_url").GetString();
        if (!string.Equals(clone, endpoint.Origin + "/" + name + ".git", StringComparison.Ordinal)) throw ForgeHttp.InvalidResponse();
        // Servers without "visibility" report only "private".
        var visibility = root.TryGetProperty("visibility", out var value) ? Visibility(value.GetString())
            : root.GetProperty("private").GetBoolean() ? RepositoryVisibility.Private : RepositoryVisibility.Public;
        return new() { ExternalRepositoryId = id, GlobalId = GlobalId(root.GetProperty("node_id").GetString()), FullName = name, CloneUrl = clone!,
            Archived = root.GetProperty("archived").GetBoolean(), Disabled = root.GetProperty("disabled").GetBoolean(),
            Fork = root.GetProperty("fork").GetBoolean(), Visibility = visibility };
    }
    // GitHub documents node IDs as opaque: they are stored as returned, never derived from the numeric ID.
    public static string GlobalId(string? value) =>
        value is { Length: >= 1 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '=' or '+' or '/') ? value : throw ForgeHttp.InvalidResponse();

    private static HttpRequestMessage Request(ForgeOrigin endpoint, HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, new Uri(endpoint.ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        // Payloads carry node IDs in the current format instead of the deprecated one.
        request.Headers.Add(NextGlobalIdHeader, "1");
        return request;
    }
    // GitHub reports exhausted rate limits as 403 or 429 with a zero remaining count or a retry delay; a secondary limit may also be a
    // 403 that only its message names, which blocks the budget scope. Token issuance answers 422 when a requested
    // repository does not exist or is not accessible to the installation.
    private static ForgeFailure Classify(ForgeErrorResponse response)
    {
        var limited = response.Status == HttpStatusCode.TooManyRequests || response.Status == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null || response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0");
        if (!limited && response.Status == HttpStatusCode.Forbidden && response.Body.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase))
        {
            var now = TimeProvider.System.GetUtcNow();
            ForgeLimitScope.Observe(response.Bucket.Observation(ForgeLimitReaders.GitHubSecondary(new() { Status = response.Status, Headers = response.Headers, Now = now }), now));
            limited = true;
        }
        return limited ? ForgeFailure.Of(ForgeErrorCategory.RateLimited)
            : response.Status == HttpStatusCode.UnprocessableEntity ? ForgeFailure.Of(ForgeErrorCategory.NotFound) : ForgeHttp.Classify(response.Status);
    }
}

public sealed record GitHubUser
{
    public required string Login { get; init; }
    public required long Id { get; init; }
    public DateTimeOffset? TokenExpiresAt { get; init; }
}
