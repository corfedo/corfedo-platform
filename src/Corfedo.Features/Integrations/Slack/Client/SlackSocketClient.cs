using System.Net.Security;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SlackNet;
using SlackNet.SocketMode;

namespace Corfedo.Features.Integrations.Slack.Client;

/// <summary>How Socket Mode WebSockets are opened. Tests trust a fake's certificate with <see cref="CertificateValidation"/>.</summary>
public sealed class SlackWebSockets
{
    public RemoteCertificateValidationCallback? CertificateValidation { get; init; }
}

/// <summary>A message Slack sent on a Socket Mode connection.</summary>
public abstract record SlackSocketMessage;

/// <summary>A connection opened; <see cref="AppId"/> is the Slack app the app-level token belongs to.</summary>
public sealed record SlackSocketHello : SlackSocketMessage
{
    public required string? AppId { get; init; }
}

/// <summary>An envelope (<c>events_api</c>, <c>interactive</c>, <c>slash_commands</c>), acknowledged with its envelope ID on its socket.</summary>
public sealed record SlackEnvelope : SlackSocketMessage
{
    public required string EnvelopeId { get; init; }
    public required string Type { get; init; }
    public required JsonObject Payload { get; init; }
    public required int SocketId { get; init; }
}

/// <summary>
/// Creates Socket Mode clients. It makes only <c>apps.connections.open</c> itself, with the app-level token and the same HTTP settings as
/// <see cref="SlackWebApi"/>; the integrations role registers it, since only that role holds connections.
/// </summary>
public sealed class SlackSocketConnector(HttpClient http, SlackWebSockets sockets)
{
    private static readonly SlackJsonSettings Json = Default.JsonSettings();
    private readonly SlackApiClient _client = new(Default.Http(Json, () => http), Default.UrlBuilder(Json), Json, NoToken.Instance, NoToken.Instance)
    {
        DisableRetryOnRateLimit = true
    };

    /// <summary>A client of the app whose app-level token this is; it connects when <see cref="SlackSocketClient.ConnectAsync"/> is called.</summary>
    public SlackSocketClient Client(string appToken) => new(_client.WithAccessToken(appToken), sockets, Json);

    private sealed class NoToken : ISlackApiTokenProvider, ISlackAppLevelTokenProvider
    {
        public static readonly NoToken Instance = new();
        public Task<string> GetApiToken(SlackApiCallContext context, CancellationToken cancellationToken) => Task.FromResult("");
        public Task<string> GetAppLevelToken(SlackApiCallContext context, CancellationToken cancellationToken) => Task.FromResult("");
    }
}

/// <summary>
/// One Socket Mode connection of an app (https://docs.slack.dev/apis/events-api/using-socket-mode) through SlackNet's
/// <c>CoreSocketModeClient</c>, which opens it with <c>apps.connections.open</c> and the app-level token, reconnects after a refresh or a
/// dropped socket, and never acknowledges by itself. Messages are read from Slack's JSON as sent; <c>disconnect</c> is left to SlackNet.
/// The client stops without notice when Slack refuses a reconnection with an error, so its owner watches <see cref="Connected"/>.
/// </summary>
public sealed class SlackSocketClient : IAsyncDisposable
{
    private readonly CoreSocketModeClient _client;
    private readonly System.Threading.Channels.Channel<SlackSocketMessage> _messages =
        System.Threading.Channels.Channel.CreateUnbounded<SlackSocketMessage>(new() { SingleReader = true });
    private readonly IDisposable _subscription;

    internal SlackSocketClient(ISlackApiClient client, SlackWebSockets sockets, SlackJsonSettings json)
    {
        _client = new CoreSocketModeClient(client, new WebSocketFactory(sockets), json, Default.Scheduler, Default.Logger);
        _subscription = _client.RawSocketMessages.Subscribe(raw =>
        {
            if (Parse(raw) is { } message) _messages.Writer.TryWrite(message);
        });
    }

    public ChannelReader<SlackSocketMessage> Messages => _messages.Reader;

    /// <summary>Whether the connection is open or reconnecting.</summary>
    public bool Connected => _client.Connected;

    /// <summary>Opens the connection; a Slack error, such as a revoked app-level token, is a <see cref="SlackCallFailure"/>.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _client.Connect(new SocketModeConnectionOptions { NumberOfConnections = 1 }, cancellationToken);
        }
        catch (SlackException error)
        {
            throw new SlackCallFailure(error.ErrorCode ?? "error", "Slack refused the Socket Mode connection.", inner: error);
        }
        catch (Exception error) when (error is HttpRequestException or WebSocketException)
        {
            throw new SlackCallFailure(SlackCallFailure.Unreachable, "Slack could not be reached.", inner: error);
        }
    }

    public Task AcknowledgeAsync(SlackEnvelope envelope) =>
        _client.Send(envelope.SocketId, new Acknowledgement { EnvelopeId = envelope.EnvelopeId });

    public async ValueTask DisposeAsync()
    {
        await _client.DisconnectAsync();
        _subscription.Dispose();
        _messages.Writer.TryComplete();
        await _client.DisposeAsync();
    }

    private static SlackSocketMessage? Parse(RawSocketMessage raw)
    {
        try
        {
            if (JsonNode.Parse(raw.Message) is not JsonObject message) return null;
            var type = Text(message, "type");
            if (type == "hello") return new SlackSocketHello { AppId = message["connection_info"] is JsonObject info ? Text(info, "app_id") : null };
            return Text(message, "envelope_id") is { Length: > 0 } envelope && type is { Length: > 0 } && message["payload"] is JsonObject payload
                ? new SlackEnvelope { EnvelopeId = envelope, Type = type, Payload = payload, SocketId = raw.SocketId }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject json, string name) => json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed class WebSocketFactory(SlackWebSockets sockets) : IWebSocketFactory
    {
        public IWebSocket Create(string uri) =>
            new WebSocketWrapper(new ClientWebSocket { Options = { RemoteCertificateValidationCallback = sockets.CertificateValidation } }, uri);
    }
}
