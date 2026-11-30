using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Testing.Slack;

/// <summary>
/// A loopback Slack for tests: the Web API methods Corfedo calls, the external upload URL and Socket Mode, on one HTTPS
/// Kestrel host with its own self-signed certificate. Wire shapes follow Slack's documentation (README.md), not a client
/// library. Every Web API call and upload is recorded before it is processed; faults are injected per method.
/// </summary>
public sealed partial class SlackFake : IAsyncDisposable
{
    /// <summary>The method name under which uploads to the external upload URL are recorded and faulted.</summary>
    public const string UploadMethod = "upload";

    private readonly Lock _gate = new();
    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;
    private readonly List<SlackApiCall> _calls = [];
    private readonly Dictionary<string, Queue<SlackFault>> _faults = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SlackFake(WebApplication app, X509Certificate2 certificate)
    {
        _app = app; _certificate = certificate; SocketMode = new SlackSocketMode(this);
    }

    /// <summary>The fake's origin, for example <c>https://127.0.0.1:52011/</c>.</summary>
    public Uri Address { get; private set; } = null!;
    /// <summary>The Web API base address: methods are served at <c>{ApiAddress}{method}</c>.</summary>
    public Uri ApiAddress => new(Address, "api/");
    public SlackSocketMode SocketMode { get; }
    /// <summary>Accepts only the fake's certificate; for <c>ClientWebSocket</c> options and custom handlers.</summary>
    public RemoteCertificateValidationCallback CertificateValidation => (_, certificate, _, _) =>
        certificate is not null && certificate.GetCertHash().AsSpan().SequenceEqual(_certificate.GetCertHash());

    public static async Task<SlackFake> StartAsync()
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
        var fake = new SlackFake(app, certificate);
        try
        {
            app.UseWebSockets();
            app.Map("/api/{method}", fake.HandleApiAsync);
            app.MapPost("/upload/v1/{fileId}", fake.HandleUploadAsync);
            app.Map("/link", fake.SocketMode.HandleAsync);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await app.StartAsync(startup.Token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            fake.Address = new UriBuilder(address) { Host = "127.0.0.1", Path = "/" }.Uri;
            return fake;
        }
        catch { await app.DisposeAsync(); certificate.Dispose(); throw; }
    }

    /// <summary>
    /// A handler that trusts the fake's certificate and sends requests addressed to <c>https://slack.com/</c> to the fake,
    /// so a client keeps Slack's real Web API URLs.
    /// </summary>
    public HttpMessageHandler CreateHttpHandler() => new SlackRouting(Address)
    {
        InnerHandler = new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = CertificateValidation } }
    };

    /// <summary>Queues a fault for the next <paramref name="times"/> calls of <paramref name="method"/>.</summary>
    public void Inject(string method, SlackFault fault, int times = 1)
    {
        lock (_gate)
        {
            if (!_faults.TryGetValue(method, out var queue)) _faults[method] = queue = new();
            for (var i = 0; i < times; i++) queue.Enqueue(fault);
        }
    }

    public IReadOnlyList<SlackApiCall> Calls { get { lock (_gate) return [.. _calls]; } }
    public IReadOnlyList<SlackApiCall> CallsTo(string method) { lock (_gate) return [.. _calls.Where(call => call.Method == method)]; }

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
                throw new TimeoutException("The Slack fake did not reach the expected state in time.");
            }
        }
    }

    internal Lock Gate => _gate;

    internal void Changed()
    {
        TaskCompletionSource previous;
        lock (_gate) { previous = _changed; _changed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        previous.TrySetResult();
    }

    private SlackFault? Record(SlackApiCall call)
    {
        SlackFault? fault;
        lock (_gate)
        {
            _calls.Add(call);
            fault = _faults.TryGetValue(call.Method, out var queue) && queue.TryDequeue(out var next) ? next : null;
        }
        Changed();
        return fault;
    }

    public async ValueTask DisposeAsync()
    {
        SocketMode.AbortAll();
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await _app.StopAsync(shutdown.Token); }
        finally { await _app.DisposeAsync(); _certificate.Dispose(); _idTokenKey.Dispose(); }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Slack fake", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class SlackRouting(Uri fake) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { Host: "slack.com" } uri) request.RequestUri = new Uri(fake, uri.PathAndQuery.TrimStart('/'));
            return base.SendAsync(request, cancellationToken);
        }
    }
}
