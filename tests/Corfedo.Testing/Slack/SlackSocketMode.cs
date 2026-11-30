using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Testing.Slack;

/// <summary>
/// Socket Mode (https://docs.slack.dev/apis/events-api/using-socket-mode): <c>apps.connections.open</c> issues a single-use
/// ticket URL; each WebSocket receives <c>hello</c>, then envelopes, and acknowledges them with their <c>envelope_id</c>.
/// An envelope not acknowledged within <see cref="RedeliveryTimeout"/> is sent again, to any open connection of the app.
/// </summary>
public sealed class SlackSocketMode
{
    public const string EventsApi = "events_api";
    public const string Interactive = "interactive";
    public const string SlashCommands = "slash_commands";

    private readonly SlackFake _fake;
    private readonly Dictionary<string, string> _tickets = [];
    private readonly List<SlackSocketConnection> _connections = [];
    private readonly List<SlackSocketEnvelope> _envelopes = [];
    private readonly List<SlackSocketAck> _acknowledgements = [];
    private readonly Dictionary<string, PendingEnvelope> _pending = [];
    private int _refuseNext, _refused, _nextConnection;

    internal SlackSocketMode(SlackFake fake) => _fake = fake;

    /// <summary>Open connections allowed per app; Slack documents up to 10.</summary>
    public int ConnectionLimit { get; set; } = 10;
    public TimeSpan RedeliveryTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public int MaxRedeliveries { get; set; } = 3;

    public IReadOnlyList<SlackSocketConnection> Connections { get { lock (_fake.Gate) return [.. _connections]; } }
    /// <summary>Every envelope sent, redeliveries included.</summary>
    public IReadOnlyList<SlackSocketEnvelope> Envelopes { get { lock (_fake.Gate) return [.. _envelopes]; } }
    public IReadOnlyList<SlackSocketAck> Acknowledgements { get { lock (_fake.Gate) return [.. _acknowledgements]; } }
    public int RefusedConnections { get { lock (_fake.Gate) return _refused; } }

    /// <summary>Refuses the next WebSocket handshakes, as when Slack still counts connections it has not released.</summary>
    public void RefuseNextConnections(int count = 1) { lock (_fake.Gate) _refuseNext += count; }

    /// <summary>Sends an envelope to <paramref name="connection"/>, or to the app's next open connection, and returns its ID.</summary>
    public async Task<string> SendAsync(string appId, string type, JsonNode payload, bool acceptsResponsePayload = false, SlackSocketConnection? connection = null)
    {
        var envelope = new PendingEnvelope(Guid.NewGuid().ToString(), appId, type, payload.DeepClone(), acceptsResponsePayload);
        lock (_fake.Gate) _pending[envelope.Id] = envelope;
        if (!await DeliverAsync(envelope, 0, connection)) throw new InvalidOperationException($"App {appId} has no open Socket Mode connection.");
        return envelope.Id;
    }

    /// <summary>Sends <c>disconnect</c> with <paramref name="reason"/> (<c>refresh_requested</c>, <c>warning</c>, <c>link_disabled</c>), then closes unless <paramref name="close"/> is false.</summary>
    public async Task DisconnectAsync(SlackSocketConnection connection, string reason = "refresh_requested", bool close = true)
    {
        await connection.SendAsync(new JsonObject { ["type"] = "disconnect", ["reason"] = reason, ["debug_info"] = new JsonObject { ["host"] = "slack-fake" } });
        if (close) await connection.CloseAsync();
    }

    /// <summary>Drops the connection without a close handshake.</summary>
    public void Drop(SlackSocketConnection connection) => connection.Abort();

    internal string IssueTicket(string appId)
    {
        var ticket = Guid.NewGuid().ToString("N");
        _tickets[ticket] = appId;
        return ticket;
    }

    internal void AbortAll()
    {
        foreach (var connection in Connections) connection.Abort();
    }

    internal async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        string? appId; int open;
        lock (_fake.Gate)
        {
            var ticket = context.Request.Query["ticket"].ToString();
            if (!_tickets.Remove(ticket, out appId)) { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            open = _connections.Count(connection => connection.AppId == appId);
            // Slack does not document how it refuses a connection over the limit; the fake rejects the handshake.
            if (_refuseNext > 0 || open >= ConnectionLimit)
            {
                if (_refuseNext > 0) _refuseNext--;
                _refused++;
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = new SlackSocketConnection(Interlocked.Increment(ref _nextConnection), appId, socket);
        lock (_fake.Gate) _connections.Add(connection);
        _fake.Changed();
        try
        {
            await connection.SendAsync(new JsonObject
            {
                ["type"] = "hello", ["connection_info"] = new JsonObject { ["app_id"] = appId }, ["num_connections"] = open + 1,
                ["debug_info"] = new JsonObject
                {
                    ["host"] = "slack-fake", ["started"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff"), ["build_number"] = 1,
                    ["approximate_connection_time"] = 3600
                }
            });
            while (await connection.ReceiveAsync() is { } message)
                if (JsonNode.Parse(message) is JsonObject { } ack && SlackFake.Text(ack, "envelope_id") is { } envelopeId)
                    Acknowledge(connection, envelopeId, ack["payload"]?.DeepClone());
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException) { }
        finally
        {
            lock (_fake.Gate) _connections.Remove(connection);
            connection.Closed();
            _fake.Changed();
        }
    }

    private void Acknowledge(SlackSocketConnection connection, string envelopeId, JsonNode? payload)
    {
        lock (_fake.Gate)
        {
            _acknowledgements.Add(new SlackSocketAck(envelopeId, payload, connection.Id));
            _pending.Remove(envelopeId);
        }
        _fake.Changed();
    }

    private async Task<bool> DeliverAsync(PendingEnvelope envelope, int attempt, SlackSocketConnection? target)
    {
        SlackSocketConnection? connection;
        lock (_fake.Gate)
        {
            var open = _connections.Where(candidate => candidate.AppId == envelope.AppId && candidate.IsOpen).ToList();
            connection = target ?? (open.Count == 0 ? null : open[_envelopes.Count % open.Count]);
            if (connection is not null) _envelopes.Add(new SlackSocketEnvelope(envelope.Id, envelope.Type, connection.Id, attempt, envelope.Payload));
        }
        if (connection is not null)
        {
            // Redeliveries carry retry_attempt and retry_reason, as Slack's Socket Mode SDK clients read them; the guide does not show them.
            var message = new JsonObject
            {
                ["envelope_id"] = envelope.Id, ["type"] = envelope.Type, ["payload"] = envelope.Payload.DeepClone(),
                ["accepts_response_payload"] = envelope.AcceptsResponsePayload
            };
            if (attempt > 0) { message["retry_attempt"] = attempt; message["retry_reason"] = "timeout"; }
            try { await connection.SendAsync(message); }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or IOException) { }
            _fake.Changed();
        }
        if (attempt < MaxRedeliveries) _ = RedeliverAsync(envelope, attempt + 1);
        return connection is not null;
    }

    private async Task RedeliverAsync(PendingEnvelope envelope, int attempt)
    {
        await Task.Delay(RedeliveryTimeout);
        bool pending;
        lock (_fake.Gate) pending = _pending.ContainsKey(envelope.Id);
        if (pending) await DeliverAsync(envelope, attempt, null);
    }

    private sealed record PendingEnvelope(string Id, string AppId, string Type, JsonNode Payload, bool AcceptsResponsePayload);
}

public sealed class SlackSocketConnection
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _send = new(1, 1);
    private volatile bool _open = true;

    internal SlackSocketConnection(int id, string appId, WebSocket socket) { Id = id; AppId = appId; _socket = socket; }

    public int Id { get; }
    public string AppId { get; }
    public bool IsOpen => _open;

    internal async Task SendAsync(JsonNode message)
    {
        await _send.WaitAsync();
        try { await _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _send.Release(); }
    }

    internal async Task<string?> ReceiveAsync()
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (_socket.State == WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return null;
            }
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    internal async Task CloseAsync()
    {
        _open = false;
        await _send.WaitAsync();
        try { await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "refresh", CancellationToken.None); }
        finally { _send.Release(); }
    }

    internal void Abort() { _open = false; _socket.Abort(); }

    internal void Closed() => _open = false;
}

/// <summary>One envelope as sent; <see cref="RetryAttempt"/> is 0 for the first delivery.</summary>
public sealed record SlackSocketEnvelope(string EnvelopeId, string Type, int ConnectionId, int RetryAttempt, JsonNode Payload);

public sealed record SlackSocketAck(string EnvelopeId, JsonNode? Payload, int ConnectionId);
