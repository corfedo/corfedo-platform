using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Intelligence.Advisories;

namespace Corfedo.Intelligence.Tests.Advisories;

/// <summary>
/// An in-process OSV export: per feed, a listing built from its records (newest first), per-record JSON and an archive
/// built on request, with ETag, x-goog-generation and x-goog-hash headers. Tests replace responses through
/// <see cref="Intercept"/> to inject statuses, timeouts, truncation, hash mismatches and stale objects.
/// </summary>
internal sealed class FakeOsvExport : HttpMessageHandler
{
    public const string BaseUrl = "https://osv.test/osv";

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, (string Listed, byte[] Json)>> _feeds = new(StringComparer.Ordinal);
    private long _generation = 1;

    /// <summary>Returns a replacement response for a request path (feed/name, unescaped), or null to serve normally.</summary>
    public Func<string, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }
    // Observes each request before it is answered.
    public Action<string>? OnRequest { get; set; }
    // When false, conditional listing requests are answered in full.
    public bool Conditional { get; set; } = true;
    public ConcurrentQueue<(string Path, bool Conditional)> Requests { get; } = new();

    /// <summary>Publishes a record; its listing row shows <paramref name="listed"/> or the record's own modified text.</summary>
    public void Put(string feed, JsonObject record, string? listed = null) =>
        Put(feed, record["id"]!.GetValue<string>(), Encoding.UTF8.GetBytes(record.ToJsonString()), listed ?? record["modified"]!.GetValue<string>());

    public void Put(string feed, string id, byte[] json, string listed)
    {
        _feeds.GetOrAdd(feed, _ => new(StringComparer.Ordinal))[id] = (listed, json);
        Interlocked.Increment(ref _generation);
    }

    public void Remove(string feed, string id)
    {
        _feeds[feed].TryRemove(id, out _);
        Interlocked.Increment(ref _generation);
    }

    public byte[] Listing(string feed) => Encoding.UTF8.GetBytes(string.Concat(Records(feed)
        .Select(x => (x.Key, x.Value.Listed, Nanos: OsvTimestamps.TryParse(x.Value.Listed, out var n) ? n : long.MinValue))
        .OrderByDescending(x => x.Nanos).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Listed},{x.Key}\n")));

    public byte[] Archive(string feed)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            foreach (var (id, (_, json)) in Records(feed).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                using var entry = zip.CreateEntry(id + ".json").Open();
                entry.Write(json);
            }
        return buffer.ToArray();
    }

    /// <summary>A 200 response whose headers describe <paramref name="declared"/> while the body is <paramref name="body"/>.</summary>
    public static HttpResponseMessage Object(byte[] body, byte[]? declared = null, string? etag = null)
    {
        declared ??= body;
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentLength = declared.Length;
        response.Headers.TryAddWithoutValidation("x-goog-hash", $"crc32c=AAAAAA==,md5={Convert.ToBase64String(MD5.HashData(declared))}");
        if (etag is not null) response.Headers.ETag = new($"\"{etag}\"");
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath["/osv/".Length..]);
        var conditional = request.Headers.TryGetValues("If-None-Match", out var tags);
        Requests.Enqueue((path, conditional));
        OnRequest?.Invoke(path);
        if (Intercept is not null && await Intercept(path, cancellationToken) is { } replaced) return replaced;
        var slash = path.LastIndexOf('/');
        var (feed, name) = (path[..slash], path[(slash + 1)..]);
        if (!_feeds.ContainsKey(feed)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (name == "modified_id.csv")
        {
            var listing = Listing(feed);
            var etag = Convert.ToHexString(SHA256.HashData(listing))[..16];
            if (Conditional && conditional && tags!.Contains($"\"{etag}\"")) return new HttpResponseMessage(HttpStatusCode.NotModified);
            var response = Object(listing, etag: etag);
            response.Headers.TryAddWithoutValidation("x-goog-generation", Interlocked.Read(ref _generation).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }
        if (name == "all.zip") return Object(Archive(feed));
        return name.EndsWith(".json", StringComparison.Ordinal) && _feeds[feed].TryGetValue(name[..^5], out var record)
            ? Object(record.Json) : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private IEnumerable<KeyValuePair<string, (string Listed, byte[] Json)>> Records(string feed) =>
        _feeds.TryGetValue(feed, out var records) ? records.ToArray() : [];
}
