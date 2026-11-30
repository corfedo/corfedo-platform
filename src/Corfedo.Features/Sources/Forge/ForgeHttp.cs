using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Engine.Protocol.V1;

namespace Corfedo.Features.Sources.Forge;

/// <summary>
/// Sends forge API requests for every adapter: one per-request timeout, bounded response bodies and no redirects (the primary
/// handler disables them). Transport failures are <see cref="ForgeErrorCategory.Unreachable"/>; bodies that cannot be read as
/// expected are <see cref="ForgeErrorCategory.InvalidResponse"/>. Each adapter classifies its own unexpected statuses.
/// </summary>
public sealed class ForgeHttp(HttpClient http, ForgeExecutionOptions execution)
{
    public const int MaximumResponseBytes = 2 * 1024 * 1024;
    // Error bodies are read only for classification and never leave the classifier.
    private const int MaximumErrorBytes = 16 * 1024;
    public const string UserAgent = "Corfedo-Platform/1.0";

    /// <summary>Sends one request that spends the bucket the adapter declares. The flow's <see cref="ForgeBudget"/> admits the bucket
    /// first; a refused request is not sent and throws <see cref="ForgeBudgetRefusal"/>. The bucket's reader sees every response,
    /// successful or not; its observation, under the bucket's name, is collected by the current <see cref="ForgeLimitScope"/>.</summary>
    public async Task<ForgeResponse> SendAsync(HttpRequestMessage request, HttpStatusCode expected, Func<ForgeErrorResponse, ForgeFailure> classify,
        ForgeBucket bucket, CancellationToken cancellationToken)
    {
        ForgeLimitScope.Admit(bucket);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(execution.RequestTimeout);
        ForgeLimitScope.Sent(bucket);
        if (request.Headers.UserAgent.Count == 0) request.Headers.UserAgent.ParseAdd(UserAgent);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var now = TimeProvider.System.GetUtcNow();
            if (bucket.Reader(new() { Status = response.StatusCode, Headers = response.Headers, Now = now }) is { } reading)
                ForgeLimitScope.Observe(bucket.Observation(reading, now));
            if (response.StatusCode != expected)
            {
                var error = await ReadAsync(response, MaximumErrorBytes, truncate: true, deadline.Token);
                throw classify(new() { Status = response.StatusCode, Headers = response.Headers, Body = Encoding.UTF8.GetString(error), Bucket = bucket });
            }
            if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw InvalidResponse();
            return new(response.Headers, await ReadAsync(response, MaximumResponseBytes, truncate: false, deadline.Token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unreachable("The forge request timed out.");
        }
        catch (HttpRequestException)
        {
            throw Unreachable("The forge could not be reached.");
        }
        catch (IOException)
        {
            throw Unreachable("The forge response could not be read.");
        }
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit, bool truncate, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var bytes = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (bytes.Length + read > limit)
            {
                if (!truncate) throw InvalidResponse();
                bytes.Write(buffer, 0, limit - (int)bytes.Length);
                break;
            }
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }

    /// <summary>The usual meaning of an error status; adapters handle provider-specific statuses before falling back to it.</summary>
    public static ForgeFailure Classify(HttpStatusCode status) => ForgeFailure.Of(status switch
    {
        HttpStatusCode.Unauthorized => ForgeErrorCategory.CredentialRejected,
        HttpStatusCode.Forbidden => ForgeErrorCategory.InsufficientAccess,
        HttpStatusCode.NotFound => ForgeErrorCategory.NotFound,
        HttpStatusCode.TooManyRequests => ForgeErrorCategory.RateLimited,
        >= HttpStatusCode.InternalServerError => ForgeErrorCategory.Unreachable,
        _ => ForgeErrorCategory.InvalidResponse
    });

    public static ForgeFailure InvalidResponse() => ForgeFailure.Of(ForgeErrorCategory.InvalidResponse);

    /// <summary>
    /// The failure of a lookup by forge ID that answered NotFound. Forges answer NotFound both for a deleted repository and for a
    /// private one the credential cannot see, so it means the repository is not reachable through this credential.
    /// </summary>
    public static ForgeFailure RepositoryMissing() => new(ForgeErrorCategory.NotFound, ForgeFailure.Of(ForgeErrorCategory.NotFound).Failure) { RepositoryMissing = true };

    /// <summary>Runs a lookup of one repository by its forge ID, reporting a NotFound answer as <see cref="RepositoryMissing"/>.</summary>
    public static async Task<T> ById<T>(Task<T> lookup)
    {
        try
        {
            return await lookup;
        }
        catch (ForgeFailure error) when (error.Category == ForgeErrorCategory.NotFound && !error.RepositoryMissing)
        {
            throw RepositoryMissing();
        }
    }

    private const string DisabledMessage = "The forge repository is disabled.";
    /// <summary>The repository exists but the forge disabled it; it cannot be resolved or cloned.</summary>
    public static OperationFailure RepositoryDisabled() => new(FailureCode.Conflict, DisabledMessage);
    public static bool IsRepositoryDisabled(OperationFailure failure) => failure.Code == FailureCode.Conflict && failure.Message == DisabledMessage;
    private const string EmptyMessage = "The forge repository has no commits yet.";
    /// <summary>The repository has no commits, so no reference resolves; its first push gives it one.</summary>
    public static OperationFailure RepositoryEmpty() => new(FailureCode.Conflict, EmptyMessage);
    public static bool IsRepositoryEmpty(OperationFailure failure) => failure.Code == FailureCode.Conflict && failure.Message == EmptyMessage;
    private static ForgeFailure Unreachable(string message) => new(ForgeErrorCategory.Unreachable, new(FailureCode.Unavailable, message));

    /// <summary>The credential-free https form of a provider clone URL on the connection's origin, or an invalid-response failure.
    /// Userinfo is removed because Bitbucket and Azure DevOps embed the account name; any other deviation is rejected.</summary>
    public static string CloneUrl(string? value, ForgeOrigin origin)
    {
        if (value is null || value.Length > 2048 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')
            || !Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || url.Query.Length != 0 || url.Fragment.Length != 0 || value.Contains('#') || value.Contains('?')
            || !Uri.TryCreate(origin.Origin, UriKind.Absolute, out var root)
            || !string.Equals(url.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase) || url.Port != root.Port
            || url.AbsolutePath.Length <= 1 || RawPath(value) != url.AbsolutePath)
            throw InvalidResponse();
        return origin.Origin + url.AbsolutePath;
    }

    // The path exactly as the provider wrote it; a path that URI normalization would change (dot segments) is rejected.
    private static string RawPath(string value)
    {
        var authority = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var path = value.IndexOf('/', authority);
        return path < 0 ? "" : value[path..];
    }

    /// <summary>A full lowercase commit SHA (SHA-1 or SHA-256); a requested SHA must be returned unchanged.</summary>
    public static string Commit(string? value, string reference)
    {
        if (value is null || value.Length is not (40 or 64) || !value.All(char.IsAsciiHexDigit)) throw InvalidResponse();
        var commit = value.ToLowerInvariant();
        if (reference.Length is 40 or 64 && reference.All(char.IsAsciiHexDigit) && !string.Equals(reference, commit, StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();
        return commit;
    }

    /// <summary>
    /// A repository name of one or more path segments without empty, dot or control-character segments. The name is an index build
    /// input, so it is at most <see cref="EngineLimits.MaxRepositoryNameBytes"/> UTF-8 bytes.
    /// </summary>
    public static string Name(string? value, int minimumSegments, int maximumSegments)
    {
        if (value is null || value.Length < 3 || value.Any(char.IsControl) || Encoding.UTF8.GetByteCount(value) > EngineLimits.MaxRepositoryNameBytes)
            throw InvalidResponse();
        var segments = value.Split('/');
        if (segments.Length < minimumSegments || segments.Length > maximumSegments
            || segments.Any(x => x.Length == 0 || x is "." or ".." || x.Trim().Length != x.Length || x.Contains('\\')))
            throw InvalidResponse();
        return value;
    }

    /// <summary>A one-based page number from a cursor written by the same adapter.</summary>
    public static int Page(string? cursor, int maximum = 1000) =>
        cursor is null ? 1 : int.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var page)
            && page >= 1 && page <= maximum ? page : throw new OperationFailure(FailureCode.InvalidArgument, "The forge discovery cursor is invalid.");
}

/// <summary>A successful response. Its body is bounded; headers stay readable after the response is disposed.</summary>
public sealed class ForgeResponse(HttpResponseHeaders headers, byte[] body)
{
    public HttpResponseHeaders Headers { get; } = headers;
    public byte[] Body { get; } = body;

    /// <summary>Whether a Link header announces a next page. The link itself is never followed.</summary>
    public bool HasNextLink => Headers.TryGetValues("Link", out var values) && values.Any(x => x.Contains("rel=\"next\"", StringComparison.Ordinal));

    public T Read<T>(Func<JsonElement, T> parse)
    {
        try
        {
            using var document = JsonDocument.Parse(Body, new() { MaxDepth = 32 });
            return parse(document.RootElement);
        }
        catch (Exception error) when (Unreadable(error))
        {
            throw ForgeHttp.InvalidResponse();
        }
    }

    /// <summary>Whether an exception says that a JSON body does not have the expected shape.</summary>
    public static bool Unreadable(Exception error) => error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
        or OverflowException or ArgumentException or IndexOutOfRangeException;
}

/// <summary>An unexpected status with a bounded body and the request's bucket, given only to the adapter's classifier.</summary>
public sealed record ForgeErrorResponse
{
    public required ForgeBucket Bucket { get; init; }
    public required HttpStatusCode Status { get; init; }
    public required HttpResponseHeaders Headers { get; init; }
    public required string Body { get; init; }
}
