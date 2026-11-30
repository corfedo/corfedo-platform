using Corfedo.Contracts.Configuration;
using System.Globalization;
using System.Net;

namespace Corfedo.Intelligence.Weaknesses;

/// <summary>Operator configuration of the CWE list import. Requests go only to the archive URL and carry no tenant data.</summary>
public sealed record CweSyncOptions : ISettings
{
    public static string Section => "Intelligence:Weaknesses";

    // Off stops the import; the stored list stays readable.
    public bool Enabled { get; init; } = true;
    // MITRE's latest CWE list as a zipped XML file, a mirror of it, or a test endpoint. Only HTTPS is accepted.
    public string Url { get; init; } = "https://cwe.mitre.org/data/xml/cwec_latest.xml.zip";
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public void Validate()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Intelligence:Weaknesses:Url must be an absolute HTTPS URL without credentials or fragment.");
        if (RequestTimeout <= TimeSpan.Zero) throw new InvalidOperationException("Intelligence:Weaknesses:RequestTimeout must be positive.");
    }
}

/// <summary>A failed archive request. Retryable failures are transient; the others need operator attention.</summary>
public sealed class CweCatalogueException(string code, bool retryable) : Exception($"CWE list request failed: {code}.")
{
    public const string Unavailable = "catalogue_unavailable";
    public const string InvalidResponse = "catalogue_invalid_response";
    public const string TooLarge = "catalogue_too_large";
    public const string Missing = "catalogue_missing";

    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}

/// <summary>The archive, or NotModified when it is unchanged since the given Last-Modified value.</summary>
public sealed record CweDownload
{
    public bool NotModified { get; init; }
    public string? LastModified { get; init; }
    public byte[] Archive { get; init; } = [];
}

/// <summary>Downloads MITRE's zipped CWE list over HTTPS. The body is used only when its length matches Content-Length.</summary>
public sealed class CweCatalogueClient(HttpClient http, CweSyncOptions options)
{
    public const long MaximumArchiveBytes = 64L * 1024 * 1024;

    /// <summary>
    /// The archive. With a Last-Modified value the request is conditional and an unchanged archive is NotModified. A missing
    /// archive throws Missing; transport, status and length failures throw retryable errors.
    /// </summary>
    public async Task<CweDownload> GetAsync(string? lastModified, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, options.Url);
        if (lastModified is not null) request.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotModified) return new() { NotModified = true, LastModified = lastModified };
            if (response.StatusCode == HttpStatusCode.NotFound) throw new CweCatalogueException(CweCatalogueException.Missing, false);
            if (response.StatusCode != HttpStatusCode.OK) throw new CweCatalogueException(CweCatalogueException.Unavailable, true);
            if (response.Content.Headers.ContentLength is not { } length) throw new CweCatalogueException(CweCatalogueException.InvalidResponse, true);
            if (length > MaximumArchiveBytes) throw new CweCatalogueException(CweCatalogueException.TooLarge, false);
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            var archive = new byte[length];
            var read = 0;
            while (read < length && await body.ReadAsync(archive.AsMemory(read), deadline.Token) is var n and > 0) read += n;
            if (read != length || await body.ReadAsync(new byte[1], deadline.Token) != 0)
                throw new CweCatalogueException(CweCatalogueException.InvalidResponse, true);
            return new() { Archive = archive, LastModified = response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture) };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CweCatalogueException(CweCatalogueException.Unavailable, true);
        }
        catch (HttpRequestException)
        {
            throw new CweCatalogueException(CweCatalogueException.Unavailable, true);
        }
        catch (IOException)
        {
            throw new CweCatalogueException(CweCatalogueException.Unavailable, true);
        }
    }
}
