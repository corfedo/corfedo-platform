using System.Net.WebSockets;
using Corfedo.Testing.Slack;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SlackNet;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

/// <summary>
/// SlackNet configured against a <see cref="SlackFake"/>: Slack's real Web API URLs routed to the fake, tokens read at each
/// call, and WebSockets that trust the fake's certificate.
/// </summary>
public static class SlackNetFixture
{
    public static SlackJsonSettings Json { get; } = Default.JsonSettings();

    public static SlackApiClient Client(HttpClient http, Func<string> botToken, Func<string>? appToken = null, bool retryOnRateLimit = false) =>
        new(Default.Http(Json, () => http), Default.UrlBuilder(Json), Json, new Tokens(botToken), new Tokens(appToken ?? botToken))
        {
            DisableRetryOnRateLimit = !retryOnRateLimit
        };

    /// <summary>A typed request as the arguments of SlackNet's generic <c>Post</c>, named in SlackNet's snake case.</summary>
    public static Dictionary<string, object> Args(object request) =>
        JObject.FromObject(request, JsonSerializer.Create(Json.SerializerSettings)).Properties()
            .Where(property => property.Value.Type != JTokenType.Null).ToDictionary(property => property.Name, property => (object)property.Value);

    public sealed class WebSockets(SlackFake slack) : IWebSocketFactory
    {
        public IWebSocket Create(string uri) =>
            new WebSocketWrapper(new ClientWebSocket { Options = { RemoteCertificateValidationCallback = slack.CertificateValidation } }, uri);
    }

    private sealed class Tokens(Func<string> token) : ISlackApiTokenProvider, ISlackAppLevelTokenProvider
    {
        public Task<string> GetApiToken(SlackApiCallContext context, CancellationToken cancellationToken) => Task.FromResult(token());
        public Task<string> GetAppLevelToken(SlackApiCallContext context, CancellationToken cancellationToken) => Task.FromResult(token());
    }
}

// Typed requests and responses for methods SlackNet does not wrap, sent through its generic Post.
public sealed record StreamAppend(string Channel, string Ts, IReadOnlyList<SlackNet.WebApi.StreamChunk> Chunks);
public sealed record StreamTs(string Channel, string Ts);
