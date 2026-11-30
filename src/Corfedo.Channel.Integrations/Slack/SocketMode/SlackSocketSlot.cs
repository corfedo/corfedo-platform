using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Slack.SocketMode;

/// <summary>The app a slot's connection serves, with the app-level token it opens it with.</summary>
public sealed record SlackSocketApp
{
    public required Guid AppId { get; init; }
    public required Guid TenantId { get; init; }
    public required string SlackAppId { get; init; }
    public required Guid AppTokenSecretId { get; init; }
}

/// <summary>
/// One Socket Mode connection on a leased slot. Its <c>hello</c> must name the app's Slack app ID, or the connection closes. Each envelope's
/// request is recorded in the inbox under the slot's lease (<see cref="SlackSocketLeases.RequireAsync"/>) and acknowledged after the commit;
/// a request recorded before is acknowledged again, and one the inbox does not record (another kind of callback or interaction) is
/// acknowledged at once. An envelope whose record is refused or fails stays unacknowledged, so Slack delivers it again; a malformed one, or
/// one of another app, is not acknowledged either. The connection stops when it is closed, when Slack refuses it, or when SlackNet stops
/// reconnecting; its owner replaces it. Its <c>hello</c>, a <c>hello</c> of another app (<c>app_mismatch</c>) and Slack's refusal are
/// reported as the check of the app-level token.
/// </summary>
public sealed class SlackSocketSlot : IAsyncDisposable
{
    private readonly SlackSocketClient _client;
    private readonly SlackSocketSlotLease _lease;
    private readonly SlackSocketApp _app;
    private readonly Guid _owner;
    private readonly OperationInvoker _destination;
    private readonly Func<SlackSocketApp, string?, CancellationToken, Task> _checked;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _running;
    private volatile bool _helloVerified, _connected;

    public SlackSocketSlot(SlackSocketClient client, SlackSocketSlotLease lease, SlackSocketApp app, Guid owner, OperationInvoker destination,
        Func<SlackSocketApp, string?, CancellationToken, Task> @checked, ILogger logger)
    {
        (_client, _lease, _app, _owner, _destination, _checked, _logger) = (client, lease, app, owner, destination, @checked, logger);
        _running = RunAsync(_stopping.Token);
    }

    public SlackSocketSlotLease Lease => _lease;
    public SlackSocketApp App => _app;

    /// <summary>Whether the connection's hello named its app; a slot stopped before that counts as a failed connection.</summary>
    public bool Verified => _helloVerified;

    /// <summary>The connection ended, or it opened and SlackNet no longer connects or reconnects it.</summary>
    public bool Stopped => _running.IsCompleted || (_connected && !_client.Connected);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _client.ConnectAsync(cancellationToken);
            _connected = true;
            await foreach (var message in _client.Messages.ReadAllAsync(cancellationToken))
                switch (message)
                {
                    case SlackSocketHello hello when hello.AppId != _app.SlackAppId:
                        _logger.LogWarning("The app-level token of Slack app {AppId} opened a connection of Slack app {Other}; slot {Slot} closes.",
                            _app.AppId, hello.AppId, _lease.Slot);
                        await ReportAsync("app_mismatch", cancellationToken);
                        return;
                    case SlackSocketHello:
                        _helloVerified = true;
                        await _checked(_app, null, cancellationToken);
                        break;
                    case SlackEnvelope envelope when _helloVerified:
                        await ReceiveAsync(envelope, cancellationToken);
                        break;
                }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (SlackCallFailure failure)
        {
            _logger.LogWarning("Slack refused the Socket Mode connection of app {AppId} on slot {Slot}: {Error}.", _app.AppId, _lease.Slot, failure.ErrorCode);
            await ReportAsync(failure.ErrorCode, cancellationToken);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "The Socket Mode connection of app {AppId} on slot {Slot} failed.", _app.AppId, _lease.Slot);
        }
    }

    // A failed connection's check is best effort: the slot stops either way and its owner opens it again.
    private async Task ReportAsync(string failure, CancellationToken cancellationToken)
    {
        try { await _checked(_app, failure, cancellationToken); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(error, "The failed connection check of app {AppId} could not be recorded.", _app.AppId);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReceiveAsync(SlackEnvelope envelope, CancellationToken cancellationToken)
    {
        var request = envelope.Type switch
        {
            "events_api" => SlackRequests.Callback(envelope.Payload),
            "interactive" => SlackRequests.Interaction(envelope.Payload),
            "slash_commands" => SlackRequests.Command(envelope.Payload),
            _ => null
        };
        if (request is null || request.Challenge is not null || request.AppId != _app.SlackAppId)
        {
            _logger.LogWarning("Envelope {EnvelopeId} of type {Type} on Slack app {AppId}'s connection is not a request of the app; it is not acknowledged.",
                envelope.EnvelopeId, envelope.Type, _app.AppId);
            return;
        }
        if (request.Kind is { } kind)
        {
            try
            {
                await _destination.InvokeSystemAsync(new RecordSlackSocketRequest
                {
                    Request = new()
                    {
                        AppId = _app.AppId, Provider = Contracts.Integrations.IntegrationProviderKind.Slack, Kind = kind, DeduplicationKey = request.DeduplicationKey!, TenantId = _app.TenantId,
                        ExternalWorkspaceId = request.Team, Question = request.Question, Payload = request.Payload!
                    },
                    Lease = _lease, Owner = _owner, AppTokenSecretId = _app.AppTokenSecretId
                }, cancellationToken);
            }
            catch (SlackSocketLeaseLost)
            {
                _logger.LogInformation("Envelope {EnvelopeId} of app {AppId} arrived on slot {Slot} while its lease or app no longer admits it; it is not acknowledged.",
                    envelope.EnvelopeId, _app.AppId, _lease.Slot);
                return;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _logger.LogError(error, "Envelope {EnvelopeId} of app {AppId} could not be recorded; it is not acknowledged.", envelope.EnvelopeId, _app.AppId);
                return;
            }
        }
        await _client.AcknowledgeAsync(envelope);
    }

    /// <summary>Closes the connection and waits until it has stopped.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _client.DisposeAsync();
        await _running;
        _stopping.Dispose();
    }
}
