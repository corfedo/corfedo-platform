using System.Text.Json.Nodes;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Groups;
using Corfedo.Features.Access.Scim.Problems;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// The SCIM endpoint of a workspace's directories at <c>/scim/v2/{directoryId}/</c> on the workspace's host. It is transport only: it hashes
/// the presented bearer token, checks it in memory against the snapshot of the request host's workspace (<see cref="ScimVerificationWorkspace"/>)
/// and runs each accepted request as a system operation of that workspace. A refused request invokes no operation; the store reads PostgreSQL
/// only for a workspace it does not hold.
/// A request without a well-formed credential, or whose credential is refused, receives the same <c>401</c>; any other path under
/// <c>/scim</c> receives <c>404</c>. A request whose effective scheme is not HTTPS is rejected, never redirected, so a credential sent over
/// plain HTTP is not used.
/// </summary>
internal static class ScimEndpoint
{
    public const string PathPrefix = "/scim";
    /// <summary>The largest Users request body read; a SCIM User or PatchOp request is a few kilobytes.</summary>
    public const int MaximumUserBodyBytes = 64 * 1024;
    /// <summary>
    /// The largest Groups request body read. A member reference takes 50 to 85 bytes, so one request carries about 12,000 to 20,000 members.
    /// </summary>
    public const int MaximumGroupBodyBytes = 1024 * 1024;

    internal static void Map(IEndpointRouteBuilder app)
    {
        var scim = app.MapGroup(PathPrefix).AddEndpointFilter(static async (context, next) => context.HttpContext.Request.IsHttps
            ? await next(context) : ScimErrors.Error(StatusCodes.Status400BadRequest, null, "HTTPS is required."));
        var directory = scim.MapGroup("/v2/{directoryId:guid}");

        directory.MapGet("/ServiceProviderConfig", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ReadAsync(directoryId, http, invoker, uri => Json(ScimDiscovery.ServiceProviderConfig(uri)), cancellationToken));
        directory.MapGet("/ResourceTypes", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ReadAsync(directoryId, http, invoker, uri => Json(ScimDiscovery.List(ScimDiscovery.ResourceTypes.Select(x => x.Document(uri)))),
                cancellationToken));
        directory.MapGet("/ResourceTypes/{id}",
            (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
                ReadOneAsync(directoryId, id, ScimDiscovery.ResourceTypes, "resource type", http, invoker, cancellationToken));
        directory.MapGet("/Schemas", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ReadAsync(directoryId, http, invoker, uri => Json(ScimDiscovery.List(ScimDiscovery.Schemas.Select(x => x.Document(uri)))),
                cancellationToken));
        directory.MapGet("/Schemas/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ReadOneAsync(directoryId, id, ScimDiscovery.Schemas, "schema", http, invoker, cancellationToken));

        var users = directory.MapGroup("/Users");
        users.MapGet("", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.User, null, null, async (hash, _) =>
            {
                var query = http.Request.Query;
                var page = await invoker.InvokeSystemAsync(new ListScimUsers
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    Conditions = ScimUserJson.Filter(query["filter"]),
                    StartIndex = Math.Max(1, Number(query["startIndex"], "startIndex") ?? 1),
                    Count = Math.Clamp(Number(query["count"], "count") ?? ScimDiscovery.MaximumResults, 0, ScimDiscovery.MaximumResults),
                }, cancellationToken);
                return (Json(ScimUserJson.List(page, DirectoryUri(http, directoryId))), null);
            }, cancellationToken));
        users.MapGet("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.User, id, null, async (hash, _) => Guid.TryParse(id, out var user)
                ? Answer(await invoker.InvokeSystemAsync(new GetScimUser
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    UserId = user,
                }, cancellationToken), http, directoryId)
                : (null, ScimProblem.NotFound("user")), cancellationToken));
        users.MapPost("", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.User, null, MaximumUserBodyBytes, async (hash, body) =>
                Answer(await invoker.InvokeSystemAsync(new CreateScimUser
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    Values = ScimUserJson.Values(body),
                }, cancellationToken), http, directoryId, created: true), cancellationToken));
        users.MapPut("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.User, id, MaximumUserBodyBytes, async (hash, body) => Guid.TryParse(id, out var user)
                ? Answer(await invoker.InvokeSystemAsync(new ReplaceScimUser
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    UserId = user,
                    Values = ScimUserJson.Values(body),
                }, cancellationToken), http, directoryId)
                : (null, ScimProblem.NotFound("user")), cancellationToken));
        users.MapPatch("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.User, id, MaximumUserBodyBytes, async (hash, body) => Guid.TryParse(id, out var user)
                ? Answer(await invoker.InvokeSystemAsync(new PatchScimUser
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    UserId = user,
                    Operations = ScimUserJson.Patch(body),
                }, cancellationToken), http, directoryId)
                : (null, ScimProblem.NotFound("user")), cancellationToken));
        users.MapDelete("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.User, id, null, async (hash, _) =>
            {
                if (!Guid.TryParse(id, out var user)) return (null, ScimProblem.NotFound("user"));
                var outcome = await invoker.InvokeSystemAsync(new DeleteScimUser
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    UserId = user,
                }, cancellationToken);
                return outcome.Problem is { } problem ? (null, problem) : (Results.NoContent(), null);
            }, cancellationToken));

        var groups = directory.MapGroup("/Groups");
        groups.MapGet("", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.Group, null, null, async (hash, _) =>
            {
                var query = http.Request.Query;
                var members = !ScimGroupJson.ExcludesMembers(query["excludedAttributes"]);
                var page = await invoker.InvokeSystemAsync(new ListScimGroups
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    Conditions = ScimGroupJson.Filter(query["filter"]),
                    Members = members,
                    StartIndex = Math.Max(1, Number(query["startIndex"], "startIndex") ?? 1),
                    Count = Math.Clamp(Number(query["count"], "count") ?? ScimDiscovery.MaximumResults, 0, ScimDiscovery.MaximumResults),
                }, cancellationToken);
                return page.Problem is { } problem ? (null, problem) : (Json(ScimGroupJson.List(page, DirectoryUri(http, directoryId), members)), null);
            }, cancellationToken));
        groups.MapGet("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.Group, id, null, async (hash, _) =>
            {
                if (!Guid.TryParse(id, out var group)) return (null, ScimProblem.NotFound("group"));
                var members = !ScimGroupJson.ExcludesMembers(http.Request.Query["excludedAttributes"]);
                return Answer(await invoker.InvokeSystemAsync(new GetScimGroup
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    GroupId = group,
                    Members = members,
                }, cancellationToken), http, directoryId, members: members);
            }, cancellationToken));
        groups.MapPost("", (Guid directoryId, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.Group, null, MaximumGroupBodyBytes, async (hash, body) =>
                Answer(await invoker.InvokeSystemAsync(new CreateScimGroup
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    Values = ScimGroupJson.Values(body),
                }, cancellationToken), http, directoryId, created: true), cancellationToken));
        groups.MapPut("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.Group, id, MaximumGroupBodyBytes, async (hash, body) => Guid.TryParse(id, out var group)
                ? Answer(await invoker.InvokeSystemAsync(new ReplaceScimGroup
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    GroupId = group,
                    Values = ScimGroupJson.Values(body),
                }, cancellationToken), http, directoryId)
                : (null, ScimProblem.NotFound("group")), cancellationToken));
        groups.MapPatch("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.Group, id, MaximumGroupBodyBytes, async (hash, body) =>
            {
                if (!Guid.TryParse(id, out var group)) return (null, ScimProblem.NotFound("group"));
                var outcome = await invoker.InvokeSystemAsync(new PatchScimGroup
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    GroupId = group,
                    Operations = ScimGroupJson.Patch(body),
                }, cancellationToken);
                // Entra ID and Okta send member changes as PATCH and need no body back.
                return outcome.Problem is { } problem ? (null, problem) : (Results.NoContent(), null);
            }, cancellationToken));
        groups.MapDelete("/{id}", (Guid directoryId, string id, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken) =>
            ResourceAsync(directoryId, http, invoker, ScimResourceKind.Group, id, null, async (hash, _) =>
            {
                if (!Guid.TryParse(id, out var group)) return (null, ScimProblem.NotFound("group"));
                var outcome = await invoker.InvokeSystemAsync(new DeleteScimGroup
                {
                    TenantId = http.RequestHost().Tenant,
                    DirectoryId = directoryId,
                    CredentialHash = hash,
                    Origin = http.RequestOrigin(),
                    GroupId = group,
                }, cancellationToken);
                return outcome.Problem is { } problem ? (null, problem) : (Results.NoContent(), null);
            }, cancellationToken));

        scim.Map("/{**path}", () => ScimErrors.NotFound("Not found."));
    }

    /// <summary>
    /// A Users or Groups request: the credential is checked in memory, a body read within <paramref name="bodyBytes"/> and parsed, and the
    /// operation invoked with the credential's hash. A refused change of an authenticated request is recorded as a directory problem with
    /// the <paramref name="kind"/> of resource, the route's <paramref name="id"/> and the name the body gives; an expected outcome only counts
    /// as the credential's use.
    /// </summary>
    private static async Task<IResult> ResourceAsync(Guid directoryId, HttpContext http, OperationInvoker invoker, ScimResourceKind kind, string? id,
        int? bodyBytes, Func<byte[], JsonNode?, Task<(IResult? Result, ScimProblem? Problem)>> run, CancellationToken cancellationToken)
    {
        byte[] hash;
        ScimProblem problem;
        JsonNode? body = null;
        try
        {
            if (await AcceptedHashAsync(directoryId, http, cancellationToken) is not { } accepted) return ScimErrors.Unauthenticated();
            hash = accepted;
            if (bodyBytes is { } limit) body = await BodyAsync(http, limit, cancellationToken);
            var (result, refused) = await run(hash, body);
            if (result is not null) return result;
            problem = refused!;
        }
        catch (ScimSyntaxException syntax)
        {
            hash = CredentialHash(http)!;
            problem = new()
            {
                Status = syntax.Status,
                ScimType = syntax.ScimType,
                Detail = syntax.Message,
                Cause = syntax.Status == StatusCodes.Status413PayloadTooLarge ? ScimProblemCause.TooLarge : ScimProblemCause.Malformed,
            };
        }
        catch (OperationFailure failure)
        {
            return ScimErrors.From(failure);
        }

        return IsDirectoryProblem(http.Request.Method, problem)
            ? await RecordAsync(directoryId, hash, http, invoker, kind, Guid.TryParse(id, out var resource) ? resource : null, Name(kind, body), problem,
                cancellationToken)
            : await AnswerUsedAsync(directoryId, hash, http, invoker, problem, cancellationToken);
    }

    /// <summary>
    /// Whether the refusal is a directory problem: a refused change with a cause. A missing resource is one only when a change names it;
    /// providers read and delete resources that may be gone as part of looking up and cleaning up.
    /// </summary>
    private static bool IsDirectoryProblem(string method, ScimProblem problem) => problem.Cause is { } cause
        && (cause != ScimProblemCause.NotFound || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method));

    /// <summary>The userName or displayName the request body gives, attribute names compared case-insensitively.</summary>
    private static string? Name(ScimResourceKind kind, JsonNode? body)
    {
        var attribute = kind == ScimResourceKind.User ? "userName" : "displayName";
        return body is JsonObject resource
            && resource.FirstOrDefault(x => string.Equals(x.Key, attribute, StringComparison.OrdinalIgnoreCase)).Value is JsonValue value
            && value.TryGetValue<string>(out var name) ? name : null;
    }

    private static (IResult?, ScimProblem?) Answer(ScimGroupOutcome outcome, HttpContext http, Guid directoryId, bool created = false,
        bool members = true)
    {
        if (outcome.Problem is { } problem) return (null, problem);
        var directory = DirectoryUri(http, directoryId);
        if (created) http.Response.Headers.Location = ScimGroupJson.Location(directory, outcome.Group!.GroupId).AbsoluteUri;
        return (Json(ScimGroupJson.Resource(outcome.Group!, directory, members), created ? StatusCodes.Status201Created : StatusCodes.Status200OK),
            null);
    }

    private static (IResult?, ScimProblem?) Answer(ScimUserOutcome outcome, HttpContext http, Guid directoryId, bool created = false)
    {
        if (outcome.Problem is { } problem) return (null, problem);
        var directory = DirectoryUri(http, directoryId);
        if (created) http.Response.Headers.Location = ScimUserJson.Location(directory, outcome.User!.UserId).AbsoluteUri;
        return (Json(ScimUserJson.Resource(outcome.User!, directory), created ? StatusCodes.Status201Created : StatusCodes.Status200OK), null);
    }

    /// <summary>The request body as JSON, at most <paramref name="limit"/> bytes long; an object that repeats a property name is malformed.</summary>
    private static async Task<JsonNode?> BodyAsync(HttpContext http, int limit, CancellationToken cancellationToken)
    {
        var size = limit % (1024 * 1024) == 0 ? $"{limit / (1024 * 1024)} MiB" : $"{limit / 1024} KiB";
        var tooLarge = new ScimSyntaxException(null, $"The request body is larger than {size}.", StatusCodes.Status413PayloadTooLarge);
        if (http.Request.ContentLength > limit) throw tooLarge;

        using var body = new MemoryStream();
        // The body is read in 16 KiB chunks.
        var buffer = new byte[16 * 1024];
        for (int read; (read = await http.Request.Body.ReadAsync(buffer, cancellationToken)) > 0;)
        {
            if (body.Length + read > limit) throw tooLarge;
            body.Write(buffer, 0, read);
        }

        return ScimJson.Parse(body.ToArray());
    }

    private static int? Number(string? value, string name) => value is null ? null
        : int.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number
        : throw new ScimSyntaxException("invalidValue", $"{name} is an integer.");

    /// <summary>A discovery read: the credential is checked in memory and its use recorded, then <paramref name="answer"/> answers.</summary>
    private static async Task<IResult> ReadAsync(Guid directoryId, HttpContext http, OperationInvoker invoker, Func<Uri, IResult> answer,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await AcceptedHashAsync(directoryId, http, cancellationToken) is not { } hash) return ScimErrors.Unauthenticated();
            await invoker.InvokeSystemAsync(new AuthenticateScimRequest
            {
                TenantId = http.RequestHost().Tenant,
                DirectoryId = directoryId,
                CredentialHash = hash,
            }, cancellationToken);
        }
        catch (OperationFailure failure)
        {
            return ScimErrors.From(failure);
        }

        return answer(DirectoryUri(http, directoryId));
    }

    private static Task<IResult> ReadOneAsync(Guid directoryId, string id, IReadOnlyList<(string Id, Func<Uri, JsonObject> Document)> documents,
        string kind, HttpContext http, OperationInvoker invoker, CancellationToken cancellationToken)
    {
        var found = documents.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)).Document;
        return ReadAsync(directoryId, http, invoker, found is null ? _ => ScimErrors.NotFound($"The {kind} does not exist.") : uri => Json(found(uri)),
            cancellationToken);
    }

    /// <summary>
    /// Answers a refused change of a request whose credential was accepted and records it as a directory problem. A recording that fails is
    /// logged and the request still receives its own error.
    /// </summary>
    private static async Task<IResult> RecordAsync(Guid directoryId, byte[] hash, HttpContext http, OperationInvoker invoker, ScimResourceKind kind,
        Guid? resourceId, string? name, ScimProblem problem, CancellationToken cancellationToken)
    {
        try
        {
            await invoker.InvokeSystemAsync(new RecordScimRequestProblem
            {
                TenantId = http.RequestHost().Tenant,
                DirectoryId = directoryId,
                CredentialHash = hash,
                Cause = problem.Cause!.Value,
                ResourceKind = kind,
                ResourceId = resourceId,
                SubjectName = name,
                Method = http.Request.Method,
                Path = http.Request.Path.Value ?? "/",
                Status = problem.Status,
                ScimType = problem.ScimType,
                Detail = problem.Detail,
            }, cancellationToken);
        }
        catch (OperationFailure failure)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ScimEndpoint))
                .LogWarning(failure, "A SCIM request problem of directory {DirectoryId} was not recorded.", directoryId);
        }

        return ScimErrors.Error(problem.Status, problem.ScimType, problem.Detail);
    }

    /// <summary>
    /// Answers an expected outcome of a request whose credential was accepted, which records only the credential's use: the change that
    /// refused it rolled back. A use that is not recorded is logged and the request still receives its answer.
    /// </summary>
    private static async Task<IResult> AnswerUsedAsync(Guid directoryId, byte[] hash, HttpContext http, OperationInvoker invoker, ScimProblem problem,
        CancellationToken cancellationToken)
    {
        try
        {
            await invoker.InvokeSystemAsync(new AuthenticateScimRequest
            {
                TenantId = http.RequestHost().Tenant,
                DirectoryId = directoryId,
                CredentialHash = hash,
            }, cancellationToken);
        }
        catch (OperationFailure failure)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ScimEndpoint))
                .LogWarning(failure, "The credential use of a SCIM request of directory {DirectoryId} was not recorded.", directoryId);
        }

        return ScimErrors.Error(problem.Status, problem.ScimType, problem.Detail);
    }

    /// <summary>
    /// The SHA-256 hash of the request's bearer token when the snapshot of the request host's workspace accepts it for the directory; null without
    /// a token of the directory credential form or when it is refused. Fails as the snapshot store does when the snapshot is not current.
    /// </summary>
    private static async ValueTask<byte[]?> AcceptedHashAsync(Guid directoryId, HttpContext http, CancellationToken cancellationToken)
    {
        if (CredentialHash(http) is not { } hash) return null;
        var services = http.RequestServices;
        var workspace = await services.GetRequiredService<SnapshotStore<Guid, ScimVerificationWorkspace>>()
            .GetAsync(http.RequestHost().Tenant, cancellationToken);
        return workspace is not null && workspace.Accepts(directoryId, hash, services.GetRequiredService<TimeProvider>().GetUtcNow()) ? hash : null;
    }

    /// <summary>The SHA-256 hash of the request's bearer token; null without a token of the directory credential form.</summary>
    private static byte[]? CredentialHash(HttpContext http)
    {
        var header = http.Request.Headers[HeaderNames.Authorization];
        if (header.Count != 1 || header[0] is not { } value || !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        return ScimCredentials.Hash(value.AsSpan("Bearer ".Length).Trim());
    }

    private static Uri DirectoryUri(HttpContext http, Guid directoryId) =>
        new(http.RequestHost().Origin, ProvisioningRules.BasePath(directoryId).TrimStart('/'));

    private static IResult Json(JsonObject document, int status = StatusCodes.Status200OK) =>
        Results.Text(document.ToJsonString(), ScimErrors.MediaType, statusCode: status);
}
