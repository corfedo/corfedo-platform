using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Installations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// One deployment app from role configuration (<c>Integrations:Teams:Apps:N</c>): a multi-organisation Entra application in the operator's
/// tenant. Its Corfedo app ID is derived from the Entra application ID, so every role addresses it alike without a shared record. Its credential
/// is read from files by the roles that request tokens.
/// </summary>
public sealed record TeamsDeploymentApp
{
    public const int MaximumNameLength = 30;

    public required Guid AppId { get; init; }
    public required Guid ApplicationId { get; init; }
    public required Guid HomeTenantId { get; init; }
    public required string Name { get; init; }
    /// <summary>Absent in a process that holds no Teams credential.</summary>
    public TeamsCredential? Credential { get; init; }

    public override string ToString() => $"{nameof(TeamsDeploymentApp)} {ApplicationId:D}";

    /// <summary>The Corfedo app ID of a deployment app.</summary>
    public static Guid IdOf(Guid applicationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("corfedo:teams-deployment-app:" + applicationId.ToString("D")));
        hash[6] = (byte)(hash[6] & 0x0F | 0x80);
        hash[8] = (byte)(hash[8] & 0x3F | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}

/// <summary>Registered by a component whose process requests app tokens: the deployment apps' credentials are read from their files.</summary>
public sealed class TeamsCredentialShare;

/// <summary>The deployment's Teams apps. The Gateway and the integrations role read their credentials; the webhooks role needs none.</summary>
public sealed class TeamsDeploymentApps
{
    public const int MaximumApps = 10;
    private readonly Dictionary<Guid, TeamsDeploymentApp> _apps;

    public TeamsDeploymentApps(IEnumerable<TeamsDeploymentApp> apps) => _apps = apps.ToDictionary(x => x.AppId);

    public IReadOnlyCollection<TeamsDeploymentApp> All => _apps.Values;
    public TeamsDeploymentApp? Find(Guid appId) => _apps.GetValueOrDefault(appId);

    /// <summary>
    /// The apps of <c>Integrations:Teams:Apps</c>: <c>ApplicationId</c>, <c>TenantId</c> (the home tenant), <c>Name</c> and, read when
    /// <paramref name="credentials"/>, <c>ClientSecretFile</c> or <c>CertificateFile</c> (PEM with the private key, or PKCS#12 with
    /// <c>CertificatePasswordFile</c> when it has a password).
    /// </summary>
    public static TeamsDeploymentApps Load(IConfiguration configuration, bool credentials)
    {
        var sections = configuration.GetSection("Integrations:Teams:Apps").GetChildren().ToArray();
        if (sections.Length > MaximumApps) throw new InvalidOperationException($"At most {MaximumApps} Teams deployment apps are supported.");
        var apps = sections.Select(section =>
        {
            var name = section["Name"] ?? "Corfedo";
            if (!Guid.TryParse(section["ApplicationId"], out var applicationId) || !Guid.TryParse(section["TenantId"], out var homeTenant)
                || name.Length is 0 or > TeamsDeploymentApp.MaximumNameLength || name.Trim() != name)
                throw new InvalidOperationException(
                    $"{section.Path} requires ApplicationId, TenantId and a Name of at most {TeamsDeploymentApp.MaximumNameLength} characters.");
            return new TeamsDeploymentApp
            {
                AppId = TeamsDeploymentApp.IdOf(applicationId), ApplicationId = applicationId, HomeTenantId = homeTenant, Name = name,
                Credential = credentials ? Credential(section, applicationId, homeTenant) : null
            };
        }).ToArray();
        if (apps.Select(x => x.ApplicationId).Distinct().Count() != apps.Length) throw new InvalidOperationException("Each Teams deployment app is configured once.");
        return new(apps);
    }

    private static TeamsCredential Credential(IConfigurationSection section, Guid applicationId, Guid homeTenant)
    {
        string? secretFile = section["ClientSecretFile"], certificateFile = section["CertificateFile"], passwordFile = section["CertificatePasswordFile"];
        if (secretFile is null == (certificateFile is null))
            throw new InvalidOperationException($"{section.Path} requires one of ClientSecretFile and CertificateFile.");
        if (secretFile is not null)
        {
            var secret = File.ReadAllText(secretFile).Trim();
            return secret.Length is > 0 and <= 256 ? new() { ApplicationId = applicationId, HomeTenantId = homeTenant, ClientSecret = secret }
                : throw new InvalidOperationException($"{section.Path}:ClientSecretFile names an empty or oversized secret.");
        }
        var password = passwordFile is null ? null : File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
        return new()
        {
            ApplicationId = applicationId, HomeTenantId = homeTenant,
            CertificatePem = TeamsCertificates.Normalize(File.ReadAllBytes(certificateFile!), password)
                ?? throw new InvalidOperationException($"{section.Path}:CertificateFile is not a certificate with an RSA private key, or its password is wrong.")
        };
    }
}

/// <summary>Keeps the deployment apps' rows in step with configuration (<see cref="ReconcileTeamsDeploymentApps"/>) when the Gateway
/// starts.</summary>
public sealed class TeamsDeploymentAppRows(TeamsDeploymentApps apps, OperationInvoker destination, ILogger<TeamsDeploymentAppRows> logger) : StartedTask
{
    protected override async Task RunAsync(CancellationToken cancellationToken)
    {
        await destination.InvokeSystemAsync(new ReconcileTeamsDeploymentApps
        {
            Apps = [.. apps.All.Select(x => new TeamsDeploymentAppRow { AppId = x.AppId, ApplicationId = x.ApplicationId, HomeTenantId = x.HomeTenantId, Name = x.Name })]
        }, cancellationToken: cancellationToken);
        logger.LogInformation("Teams deployment apps: {Count} configured.", apps.All.Count);
    }
}

/// <summary>A deployment app's row as configuration defines it.</summary>
public sealed record TeamsDeploymentAppRow
{
    public required Guid AppId { get; init; }
    public required Guid ApplicationId { get; init; }
    public required Guid HomeTenantId { get; init; }
    public required string Name { get; init; }
}

/// <summary>
/// Makes the deployment apps' rows match the configured apps: a configured app is Ready with its name and home tenant, an app no longer
/// configured is Disabled, as <see cref="Slack.ReconcileSlackDeploymentApps"/> does for Slack. A configured app's package version is issued
/// for the package this deployment writes (<see cref="TeamsPackage.Issue"/>). Invoked unbound.
/// </summary>
[Operation("integrations.teams_apps.reconcile_deployment", PlatformRole.Gateway)]
public sealed record ReconcileTeamsDeploymentApps : IInstallationOperation<Unit>
{
    public required TeamsDeploymentAppRow[] Apps { get; init; }
}

public sealed class ReconcileTeamsDeploymentAppsHandler(CorfedoDbContext db, PlatformEvents events, HostingOptions hosting, TimeProvider time)
    : IOperationHandler<ReconcileTeamsDeploymentApps, Unit>
{
    public async ValueTask<Unit> Handle(ReconcileTeamsDeploymentApps request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('channels.teams_deployment_apps'))", cancellationToken);
        var rows = await db.AcrossTenants(db.IntegrationApps).Where(x => x.TenantId == null && x.Provider == IntegrationProvider.Teams).ToListAsync(cancellationToken);
        var teamsRows = await db.AcrossTenants(db.TeamsApps).Where(x => x.TenantId == null).ToDictionaryAsync(x => x.AppId, cancellationToken);
        foreach (var app in request.Apps)
        {
            var row = rows.SingleOrDefault(x => x.AppId == app.AppId);
            if (row is null)
            {
                row = new IntegrationApp
                {
                    AppId = app.AppId, Provider = IntegrationProvider.Teams, Name = app.Name, State = IntegrationAppState.Ready, CreatedAt = time.GetUtcNow()
                };
                db.IntegrationApps.Add(row);
                teamsRows[app.AppId] = new TeamsApp
                {
                    AppId = app.AppId, Audience = TeamsAppAudience.MultipleOrganizations, ApplicationId = app.ApplicationId, HomeTenantId = app.HomeTenantId
                };
                db.TeamsApps.Add(teamsRows[app.AppId]);
                ChangeFeed.Record(db, ChangeKind.IntegrationApp, null, row.AppId, row.Revision);
            }
            else if (row.Name != app.Name || teamsRows[row.AppId].HomeTenantId != app.HomeTenantId || row.State != IntegrationAppState.Ready)
            {
                var restored = row.State == IntegrationAppState.Disabled;
                (row.Name, teamsRows[row.AppId].HomeTenantId, row.State) = (app.Name, app.HomeTenantId, IntegrationAppState.Ready);
                IntegrationApps.Announce(db, row);
                if (restored) await InstallationWriteHandlers.AdvanceAppAsync(db, row.AppId, cancellationToken);
            }

            TeamsPackage.Issue(teamsRows[app.AppId], app.Name, TeamsAddresses.DeploymentOrigin(hosting));
        }

        var disabled = rows.Where(x => request.Apps.All(app => app.AppId != x.AppId) && x.State != IntegrationAppState.Disabled).ToList();
        var revoked = new List<IntegrationInstallationRevoked>();
        foreach (var removed in disabled)
        {
            removed.State = IntegrationAppState.Disabled;
            IntegrationApps.Announce(db, removed);
            revoked.AddRange(await InstallationWriteHandlers.AdvanceAppAsync(db, removed.AppId, cancellationToken));
        }

        foreach (var installation in revoked) await events.PublishAsync(db, installation, cancellationToken);
        try
        {
            // Saves and commits the transaction with the revocation events.
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new InvalidOperationException("A configured Teams deployment app's application ID belongs to a tenant app.", error);
        }

        return default;
    }
}
