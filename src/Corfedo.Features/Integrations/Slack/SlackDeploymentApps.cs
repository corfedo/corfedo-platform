using Corfedo.Contracts.Execution;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Installations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Corfedo.Contracts.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// One deployment app from role configuration (<c>Integrations:Slack:Apps:N</c>). Its Corfedo app ID is derived from Slack's app ID, so every
/// role addresses it alike without a shared record; secrets are read from files, and each role reads only the ones it holds.
/// </summary>
public sealed record SlackDeploymentApp
{
    public required Guid AppId { get; init; }
    public required string SlackAppId { get; init; }
    public required string Name { get; init; }
    public required string ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? SigningSecret { get; init; }

    public override string ToString() => $"{nameof(SlackDeploymentApp)} {SlackAppId}";

    /// <summary>The Corfedo app ID of a deployment app.</summary>
    public static Guid IdOf(string slackAppId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("corfedo:slack-deployment-app:" + slackAppId));
        hash[6] = (byte)(hash[6] & 0x0F | 0x80);
        hash[8] = (byte)(hash[8] & 0x3F | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}

/// <summary>
/// A share of the deployment apps' secrets that a process holds, registered by the component that reads it: the Gateway's OAuth client
/// secrets for the install and link exchanges, the webhooks role's signing secrets.
/// </summary>
public sealed record SlackSecretShare
{
    /// <summary>The apps' OAuth client secrets (<c>ClientSecretFile</c>).</summary>
    public static readonly SlackSecretShare ClientSecrets = new("ClientSecretFile");
    /// <summary>The apps' request signing secrets (<c>SigningSecretFile</c>).</summary>
    public static readonly SlackSecretShare SigningSecrets = new("SigningSecretFile");

    private SlackSecretShare(string key) => Key = key;

    /// <summary>The app section's key naming the secret file.</summary>
    public string Key { get; }
}

/// <summary>The deployment's Slack apps. The Gateway reads their OAuth client secrets; the webhooks role reads their signing secrets.</summary>
public sealed class SlackDeploymentApps
{
    public const int MaximumApps = 10;
    private readonly Dictionary<Guid, SlackDeploymentApp> _apps;

    public SlackDeploymentApps(IEnumerable<SlackDeploymentApp> apps) => _apps = apps.ToDictionary(x => x.AppId);

    public IReadOnlyCollection<SlackDeploymentApp> All => _apps.Values;
    public SlackDeploymentApp? Find(Guid appId) => _apps.GetValueOrDefault(appId);

    /// <summary>The apps of <c>Integrations:Slack:Apps</c> with the secrets of the process's <paramref name="shares"/>.</summary>
    public static SlackDeploymentApps Load(IConfiguration configuration, IEnumerable<SlackSecretShare> shares)
    {
        var held = shares.ToHashSet();
        var sections = configuration.GetSection("Integrations:Slack:Apps").GetChildren().ToArray();
        if (sections.Length > MaximumApps) throw new InvalidOperationException($"At most {MaximumApps} Slack deployment apps are supported.");
        var apps = sections.Select(section =>
        {
            var slackAppId = section["SlackAppId"] ?? "";
            var clientId = section["ClientId"] ?? "";
            var name = section["Name"] ?? "Corfedo";
            if (!System.Text.RegularExpressions.Regex.IsMatch(slackAppId, "^A[A-Z0-9]{1,31}$")
                || !System.Text.RegularExpressions.Regex.IsMatch(clientId, "^[0-9]{1,30}\\.[0-9]{1,30}$") || name.Length is 0 or > 35)
                throw new InvalidOperationException($"{section.Path} requires SlackAppId, ClientId and a Name of at most 35 characters.");
            return new SlackDeploymentApp
            {
                AppId = SlackDeploymentApp.IdOf(slackAppId), SlackAppId = slackAppId, Name = name, ClientId = clientId,
                ClientSecret = held.Contains(SlackSecretShare.ClientSecrets) ? Secret(section, SlackSecretShare.ClientSecrets.Key) : null,
                SigningSecret = held.Contains(SlackSecretShare.SigningSecrets) ? Secret(section, SlackSecretShare.SigningSecrets.Key) : null
            };
        }).ToArray();
        if (apps.Select(x => x.SlackAppId).Distinct().Count() != apps.Length)
            throw new InvalidOperationException("Each Slack deployment app is configured once.");
        return new(apps);
    }

    private static string Secret(IConfigurationSection section, string key)
    {
        var path = section[key] ?? throw new InvalidOperationException($"{section.Path}:{key} is required.");
        var value = File.ReadAllText(path).Trim();
        return value.Length is > 0 and <= 256 ? value : throw new InvalidOperationException($"{section.Path}:{key} names an empty or oversized secret.");
    }
}

/// <summary>Keeps the deployment apps' rows in step with configuration (<see cref="ReconcileSlackDeploymentApps"/>) when the Gateway
/// starts, after Corfedo Work has started, so the revocations it publishes are accepted.</summary>
public sealed class SlackDeploymentAppRows(SlackDeploymentApps apps, OperationInvoker destination, ILogger<SlackDeploymentAppRows> logger) : StartedTask
{
    protected override async Task RunAsync(CancellationToken cancellationToken)
    {
        await destination.InvokeSystemAsync(new ReconcileSlackDeploymentApps { Apps = [.. apps.All] }, cancellationToken: cancellationToken);
        logger.LogInformation("Slack deployment apps: {Count} configured.", apps.All.Count);
    }
}

/// <summary>
/// Makes the deployment apps' rows match the configured apps: a configured app is Ready with its name and client ID, an app no longer
/// configured is Disabled. Each change advances the app's revision and is announced. Disabling an app and restoring a disabled one advance the
/// revisions of its installations that are not uninstalled, and disabling publishes <see cref="IntegrationInstallationRevoked"/> for each of
/// them, as an administrator's disable and enable do. Replicas starting together apply the same configuration one at a time. Invoked unbound.
/// </summary>
[Operation("integrations.slack_apps.reconcile_deployment", PlatformRole.Gateway)]
public sealed record ReconcileSlackDeploymentApps : IInstallationOperation<Unit>
{
    public required SlackDeploymentApp[] Apps { get; init; }
}

public sealed class ReconcileSlackDeploymentAppsHandler(CorfedoDbContext db, PlatformEvents events, TimeProvider time)
    : IOperationHandler<ReconcileSlackDeploymentApps, Unit>
{
    public async ValueTask<Unit> Handle(ReconcileSlackDeploymentApps request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('channels.slack_deployment_apps'))", cancellationToken);
        var rows = await db.AcrossTenants(db.IntegrationApps).Where(x => x.TenantId == null && x.Provider == IntegrationProvider.Slack).ToListAsync(cancellationToken);
        var slackRows = await db.AcrossTenants(db.SlackApps).Where(x => x.TenantId == null).ToDictionaryAsync(x => x.AppId, cancellationToken);
        foreach (var app in request.Apps)
        {
            var row = rows.SingleOrDefault(x => x.AppId == app.AppId);
            if (row is null)
            {
                row = new IntegrationApp
                {
                    AppId = app.AppId, Provider = IntegrationProvider.Slack, Name = app.Name, State = IntegrationAppState.Ready, CreatedAt = time.GetUtcNow()
                };
                db.IntegrationApps.Add(row);
                db.SlackApps.Add(new SlackApp { AppId = app.AppId, Ingress = SlackAppIngress.Http, SlackAppId = app.SlackAppId, ClientId = app.ClientId });
                ChangeFeed.Record(db, ChangeKind.IntegrationApp, null, row.AppId, row.Revision);
            }
            else if (row.Name != app.Name || slackRows[row.AppId].ClientId != app.ClientId || row.State != IntegrationAppState.Ready)
            {
                var restored = row.State == IntegrationAppState.Disabled;
                (row.Name, slackRows[row.AppId].ClientId, row.State) = (app.Name, app.ClientId, IntegrationAppState.Ready);
                IntegrationApps.Announce(db, row);
                if (restored) await InstallationWriteHandlers.AdvanceAppAsync(db, row.AppId, cancellationToken);
            }
        }

        var disabled = rows.Where(x => request.Apps.All(app => app.AppId != x.AppId) && x.State != IntegrationAppState.Disabled).ToList();
        foreach (var removed in disabled)
        {
            removed.State = IntegrationAppState.Disabled;
            IntegrationApps.Announce(db, removed);
        }

        var revoked = new List<IntegrationInstallationRevoked>();
        foreach (var removed in disabled) revoked.AddRange(await InstallationWriteHandlers.AdvanceAppAsync(db, removed.AppId, cancellationToken));
        try
        {
            if (revoked.Count == 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                foreach (var installation in revoked) await events.PublishAsync(db, installation, cancellationToken);
                // Saves and commits the transaction with the revocation events.
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new InvalidOperationException("A configured Slack deployment app's Slack app ID belongs to a tenant app.", error);
        }

        return default;
    }
}
