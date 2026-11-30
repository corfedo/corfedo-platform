using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Testing.Teams;

/// <summary>
/// A loopback Microsoft Teams for tests: the Bot Connector a bot calls, the Entra endpoints it takes tokens from and signs users in
/// with, and the Bot Framework OpenID metadata its ingress verifies with, on one HTTPS Kestrel host with its own self-signed
/// certificate. Wire shapes follow Microsoft's documentation and the activities recorded in a live tenant (README.md), not a
/// client library. Every request is recorded before it is processed; faults are injected per operation.
/// </summary>
public sealed partial class TeamsFake : IAsyncDisposable
{
    /// <summary>Hosts the fake serves under their real names through <see cref="CreateHttpHandler"/>.</summary>
    public const string EntraHost = "login.microsoftonline.com", BotFrameworkHost = "login.botframework.com", ConnectorHost = "smba.trafficmanager.net";

    private readonly Lock _gate = new();
    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;
    private readonly TimeProvider _time;
    private readonly List<TeamsApiCall> _calls = [];
    private readonly Dictionary<string, Queue<TeamsFault>> _faults = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TeamsFake(WebApplication app, X509Certificate2 certificate, TimeProvider time)
    {
        _app = app; _certificate = certificate; _time = time;
        _nextActivityId = time.GetUtcNow().ToUnixTimeMilliseconds();
    }

    /// <summary>The fake's origin, for example <c>https://127.0.0.1:52011/</c>.</summary>
    public Uri Address { get; private set; } = null!;
    public TimeProvider Time => _time;
    /// <summary>Accepts only the fake's certificate; for custom handlers.</summary>
    public RemoteCertificateValidationCallback CertificateValidation => (_, certificate, _, _) =>
        certificate is not null && certificate.GetCertHash().AsSpan().SequenceEqual(_certificate.GetCertHash());

    /// <summary>Starts the fake on a loopback port; <paramref name="time"/> drives token lifetimes, stream limits and rate limits.</summary>
    public static async Task<TeamsFake> StartAsync(TimeProvider? time = null)
    {
        var certificate = CreateCertificate();
        var builder = WebApplication.CreateBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = HttpProtocols.Http1;
            listen.UseHttps(certificate);
        }));
        var app = builder.Build();
        var fake = new TeamsFake(app, certificate, time ?? TimeProvider.System);
        try
        {
            app.Run(fake.DispatchAsync);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await app.StartAsync(startup.Token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            fake.Address = new UriBuilder(address) { Host = "127.0.0.1", Path = "/" }.Uri;
            return fake;
        }
        catch { await app.DisposeAsync(); certificate.Dispose(); throw; }
    }

    /// <summary>
    /// A handler that trusts the fake's certificate and sends requests addressed to <see cref="EntraHost"/>,
    /// <see cref="BotFrameworkHost"/> and <see cref="ConnectorHost"/> to the fake, so clients keep Microsoft's URLs.
    /// </summary>
    public HttpMessageHandler CreateHttpHandler() => new TeamsRouting(Address)
    {
        InnerHandler = new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = CertificateValidation } }
    };

    /// <summary>A Bot Connector service URL of a tenant, as activities carry it: <c>{Address}{region}/{tenant}/</c>.</summary>
    public Uri ServiceUrl(string tenantId, string region = "amer") => new(Address, $"{region}/{tenantId}/");

    /// <summary>Queues a fault for the next <paramref name="times"/> calls of <paramref name="operation"/> (<see cref="TeamsOperations"/>).</summary>
    public void Inject(string operation, TeamsFault fault, int times = 1)
    {
        lock (_gate)
        {
            if (!_faults.TryGetValue(operation, out var queue)) _faults[operation] = queue = new();
            for (var i = 0; i < times; i++) queue.Enqueue(fault);
        }
    }

    public IReadOnlyList<TeamsApiCall> Calls { get { lock (_gate) return [.. _calls]; } }
    public IReadOnlyList<TeamsApiCall> CallsTo(string operation) { lock (_gate) return [.. _calls.Where(call => call.Operation == operation)]; }

    /// <summary>Waits until <paramref name="condition"/> holds; it is evaluated after every recorded change.</summary>
    public async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        using var expiry = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            Task changed;
            lock (_gate) { if (condition()) return; changed = _changed.Task; }
            try { await changed.WaitAsync(expiry.Token); }
            catch (OperationCanceledException) when (expiry.IsCancellationRequested)
            {
                throw new TimeoutException("The Teams fake did not reach the expected state in time.");
            }
        }
    }

    private void Changed()
    {
        TaskCompletionSource previous;
        lock (_gate) { previous = _changed; _changed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        previous.TrySetResult();
    }

    private async Task DispatchAsync(HttpContext context)
    {
        // The raw target keeps escaped separators, so each segment is unescaped on its own: conversation IDs contain ':', ';' and '='.
        var raw = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var pathPart = raw.Split('?', 2)[0];
        var segments = pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var body = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
        var route = Route(context.Request.Method, segments);
        var bearer = context.Request.Headers.Authorization.ToString() is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal)
            ? header["Bearer ".Length..] : null;
        var call = new TeamsApiCall
        {
            Operation = route.Operation, HttpMethod = context.Request.Method, Path = pathPart, Query = context.Request.QueryString.Value ?? "",
            BearerToken = bearer, Body = body, ReceivedAt = _time.GetUtcNow()
        };
        TeamsFault? fault;
        lock (_gate)
        {
            _calls.Add(call);
            fault = _faults.TryGetValue(route.Operation, out var queue) && queue.TryDequeue(out var next) ? next : null;
        }
        Changed();
        switch (fault)
        {
            case TeamsFault.Throttle throttle:
                await Throttled(throttle.RetryAfter).ExecuteAsync(context);
                return;
            case TeamsFault.ErrorResponse error:
                await ConnectorError(error.Status, error.Code, error.Message).ExecuteAsync(context);
                return;
            case TeamsFault.Delayed delayed:
                await Task.Delay(delayed.Duration, context.RequestAborted);
                break;
        }
        IResult result;
        // A failure of the fake itself is a 500 with the exception, so a test shows it rather than a client's retry message.
        try { result = route.Handle is null ? Results.NotFound() : route.Handle(context, call, segments); }
        catch (Exception exception) { result = Results.Text(exception.ToString(), statusCode: 500); }
        Changed();
        if (fault is TeamsFault.Dropped) { context.Abort(); return; }
        await result.ExecuteAsync(context);
    }

    private (string Operation, Func<HttpContext, TeamsApiCall, string[], IResult>? Handle) Route(string method, string[] s)
    {
        if (s is ["v1", ".well-known", "openidconfiguration"]) return (TeamsOperations.Metadata, (_, _, _) => BotFrameworkMetadata());
        if (s is ["v1", ".well-known", "keys"]) return (TeamsOperations.Metadata, (_, _, _) => BotFrameworkKeys());
        if (s.Length >= 3 && s[2] == "v3") return ConnectorRoute(method, s);
        return EntraRoute(method, s);
    }

    internal static JsonObject? ParseObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    internal static string? Text(JsonNode? node, string name) =>
        node is JsonObject obj && obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static IResult Json(JsonNode body, int status = 200) => Results.Content(body.ToJsonString(), "application/json", Encoding.UTF8, status);

    /// <summary>A Bot Connector error body, as Teams sends it.</summary>
    internal static IResult ConnectorError(int status, string code, string message) =>
        Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, status);

    private static IResult Throttled(TimeSpan retryAfter) => new ThrottledResult(retryAfter);

    private sealed class ThrottledResult(TimeSpan retryAfter) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("\"API calls quota exceeded\"");
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await _app.StopAsync(shutdown.Token); }
        finally
        {
            await _app.DisposeAsync(); _certificate.Dispose();
            _botFrameworkKey.Dispose(); _unendorsedKey.Dispose(); _unknownKey.Dispose(); _entraKey.Dispose();
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Teams fake", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class TeamsRouting(Uri fake) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { Host: EntraHost or BotFrameworkHost or ConnectorHost } uri)
                request.RequestUri = new Uri(fake, uri.PathAndQuery.TrimStart('/'));
            return base.SendAsync(request, cancellationToken);
        }
    }
}
