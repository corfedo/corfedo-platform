using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.Logging;
using Corfedo.Runtime.Hosting;

namespace Corfedo.Channel.Integrations.Slack.SocketMode;

/// <summary>
/// Holds the Socket Mode connections of this integrations process. Every renewal interval it reads the apps that can connect (Socket Mode,
/// not disabled, with Slack app ID, client and app-level token), renews its leases and claims at most one more slot per app below the slot
/// count, so replicas share an app's slots. A slot runs one <see cref="SlackSocketSlot"/>:
/// <list type="bullet">
/// <item>A lost lease, a disabled app and a slot beyond the count close the connection; only a lease still held is released.</item>
/// <item>A changed app-level token replaces one slot per app and interval, closing the old connection before the new one opens on the
/// same lease, so the app never has more connections than slots.</item>
/// <item>A stopped connection is opened again after the backoff, which grows while connections fail before their hello.</item>
/// <item>A lease that could not be renewed before it expires closes its connection, since another process may take the slot.</item>
/// </list>
/// Each connection's outcome is recorded as the check of the app-level token (<see cref="IntegrationAppChecks"/>). A draft app whose connection's
/// hello names its Slack app becomes ready (<see cref="AuditActions.IntegrationAppReady"/>); requests are recorded only for ready apps. On shutdown every connection closes and its lease is released.
/// </summary>
public sealed class SlackSocketSupervisor(SlackSocketModeOptions options, SlackSocketConnector connector, OperationInvoker destination, TimeProvider time,
    ILogger<SlackSocketSupervisor> logger) : StartedBackgroundService
{
    public const string Source = "integrations.slack-socket-mode";
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Dictionary<(Guid App, int Slot), Held> _held = [];

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        options.Validate();
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogError(error, "Socket Mode supervision failed; it continues at the next renewal."); }
            try { await Task.Delay(options.Renew, time, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        foreach (var key in _held.Keys.ToArray()) await StopAsync(key, release: true, cancellationToken);
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var apps = await AppsAsync(cancellationToken);
        var replaced = new HashSet<Guid>();
        foreach (var (key, held) in _held.ToArray())
        {
            if (!apps.TryGetValue(key.App, out var app) || key.Slot >= options.Slots)
            {
                await StopAsync(key, release: true, cancellationToken);
                continue;
            }
            var started = time.GetUtcNow();
            try
            {
                if (!await destination.InvokeSystemAsync(new RenewSlackSocketSlot { Lease = held.Lease, Owner = _owner, Duration = options.Lease },
                        cancellationToken: cancellationToken))
                {
                    logger.LogInformation("The lease on slot {Slot} of app {AppId} was lost; its connection closes.", key.Slot, key.App);
                    await StopAsync(key, release: false, cancellationToken);
                    continue;
                }
                held.ExpiresAt = started + options.Lease;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "The lease on slot {Slot} of app {AppId} could not be renewed.", key.Slot, key.App);
                if (time.GetUtcNow() + options.Renew >= held.ExpiresAt)
                {
                    await StopAsync(key, release: false, cancellationToken);
                    continue;
                }
            }
            if (held.Slot is { } slot && slot.App.AppTokenSecretId != app.AppTokenSecretId && replaced.Add(key.App))
            {
                // The old connection closes before its replacement opens.
                await CloseAsync(held);
                await OpenAsync(held, app, cancellationToken);
            }
            else if (held.Slot is null || held.Slot.Stopped)
            {
                if (held.Slot is { } stopped)
                {
                    held.Failures = stopped.Verified ? 1 : held.Failures + 1;
                    held.RetryAt = time.GetUtcNow() + options.Backoff(held.Failures);
                    await CloseAsync(held);
                }
                if (time.GetUtcNow() >= held.RetryAt) await OpenAsync(held, app, cancellationToken);
            }
        }
        foreach (var app in apps.Values)
        {
            if (_held.Keys.Count(x => x.App == app.AppId) >= options.Slots) continue;
            if (await destination.InvokeSystemAsync(new ClaimSlackSocketSlot { AppId = app.AppId, Slots = options.Slots, Owner = _owner, Duration = options.Lease },
                    cancellationToken: cancellationToken) is not { } lease)
                continue;
            var held = new Held(lease) { ExpiresAt = time.GetUtcNow() + options.Lease };
            _held[(lease.AppId, lease.Slot)] = held;
            await OpenAsync(held, app, cancellationToken);
        }
    }

    private async Task<Dictionary<Guid, SlackSocketApp>> AppsAsync(CancellationToken cancellationToken) =>
        (await destination.InvokeSystemAsync(new ListSlackSocketApps(), cancellationToken: cancellationToken)).ToDictionary(x => x.AppId);

    private async Task OpenAsync(Held held, SlackSocketApp app, CancellationToken cancellationToken)
    {
        var token = await destination.InvokeSystemAsync(new ReadSlackAppToken { TenantId = app.TenantId, AppTokenSecretId = app.AppTokenSecretId }, cancellationToken);
        held.Slot = new SlackSocketSlot(connector.Client(token), held.Lease, app, _owner, destination, CheckedAsync, logger);
    }

    private static async Task CloseAsync(Held held)
    {
        if (held.Slot is not { } slot) return;
        held.Slot = null;
        await slot.DisposeAsync();
    }

    private async Task StopAsync((Guid App, int Slot) key, bool release, CancellationToken cancellationToken)
    {
        if (!_held.Remove(key, out var held)) return;
        await CloseAsync(held);
        if (!release) return;
        try { await destination.InvokeSystemAsync(new ReleaseSlackSocketSlot { Lease = held.Lease, Owner = _owner }, cancellationToken: cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "The lease on slot {Slot} of app {AppId} could not be released; it expires.", key.Slot, key.App);
        }
    }

    // Records the connection's check; a draft app becomes ready once a connection opened with its current app-level token names its Slack app.
    private async Task CheckedAsync(SlackSocketApp app, string? failure, CancellationToken cancellationToken)
    {
        if (await destination.InvokeSystemAsync(new RecordSlackSocketCheck { App = app, Failure = failure }, cancellationToken))
            logger.LogInformation("Slack app {AppId} is ready: its app-level token opened a connection.", app.AppId);
    }

    private sealed class Held(SlackSocketSlotLease lease)
    {
        public SlackSocketSlotLease Lease { get; } = lease;
        public SlackSocketSlot? Slot { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset RetryAt { get; set; }
        public int Failures { get; set; }
    }
}
