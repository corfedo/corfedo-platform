using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Corfedo.Testing.Teams;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Http;

namespace Corfedo.Features.Tests.Integrations.Teams.Client;

/// <summary>
/// <c>Microsoft.Teams.Core</c>'s <see cref="ConversationClient"/> over one <see cref="HttpClient"/> whose handlers attach each call's
/// app token and turn a refused response into <see cref="TeamsRefusal"/>, and MSAL confidential clients against a <see cref="TeamsFake"/>.
/// </summary>
public static class TeamsClientFixture
{
    public static ConversationClient Conversations(TeamsFake fake, Func<string, Task<string>> token, bool typedFailures = true)
    {
        HttpMessageHandler handler = new BotToken(token) { InnerHandler = fake.CreateHttpHandler() };
        if (typedFailures) handler = new Refusals { InnerHandler = handler };
        return new ConversationClient(new HttpClient(handler), NullLogger<ConversationClient>.Instance);
    }

    /// <summary>
    /// A stream's opening or update activity. The package's <c>StreamingActivityInput</c> and its builder have internal constructors
    /// (they serve its <c>TeamsStreamingWriter</c>), so a <c>typing</c> message input carries the stream entity.
    /// </summary>
    public static MessageActivityInput Typing(string text, StreamType type, string? streamId, int sequence) =>
        new MessageActivityInput { Type = "typing" }.WithText(text).AddEntity(new StreamInfoEntity { StreamType = type, StreamId = streamId, StreamSequence = sequence });

    /// <summary>The per-call context that tells the token handler which app the call acts as.</summary>
    public static BotRequestContext As(TeamsBot bot) => BotRequestContext.FromBotAppId(bot.AppId)!;

    /// <summary>One confidential client per app credential, against the app's home tenant, over the fake.</summary>
    public static IConfidentialClientApplication Msal(TeamsFake fake, TeamsBot bot, string? secret = null, X509Certificate2? certificate = null, string? tenant = null)
    {
        var builder = ConfidentialClientApplicationBuilder.Create(bot.AppId)
            .WithAuthority($"https://{TeamsFake.EntraHost}/{tenant ?? bot.HomeTenantId}")
            .WithHttpClientFactory(new HttpFactory(fake));
        builder = certificate is not null ? builder.WithCertificate(certificate) : builder.WithClientSecret(secret!);
        return builder.Build();
    }

    public static Task<AuthenticationResult> AppToken(IConfidentialClientApplication msal, CancellationToken cancellationToken) =>
        msal.AcquireTokenForClient([TeamsFake.BotFrameworkAudience + "/.default"]).ExecuteAsync(cancellationToken);

    private sealed class HttpFactory(TeamsFake fake) : IMsalHttpClientFactory
    {
        private readonly HttpClient _http = new(fake.CreateHttpHandler());
        public HttpClient GetHttpClient() => _http;
    }

    /// <summary>Reads the app ID the package stamps on the request from <see cref="BotRequestContext"/> and sends its token.</summary>
    private sealed class BotToken(Func<string, Task<string>> token) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Options.TryGetValue(new HttpRequestOptionsKey<object>(BotRequestContext.BotAppIdKey), out var appId) && appId is string id)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(id));
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Turns a refused response into <see cref="TeamsRefusal"/> before the package reads it.</summary>
    private sealed class Refusals : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                JsonNode? error = null;
                try { error = JsonNode.Parse(body) is JsonObject json ? json["error"] : null; } catch (System.Text.Json.JsonException) { }
                throw new TeamsRefusal(response.StatusCode, (string?)error?["code"], (string?)error?["message"] ?? body,
                    response.Headers.RetryAfter?.Delta);
            }
        }
    }
}

/// <summary>A Bot Connector refusal: the status, Teams' error code and message, and <c>Retry-After</c>.</summary>
public sealed class TeamsRefusal(HttpStatusCode status, string? code, string message, TimeSpan? retryAfter)
    : Exception($"Teams refused the call: {(int)status} {code} {message}")
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;
    public string Reason { get; } = message;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
