using Corfedo.Contracts.Configuration;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Corfedo.Intelligence.Advisories;

/// <summary>
/// Operator configuration of OSV synchronization. Requests go only to the export base URL and carry no tenant data.
/// </summary>
public sealed record OsvSyncOptions : ISettings
{
    public static string Section => "Intelligence:Advisories";

    // Off stops the dispatcher from requesting any feed, and every feed reports disabled.
    public bool Enabled { get; init; } = true;
    // The public export bucket, a mirror with the same layout, or a test endpoint. Only HTTPS is accepted. Responses must
    // carry Content-Length and an x-goog-hash MD5, as Google Cloud Storage serves them.
    public string BaseUrl { get; init; } = "https://storage.googleapis.com/osv-vulnerabilities";
    // OSV directories to synchronize; null synchronizes every supported feed.
    public string[]? Feeds { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ArchiveTimeout { get; init; } = TimeSpan.FromMinutes(5);
    // Per-feed archive files live here between download and the end of the run.
    public string? TemporaryDirectory { get; init; }

    public Uri BaseUri => new(BaseUrl.TrimEnd('/') + "/");

    public void Validate()
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Intelligence:Advisories:BaseUrl must be an absolute HTTPS URL without credentials, query or fragment.");
        if (RequestTimeout <= TimeSpan.Zero || ArchiveTimeout <= TimeSpan.Zero || Feeds?.Any(string.IsNullOrWhiteSpace) == true)
            throw new InvalidOperationException("Advisories options are invalid.");
        if (Feeds?.FirstOrDefault(x => !AdvisoryCatalogue.Feeds.ContainsKey(x)) is { } unknown)
            throw new InvalidOperationException($"Intelligence:Advisories:Feeds names an unsupported OSV feed: {unknown}.");
    }
}

/// <summary>A failed export request. Retryable failures are transient; the others need a later listing.</summary>
public sealed class OsvExportException(string code, bool retryable) : Exception($"OSV export request failed: {code}.")
{
    public const string Unavailable = "export_unavailable";
    public const string InvalidResponse = "export_invalid_response";
    public const string TooLarge = "export_too_large";
    public const string FeedMissing = "feed_missing";
    public const string RecordMissing = "record_missing";

    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}

/// <summary>A feed listing as one row per record: the record's modification text and ID, in listing order.</summary>
public sealed record OsvListing
{
    public bool NotModified { get; init; }
    public string? ETag { get; init; }
    public long? Generation { get; init; }
    public IReadOnlyList<(string Modified, string Id)> Rows { get; init; } = [];
}

/// <summary>
/// Reads the OSV export over HTTPS: a feed's listing, one record, or a feed's archive. Every body is checked against its
/// Content-Length and the MD5 in x-goog-hash while it streams, and is used only when both match.
/// </summary>
public sealed class OsvExportClient(HttpClient http, OsvSyncOptions options)
{
    public const long MaximumListingBytes = 64L * 1024 * 1024;
    public const long MaximumRecordBytes = 4L * 1024 * 1024;
    public const long MaximumArchiveBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// The feed's listing. With an entity tag the request is conditional and an unchanged listing is NotModified. A missing
    /// feed throws FeedMissing; transport, status and integrity failures throw retryable errors.
    /// </summary>
    public async Task<OsvListing> GetListingAsync(string feed, string? etag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(feed, "modified_id.csv"));
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        return await SendAsync(request, options.RequestTimeout, async (response, ct) =>
        {
            if (response.StatusCode == HttpStatusCode.NotModified) return new OsvListing { NotModified = true, ETag = etag };
            if (response.StatusCode == HttpStatusCode.NotFound) throw new OsvExportException(OsvExportException.FeedMissing, false);
            var rows = new List<(string, string)>();
            await using var body = new VerifiedStream(await response.Content.ReadAsStreamAsync(ct), Expected(response, MaximumListingBytes));
            using var reader = new StreamReader(body, new UTF8Encoding(false, true), false, 64 * 1024);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0) continue;
                var comma = line.IndexOf(',');
                rows.Add(comma < 0 ? (line, "") : (line[..comma], line[(comma + 1)..]));
            }
            body.Verify();
            return new OsvListing { ETag = response.Headers.ETag?.ToString(), Generation = Generation(response), Rows = rows };
        }, cancellationToken);
    }

    /// <summary>One record's JSON. A missing record throws RecordMissing; other failures throw retryable errors.</summary>
    public async Task<byte[]> GetRecordAsync(string feed, string id, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(feed, id + ".json"));
        return await SendAsync(request, options.RequestTimeout, async (response, ct) =>
        {
            if (response.StatusCode == HttpStatusCode.NotFound) throw new OsvExportException(OsvExportException.RecordMissing, false);
            await using var body = new VerifiedStream(await response.Content.ReadAsStreamAsync(ct), Expected(response, MaximumRecordBytes));
            using var copy = new MemoryStream();
            await body.CopyToAsync(copy, ct);
            body.Verify();
            return copy.ToArray();
        }, cancellationToken);
    }

    /// <summary>
    /// Downloads the feed's archive to <paramref name="path"/>, replacing a previous file. The file is complete and verified
    /// when this returns; on failure it is removed.
    /// </summary>
    public async Task DownloadArchiveAsync(string feed, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(feed, "all.zip"));
        try
        {
            await SendAsync(request, options.ArchiveTimeout, async (response, ct) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound) throw new OsvExportException(OsvExportException.FeedMissing, false);
                await using var body = new VerifiedStream(await response.Content.ReadAsStreamAsync(ct), Expected(response, MaximumArchiveBytes));
                await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
                    await body.CopyToAsync(file, 1024 * 1024, ct);
                body.Verify();
                return true;
            }, cancellationToken);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private Uri Address(string feed, string name) => new(options.BaseUri, Uri.EscapeDataString(feed) + "/" + Uri.EscapeDataString(name));

    private async Task<T> SendAsync<T>(HttpRequestMessage request, TimeSpan timeout, Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotModified or HttpStatusCode.NotFound))
                throw new OsvExportException(OsvExportException.Unavailable, true);
            return await read(response, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OsvExportException(OsvExportException.Unavailable, true);
        }
        catch (HttpRequestException)
        {
            throw new OsvExportException(OsvExportException.Unavailable, true);
        }
        catch (IOException)
        {
            throw new OsvExportException(OsvExportException.Unavailable, true);
        }
        catch (DecoderFallbackException)
        {
            throw new OsvExportException(OsvExportException.InvalidResponse, true);
        }
    }

    // The declared length and MD5 of a 200 response.
    private static (long Length, byte[] Md5) Expected(HttpResponseMessage response, long maximum)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not { } length)
            throw new OsvExportException(OsvExportException.InvalidResponse, true);
        if (length > maximum) throw new OsvExportException(OsvExportException.TooLarge, false);
        // x-goog-hash: crc32c=<base64>, md5=<base64>, as one header or several.
        var md5 = response.Headers.TryGetValues("x-goog-hash", out var values)
            ? values.SelectMany(x => x.Split(',')).Select(x => x.Trim()).Where(x => x.StartsWith("md5=", StringComparison.Ordinal))
                .Select(x => x[4..]).FirstOrDefault()
            : null;
        try
        {
            var digest = md5 is null ? null : Convert.FromBase64String(md5);
            return digest is { Length: 16 } ? (length, digest) : throw new OsvExportException(OsvExportException.InvalidResponse, true);
        }
        catch (FormatException)
        {
            throw new OsvExportException(OsvExportException.InvalidResponse, true);
        }
    }

    private static long? Generation(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-goog-generation", out var values)
        && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ? generation : null;

    // Counts and hashes what is read; more bytes than declared fail at once, fewer or a different digest fail Verify.
    private sealed class VerifiedStream(Stream inner, (long Length, byte[] Md5) expected) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private long _read;

        public void Verify()
        {
            if (_read != expected.Length || !CryptographicOperations.FixedTimeEquals(_hash.GetHashAndReset(), expected.Md5))
                throw new OsvExportException(OsvExportException.InvalidResponse, true);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Count(buffer.Span[..read]);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Count(buffer.AsSpan(offset, read));
            return read;
        }

        private void Count(ReadOnlySpan<byte> data)
        {
            _read += data.Length;
            if (_read > expected.Length) throw new OsvExportException(OsvExportException.InvalidResponse, true);
            _hash.AppendData(data);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _hash.Dispose();
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
