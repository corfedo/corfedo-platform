using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>An organization-scoped personal access token and its organization. Global PATs are not supported.</summary>
public sealed record AzureDevOpsTokenCredential : ForgeCredential
{
    public required string Organization { get; init; }
    public required string Token { get; init; }
    public override string ToString() => "AzureDevOpsTokenCredential { [redacted] }";
    public void Validate()
    {
        if (!ValidToken(Token) || !AzureDevOpsTokenAdapter.ValidOrganization(Organization))
            throw new OperationFailure(FailureCode.InvalidArgument, "An Azure DevOps organization name and a token of printable characters are required.");
    }
}

/// <summary>
/// Azure DevOps Services personal access tokens. The API takes the token over HTTP Basic with an empty username and Git accepts any
/// non-empty username. A rejected token is answered with 401, 203 or a redirect to sign-in. Repository names are
/// <c>organization/project/repository</c>; the organization comes from the credential.
/// </summary>
public sealed class AzureDevOpsTokenAdapter(ForgeHttp http, ForgeOrigins origins) : IForgeAdapter
{
    public const string ApiVersion = "7.1";
    public const int PageSize = 100;
    /// <summary>One global consumption limit applies per identity, whatever the endpoint.</summary>
    private static readonly ForgeBucket Api = new() { Name = "api", Reader = ForgeLimitReaders.AzureDevOps };
    public ForgeCredentialKind Kind => ForgeCredentialKind.AzureDevOpsToken;
    public ForgeCapabilities Capabilities => ForgeCapabilities.None;
    public ForgeCredential Decode(ReadOnlySpan<byte> payload) => ForgeCredential.Read<AzureDevOpsTokenCredential>(payload, x => x.Validate());
    public byte[] Encode(ForgeCredential credential) => JsonSerializer.SerializeToUtf8Bytes(Token(credential));

    public async Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken)
    {
        await SendAsync(origin, credential, "_apis/projects?$top=1", cancellationToken);
        return new() { BudgetScope = BudgetScope(origin, credential) };
    }
    // Usage is limited per identity and organization; the identity is not read, so equal tokens share a budget.
    public string BudgetScope(string origin, ForgeCredential credential)
    {
        var token = Token(credential);
        return ForgeCredential.TokenBudgetScope(origin, token.Organization.ToLowerInvariant(), token.Token);
    }

    /// <summary>The organization's repositories, or with an owner (<c>organization/project</c>) the project's, ordered by ID and paged
    /// with an offset cursor. The provider listing is not paginated, so each page reads it again and it must fit the response bound.</summary>
    public async Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
    {
        var organization = Token(credential).Organization;
        var project = Project(owner, organization);
        var page = ForgeHttp.Page(cursor);
        var endpoint = origins.Get(ForgeProvider.AzureDevOps, origin);
        var response = await SendAsync(origin, credential, (project is null ? "" : Uri.EscapeDataString(project) + "/") + "_apis/git/repositories", cancellationToken);
        var repositories = response.Read(root => root.GetProperty("value").EnumerateArray().Select(x => Map(x, endpoint, organization)).ToArray());
        if (repositories.Select(x => x.ExternalRepositoryId).Distinct().Count() != repositories.Length) throw ForgeHttp.InvalidResponse();
        var ordered = repositories.OrderBy(x => x.ExternalRepositoryId, StringComparer.Ordinal).Skip((page - 1) * PageSize).Take(PageSize + 1).ToArray();
        return new() { Repositories = Array.AsReadOnly(ordered.Take(PageSize).ToArray()),
            NextCursor = ordered.Length > PageSize ? (page + 1).ToString(CultureInfo.InvariantCulture) : null };
    }

    public async Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository,
        string reference, CancellationToken cancellationToken)
    {
        RepositoryIndexSettings.ValidateRef(reference);
        var (current, defaultBranch) = await RepositoryAsync(origin, credential, repository.ExternalRepositoryId, cancellationToken);
        // Azure DevOps reports a default branch for every repository with commits.
        if (defaultBranch is null) throw ForgeHttp.RepositoryEmpty();
        var root = $"_apis/git/repositories/{current.ExternalRepositoryId}/";
        var name = reference == "HEAD" ? defaultBranch : reference;
        string? commit;
        if (name.StartsWith("refs/", StringComparison.Ordinal))
        {
            // The filter is a prefix match; only the exact name counts. Annotated tags report their commit as peeledObjectId.
            var response = await SendAsync(origin, credential, root + "refs?peelTags=true&filter=" + Uri.EscapeDataString(name["refs/".Length..]), cancellationToken);
            commit = response.Read(value =>
            {
                var match = value.GetProperty("value").EnumerateArray().Where(x => x.GetProperty("name").GetString() == name).ToArray();
                if (match.Length == 0) throw ForgeFailure.Of(ForgeErrorCategory.NotFound);
                if (match.Length > 1) throw ForgeHttp.InvalidResponse();
                return match[0].TryGetProperty("peeledObjectId", out var peeled) && peeled.ValueKind == JsonValueKind.String
                    ? peeled.GetString() : match[0].GetProperty("objectId").GetString();
            });
        }
        else commit = (await SendAsync(origin, credential, root + "commits/" + name, cancellationToken)).Read(value => value.GetProperty("commitId").GetString());
        return new() { Repository = current, Commit = ForgeHttp.Commit(commit, reference) };
    }

    public async Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
    {
        var (current, _) = await RepositoryAsync(origin, credential, repository.ExternalRepositoryId, cancellationToken);
        return new() { Repository = current, Credential = new() { Username = "pat", Password = Token(credential).Token } };
    }

    /// <summary>A repository named <c>organization/project/repository</c> or by its web or clone URL (<c>…/_git/repository</c>).</summary>
    public string ParseReference(string origin, string text) => ForgeReferences.Parse(origin, text, 3, 3, name =>
    {
        if (!ValidOrganization(name.Split('/')[0])) throw new OperationFailure(FailureCode.InvalidArgument, "An Azure DevOps repository is named organization/project/repository.");
    }, segments => segments.Length == 4 && segments[2] == "_git" ? [segments[0], segments[1], segments[3]] : segments.Contains("_git") ? null : segments);

    public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names,
        Func<bool> proceed, CancellationToken cancellationToken)
    {
        var organization = Token(credential).Organization;
        return ForgeLookup.RunAsync(names, proceed, async (name, ct) =>
        {
            var segments = name.Split('/');
            if (segments.Length != 3 || !string.Equals(segments[0], organization, StringComparison.OrdinalIgnoreCase))
                throw ForgeFailure.Of(ForgeErrorCategory.NotFound);
            var response = await SendAsync(origin, credential, $"{Uri.EscapeDataString(segments[1])}/_apis/git/repositories/{Uri.EscapeDataString(segments[2])}", ct);
            return response.Read(root => Map(root, origins.Get(ForgeProvider.AzureDevOps, origin), organization));
        }, cancellationToken);
    }

    private async Task<(ForgeRepository Repository, string? DefaultBranch)> RepositoryAsync(string origin, ForgeCredential credential, string id,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(id, "D", out var guid) || guid.ToString("D") != id)
            throw new OperationFailure(FailureCode.InvalidArgument, "An Azure DevOps repository GUID is required.");
        var response = await ForgeHttp.ById(SendAsync(origin, credential, "_apis/git/repositories/" + id, cancellationToken));
        var organization = Token(credential).Organization;
        var (repository, branch) = response.Read(root => (Map(root, origins.Get(ForgeProvider.AzureDevOps, origin), organization),
            root.TryGetProperty("defaultBranch", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null));
        if (repository.ExternalRepositoryId != id) throw ForgeHttp.InvalidResponse();
        if (repository.Disabled) throw ForgeHttp.RepositoryDisabled();
        if (branch is not null && !branch.StartsWith("refs/heads/", StringComparison.Ordinal)) throw ForgeHttp.InvalidResponse();
        return (repository, branch);
    }

    internal static ForgeRepository Map(JsonElement root, ForgeOrigin endpoint, string organization)
    {
        var id = root.GetProperty("id").GetString();
        if (!Guid.TryParseExact(id, "D", out var guid)) throw ForgeHttp.InvalidResponse();
        var project = root.GetProperty("project");
        var name = ForgeHttp.Name(organization + "/" + project.GetProperty("name").GetString() + "/" + root.GetProperty("name").GetString(), 3, 3);
        // The clone URL embeds the organization as userinfo; it is removed and the path must name this organization.
        var clone = ForgeHttp.CloneUrl(root.GetProperty("remoteUrl").GetString(), endpoint);
        if (!clone.StartsWith(endpoint.Origin + "/" + Uri.EscapeDataString(organization) + "/", StringComparison.OrdinalIgnoreCase)) throw ForgeHttp.InvalidResponse();
        return new()
        {
            ExternalRepositoryId = guid.ToString("D"), Name = name, CloneUrl = clone, Archived = false,
            Disabled = root.TryGetProperty("isDisabled", out var disabled) && disabled.GetBoolean(),
            Fork = root.TryGetProperty("isFork", out var fork) && fork.ValueKind == JsonValueKind.True,
            Visibility = project.TryGetProperty("visibility", out var visibility) && visibility.GetString() == "public" ? RepositoryVisibility.Public : RepositoryVisibility.Private
        };
    }

    private async Task<ForgeResponse> SendAsync(string origin, ForgeCredential credential, string path, CancellationToken cancellationToken)
    {
        var token = Token(credential);
        var separator = path.Contains('?') ? '&' : '?';
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origins.Get(ForgeProvider.AzureDevOps, origin).ApiBase,
            Uri.EscapeDataString(token.Organization) + "/" + path + separator + "api-version=" + ApiVersion));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + token.Token)));
        request.Headers.Accept.ParseAdd("application/json");
        return await http.SendAsync(request, HttpStatusCode.OK, Classify, Api, cancellationToken);
    }

    // A rejected token is not always a 401: Azure DevOps also answers 203 with a sign-in page or redirects to sign-in.
    private static ForgeFailure Classify(ForgeErrorResponse response) =>
        response.Status is HttpStatusCode.NonAuthoritativeInformation or HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect ? ForgeFailure.Of(ForgeErrorCategory.CredentialRejected) : ForgeHttp.Classify(response.Status);

    // An owner is the organization itself (its whole listing) or organization/project.
    private static string? Project(string? owner, string organization)
    {
        if (owner is null) return null;
        var segments = owner.Split('/');
        if (segments.Length > 2 || !string.Equals(segments[0], organization, StringComparison.OrdinalIgnoreCase))
            throw new OperationFailure(FailureCode.InvalidArgument, "An Azure DevOps owner is the connection's organization or organization/project.");
        return segments.Length == 2 ? segments[1] : null;
    }

    internal static bool ValidOrganization(string? value) =>
        value is { Length: >= 1 and <= 50 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && value[0] != '-' && value[^1] != '-';
    private static AzureDevOpsTokenCredential Token(ForgeCredential credential) => credential as AzureDevOpsTokenCredential
        ?? throw new OperationFailure(FailureCode.InvalidArgument, "An Azure DevOps token credential is required.");
}
