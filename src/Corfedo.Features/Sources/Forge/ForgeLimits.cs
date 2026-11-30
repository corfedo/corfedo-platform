using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace Corfedo.Features.Sources.Forge;

/// <summary>
/// One rate-limit observation of a forge response for a provider bucket. Remaining, limit and reset describe the allowance;
/// <see cref="BlockedUntil"/> is a hard wait that every caller of the budget scope honours.
/// </summary>
public sealed record ForgeLimitObservation
{
    public required string Bucket { get; init; }
    public long? Remaining { get; init; }
    public long? Limit { get; init; }
    public DateTimeOffset? ResetAt { get; init; }
    public DateTimeOffset? BlockedUntil { get; init; }
    public required DateTimeOffset ObservedAt { get; init; }
}

/// <summary>The status and headers of a forge response, successful or not, as limit readers receive them.</summary>
public sealed record ForgeLimitResponse
{
    public required HttpStatusCode Status { get; init; }
    public required HttpResponseHeaders Headers { get; init; }
    public required DateTimeOffset Now { get; init; }

    public string? Header(string name) => Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;
    public long? Number(string name) => long.TryParse(Header(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    public DateTimeOffset? EpochSeconds(string name) => Number(name) is { } seconds && seconds is > 0 and < 32_503_680_000
        ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    /// <summary>The time a <c>Retry-After</c> header (delay or HTTP date) asks the client to wait until, on any status.</summary>
    public DateTimeOffset? RetryAfter => Headers.RetryAfter switch
    {
        { Delta: { } delta } when delta >= TimeSpan.Zero => Now + delta,
        { Date: { } date } => date > Now ? date : Now,
        _ => null
    };
}

/// <summary>The numbers a provider's limit headers report for one response: the allowance and a hard wait.</summary>
public sealed record ForgeLimitReading
{
    public long? Remaining { get; init; }
    public long? Limit { get; init; }
    public DateTimeOffset? ResetAt { get; init; }
    public DateTimeOffset? BlockedUntil { get; init; }

    /// <summary>The primary allowance is spent until a reset ahead: the bucket is refused, but the scope is not blocked.</summary>
    public bool Exhausted(DateTimeOffset now) => Remaining == 0 && ResetAt > now;
}

/// <summary>Interprets a provider's limit headers. Every provider at least honours 429 and <c>Retry-After</c>.</summary>
public delegate ForgeLimitReading? ForgeLimitReader(ForgeLimitResponse response);

/// <summary>
/// The provider bucket a request spends and the reader of its limit headers. The adapter declares it for each request; the reading
/// of the response is recorded under its name.
/// </summary>
public sealed record ForgeBucket
{
    /// <summary>Calls charged to no allowance (GitHub App JWT calls): counted, refused only by a hard block of the scope, and their
    /// 429 or <c>Retry-After</c> records one.</summary>
    public static readonly ForgeBucket None = new() { Name = "none", Reader = ForgeLimitReaders.RetryAfterOnly };

    public required string Name { get; init; }
    public required ForgeLimitReader Reader { get; init; }

    public ForgeLimitObservation Observation(ForgeLimitReading reading, DateTimeOffset now) => new()
    {
        Bucket = Name, Remaining = reading.Remaining, Limit = reading.Limit, ResetAt = reading.ResetAt, BlockedUntil = reading.BlockedUntil, ObservedAt = now
    };
}

public static class ForgeLimitReaders
{
    // Waits for a 429 without Retry-After; providers that send the header override it.
    private static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(1);

    /// <summary>Gitea and Forgejo document no limit headers, and calls charged to no allowance have none: a 429 or <c>Retry-After</c>
    /// is a hard wait.</summary>
    public static ForgeLimitReading? RetryAfterOnly(ForgeLimitResponse response) =>
        Blocked(response) is { } until ? new() { BlockedUntil = until } : null;

    /// <summary>
    /// GitHub: <c>x-ratelimit-*</c> of the resource the request spends. An exhausted primary limit is reported as the bucket's numbers
    /// only. A 403 or 429 with <c>Retry-After</c> blocks the scope for the advised time; one without it that is not an exhausted bucket
    /// (a secondary limit, or a 429 without bucket headers) blocks for a minute.
    /// </summary>
    public static ForgeLimitReading? GitHub(ForgeLimitResponse response)
    {
        var reading = new ForgeLimitReading { Remaining = response.Number("x-ratelimit-remaining"), Limit = response.Number("x-ratelimit-limit"),
            ResetAt = response.EpochSeconds("x-ratelimit-reset") };
        var limited = response.Status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests && (reading.Remaining == 0 || response.RetryAfter is not null
            || response.Status == HttpStatusCode.TooManyRequests);
        var blocked = limited ? response.RetryAfter ?? (reading.Exhausted(response.Now) ? null : response.Now + DefaultWait) : null;
        return reading.Remaining is null && blocked is null ? null : reading with { BlockedUntil = blocked };
    }

    /// <summary>
    /// A GitHub secondary limit that only the response names (a 403 message or a GraphQL <c>RATE_LIMITED</c> error with allowance
    /// left and no <c>Retry-After</c>): it blocks for the advised time, at least a minute, with the allowance the headers report.
    /// </summary>
    public static ForgeLimitReading GitHubSecondary(ForgeLimitResponse response) =>
        (GitHub(response) ?? new()) with { BlockedUntil = response.RetryAfter ?? response.Now + DefaultWait };

    /// <summary>
    /// GitLab: <c>RateLimit-Limit</c>, <c>RateLimit-Remaining</c> and <c>RateLimit-Reset</c> (Unix seconds). An exhausted allowance is
    /// reported as the bucket's numbers only; <c>Retry-After</c>, or a 429 that is not an exhausted bucket, blocks the scope.
    /// </summary>
    public static ForgeLimitReading? GitLab(ForgeLimitResponse response)
    {
        var reading = new ForgeLimitReading { Remaining = response.Number("RateLimit-Remaining"), Limit = response.Number("RateLimit-Limit"),
            ResetAt = response.EpochSeconds("RateLimit-Reset") };
        var blocked = response.RetryAfter ?? (reading.Exhausted(response.Now) ? null : Blocked(response));
        return reading.Remaining is null && blocked is null ? null : reading with { BlockedUntil = blocked };
    }

    /// <summary>
    /// Azure DevOps: <c>X-RateLimit-Limit</c>, <c>-Remaining</c> (TSTUs) and <c>-Reset</c> (Unix seconds), sent while a request is
    /// delayed or close to the limit; <c>Retry-After</c> may come with a 200 and is a hard wait. One consumption limit applies per
    /// identity; <c>X-RateLimit-Resource</c> is documented for display only and is not read.
    /// </summary>
    public static ForgeLimitReading? AzureDevOps(ForgeLimitResponse response)
    {
        var remaining = response.Number("X-RateLimit-Remaining");
        var blocked = Blocked(response);
        if (remaining is null && blocked is null) return null;
        return new() { Remaining = remaining, Limit = response.Number("X-RateLimit-Limit"), ResetAt = response.EpochSeconds("X-RateLimit-Reset"), BlockedUntil = blocked };
    }

    /// <summary>
    /// Bitbucket Cloud reports only the hourly <c>X-RateLimit-Limit</c> and <c>X-RateLimit-NearLimit</c> (under 20% left). Near the
    /// limit the allowance is recorded as below the sync reserve until an hour later, because the remaining count and reset are not sent.
    /// </summary>
    public static ForgeLimitReading? Bitbucket(ForgeLimitResponse response)
    {
        var limit = response.Number("X-RateLimit-Limit");
        var blocked = Blocked(response);
        var near = string.Equals(response.Header("X-RateLimit-NearLimit"), "true", StringComparison.OrdinalIgnoreCase);
        if (limit is null && blocked is null) return null;
        return new() { Limit = limit, Remaining = near && limit is { } total ? total / 5 - 1 : null, ResetAt = near ? response.Now.AddHours(1) : null,
            BlockedUntil = blocked };
    }

    private static DateTimeOffset? Blocked(ForgeLimitResponse response) =>
        response.RetryAfter ?? (response.Status == HttpStatusCode.TooManyRequests ? response.Now + DefaultWait : null);
}

/// <summary>
/// The admission rule of one budget scope: its stored throttle rows, updated with every response of the flow it is attached to, and
/// the reserve fraction of the consumer. A request is refused while the scope has a hard block (any bucket's blocked-until ahead),
/// and a request of a bucket is refused until the bucket's reset while the bucket is exhausted or below the reserve of its limit. A
/// bucket never observed, past its reset or without a reported reset is admitted. Requests are never counted locally: only the
/// forge's numbers decide. Thread-safe.
/// </summary>
public sealed class ForgeBudget
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ForgeLimitObservation> _buckets = new(StringComparer.Ordinal);
    private readonly double _reserve;
    private readonly DateTimeOffset _now;
    private DateTimeOffset? _blocked;
    private ForgeBudgetRefusal? _refusal;

    /// <param name="observations">The scope's stored rows as observations.</param>
    /// <param name="reserve">The fraction of a bucket's limit kept back: the sync reserve, or 0 to refuse only exhausted buckets.</param>
    /// <param name="now">The time admission is decided at.</param>
    public ForgeBudget(IEnumerable<ForgeLimitObservation> observations, double reserve, DateTimeOffset now)
    {
        if (reserve is < 0 or >= 1) throw new ArgumentOutOfRangeException(nameof(reserve));
        _reserve = reserve;
        _now = now;
        foreach (var observation in observations) Observe(observation);
    }

    /// <summary>The first refusal of this budget, or null while every request was admitted.</summary>
    public ForgeBudgetRefusal? Refusal { get { lock (_lock) return _refusal; } }

    /// <summary>Takes a newer observation of a bucket and keeps the furthest hard block.</summary>
    public void Observe(ForgeLimitObservation observation)
    {
        lock (_lock)
        {
            if (!_buckets.TryGetValue(observation.Bucket, out var current) || observation.ObservedAt >= current.ObservedAt)
                _buckets[observation.Bucket] = observation with { Limit = observation.Limit ?? current?.Limit };
            if (observation.BlockedUntil > _blocked || _blocked is null) _blocked = observation.BlockedUntil;
        }
    }

    /// <summary>Admits a request of the bucket, or throws <see cref="ForgeBudgetRefusal"/> with the time it may be sent.</summary>
    public void Admit(ForgeBucket bucket)
    {
        lock (_lock)
        {
            if ((_blocked > _now ? _blocked : _buckets.TryGetValue(bucket.Name, out var state) ? Refused(state) : null) is not { } until) return;
            var refusal = new ForgeBudgetRefusal(bucket.Name, until);
            _refusal ??= refusal;
            throw refusal;
        }
    }

    /// <summary>The latest end among the scope's hard block and the buckets this budget refuses; null when it refuses nothing.</summary>
    public DateTimeOffset? RefusesUntil()
    {
        lock (_lock) return _buckets.Values.Select(Refused).Append(_blocked > _now ? _blocked : null).Max();
    }

    // The reset a bucket is refused until: exhausted, or below the reserve of its limit, with the reset ahead.
    private DateTimeOffset? Refused(ForgeLimitObservation state) => state is { Remaining: { } remaining, ResetAt: { } reset } && reset > _now
        && (remaining <= 0 || state.Limit is { } limit && remaining < limit * _reserve) ? reset : null;
}

/// <summary>
/// A request the budget did not admit: it was not sent. A refusal is a wait until <see cref="Until"/>, not a failure of the forge or
/// the connection, so it is never a <see cref="ForgeFailure"/> and never reaches connection health.
/// </summary>
public sealed class ForgeBudgetRefusal(string bucket, DateTimeOffset until) : Exception("The forge rate limit budget refused the request.")
{
    public string Bucket { get; } = bucket;
    public DateTimeOffset Until { get; } = until;
}

/// <summary>
/// Collects the limit observations of the forge calls made in the current asynchronous flow, so the feature that made them can
/// record them for the connection's budget scope, and counts the requests sent per bucket. Adapters never own a database scope. An
/// observation belongs to the innermost scope; a request counts once in every enclosing scope. A scope begun with a
/// <see cref="ForgeBudget"/> admits every request of its flow through it and updates it with every observation; inner scopes inherit
/// it. A flow without a budget admits every request.
/// </summary>
public sealed class ForgeLimitScope : IDisposable
{
    private static readonly AsyncLocal<ForgeLimitScope?> Ambient = new();
    private readonly ForgeLimitScope? _previous;
    private readonly ConcurrentQueue<ForgeLimitObservation> _observations = new();
    private readonly ConcurrentDictionary<string, int> _requests = new(StringComparer.Ordinal);
    private ForgeLimitScope(ForgeBudget? budget)
    {
        _previous = Ambient.Value;
        Budget = budget ?? _previous?.Budget;
    }

    /// <summary>A scope that inherits the enclosing scope's budget, if any.</summary>
    public static ForgeLimitScope Begin() => Begin(null);

    /// <summary>A scope whose requests are admitted through the budget.</summary>
    public static ForgeLimitScope Begin(ForgeBudget? budget)
    {
        var scope = new ForgeLimitScope(budget);
        Ambient.Value = scope;
        return scope;
    }

    /// <summary>The budget the flow's requests are admitted through.</summary>
    public ForgeBudget? Budget { get; }

    internal static void Observe(ForgeLimitObservation observation)
    {
        if (Ambient.Value is not { } scope) return;
        scope._observations.Enqueue(observation);
        scope.Budget?.Observe(observation);
    }

    internal static void Admit(ForgeBucket bucket) => Ambient.Value?.Budget?.Admit(bucket);

    // Every attempted send, including token minting and requests that fail before a response.
    internal static void Sent(ForgeBucket bucket)
    {
        for (var scope = Ambient.Value; scope is not null; scope = scope._previous) scope._requests.AddOrUpdate(bucket.Name, 1, (_, count) => count + 1);
    }

    public IReadOnlyList<ForgeLimitObservation> Observations => [.. _observations];

    /// <summary>The requests sent per bucket, for logs: <c>core=3 graphql=2 none=2</c>, or <c>none</c> without requests.</summary>
    public string Requests => _requests.IsEmpty ? "none"
        : string.Join(' ', _requests.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value.ToString(CultureInfo.InvariantCulture)));

    public void Dispose() => Ambient.Value = _previous;
}
