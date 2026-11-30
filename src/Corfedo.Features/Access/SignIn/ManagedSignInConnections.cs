using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Features.Access.SignIn;

/// <summary>The deployment's managed sign-in connections, applied by <c>connections apply</c>.</summary>
public sealed record ManagedConnectionsConfiguration
{
    public required IReadOnlyList<ManagedConnectionEntry> Connections { get; init; }

    public void Validate()
    {
        if (Connections is null || Connections.Count > SignInAdministration.MaximumConnections || Connections.Any(x => x is null))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, $"Name at most {SignInAdministration.MaximumConnections} managed connections.");
        }

        foreach (var entry in Connections) entry.Validate();
        if (Connections.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != Connections.Count || Connections.Count(x => x.Preferred) > 1)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "Managed connection keys are distinct and at most one connection is preferred.");
        }
    }
}

/// <summary>
/// One managed connection, identified by its stable <see cref="Key"/>. <see cref="ClientSecretFile"/> is read by the command; a relative path
/// is resolved against the configuration file's directory.
/// </summary>
public sealed record ManagedConnectionEntry
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Issuer { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecretFile { get; init; }
    [JsonConverter(typeof(JsonStringEnumConverter<AccessSignInTemplate>))]
    public AccessSignInTemplate Template { get; init; } = AccessSignInTemplate.Generic;
    [JsonConverter(typeof(JsonStringEnumConverter<AccessSubjectMapping>))]
    public AccessSubjectMapping Mapping { get; init; } = AccessSubjectMapping.Subject;
    public bool Preferred { get; init; }
    /// <summary>The claim listing the person's groups, for the workspace's claims groups of this connection; null synchronizes no groups.</summary>
    public string? GroupsClaim { get; init; }
    [JsonConverter(typeof(JsonStringEnumConverter<AccessGroupsAbsence>))]
    public AccessGroupsAbsence? GroupsClaimAbsent { get; init; }

    public SignInConfigurationInput Configuration() => new()
    {
        Issuer = Issuer,
        ClientId = ClientId,
        Template = Template,
        SubjectMapping = Mapping,
        GroupsClaim = GroupsClaim,
        GroupsClaimAbsent = GroupsClaimAbsent,
    };

    public void Validate()
    {
        if (string.IsNullOrEmpty(Key) || Key.Length > 64 || !Key.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "A managed connection key has 1–64 lowercase letters, digits, dots or hyphens.");
        }

        if (string.IsNullOrWhiteSpace(ClientSecretFile))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, $"Managed connection {Key} names its client secret file.");
        }

        SignInRules.Name(Name);
        SignInRules.Configuration(Configuration());
    }
}

public sealed record ManagedConnectionsResult
{
    public required int Created { get; init; }
    public required int Changed { get; init; }
    public required int Disabled { get; init; }
    public required int Unchanged { get; init; }
}

/// <summary>The single workspace whose managed connections <c>connections apply</c> changes, looked up before the bound change.</summary>
[Operation("access.sign_in.managed_connections.resolve_workspace", PlatformRole.Operator)]
public sealed record ResolveManagedConnectionsWorkspace : IInstallationOperation<Guid>;

public sealed class ResolveManagedConnectionsWorkspaceHandler(CorfedoDbContext db) : IOperationHandler<ResolveManagedConnectionsWorkspace, Guid>
{
    public async ValueTask<Guid> Handle(ResolveManagedConnectionsWorkspace request, CancellationToken cancellationToken) =>
        ApplyManagedSignInConnectionsHandler.Workspace(await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken));
}

/// <summary>
/// Makes the bound single workspace's managed connections match the configuration (<c>connections apply</c>). Each entry's working revision
/// is replaced when its issuer, client, mapping, template, groups claim or secret differs, and the connection is enabled; managed connections
/// no longer listed are disabled, and their claims groups keep their members. A configuration that drops the groups claim of a connection
/// owning claims groups is refused. Changing the issuer, client ID or mapping advances the identity revision, which ends the connection's
/// sessions. Applying the same configuration again changes nothing. Managed connections stay in the allowed set; the preferred entry
/// becomes the workspace's preferred connection.
/// </summary>
[Operation("access.sign_in.managed_connections.apply", PlatformRole.Operator)]
public sealed record ApplyManagedSignInConnections : ITenantSystemOperation<ManagedConnectionsResult>
{
    public required Guid TenantId { get; init; }
    public required ManagedConnectionsConfiguration Configuration { get; init; }
    /// <summary>Each entry's client secret by key, as read from its file.</summary>
    public required IReadOnlyDictionary<string, byte[]> ClientSecrets { get; init; }

    public void Validate()
    {
        Configuration.Validate();
        foreach (var entry in Configuration.Connections)
        {
            if (!ClientSecrets.TryGetValue(entry.Key, out var bytes))
            {
                throw new OperationFailure(FailureCode.InvalidArgument, $"Managed connection {entry.Key} has no client secret.");
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new OperationFailure(FailureCode.InvalidArgument, $"The client secret of {entry.Key} is not UTF-8.");
            }

            try
            {
                SignInRules.Secret(text);
            }
            catch (OperationFailure)
            {
                throw new OperationFailure(FailureCode.InvalidArgument,
                    $"The client secret of {entry.Key} has 1–{SignInRules.MaximumSecretBytes} bytes without control characters or a trailing newline.");
            }
        }
    }
}

public sealed class ApplyManagedSignInConnectionsHandler(CorfedoDbContext db, SecretStorage secrets, AuditLog audit, TimeProvider time)
    : IOperationHandler<ApplyManagedSignInConnections, ManagedConnectionsResult>
{
    public async ValueTask<ManagedConnectionsResult> Handle(ApplyManagedSignInConnections request, CancellationToken cancellationToken)
    {
        var configuration = request.Configuration;
        var clientSecrets = request.ClientSecrets;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var tenant = Workspace(await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken));
        // The lock refuses a context bound to another workspace and orders the change with the workspace's administration.
        var access = await TenantAccessLock.AcquireAsync(db, tenant, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Conflict, "The workspace is not available.");
        var source = AuditSource.Operator(await audit.SystemActorAsync(db, cancellationToken), "connections apply", tenant);
        var now = time.GetUtcNow();
        var connections = await db.SignInConnections.ToListAsync(cancellationToken);
        var links = await db.TenantSignInConnections.ToListAsync(cancellationToken);
        if (connections.Count + configuration.Connections.Count(x => connections.All(c => c.ManagedKey != x.Key)) > SignInAdministration.MaximumConnections)
        {
            throw new OperationFailure(FailureCode.ResourceExhausted,
                $"A workspace has at most {SignInAdministration.MaximumConnections} sign-in connections.");
        }

        int created = 0, changed = 0, disabled = 0, unchanged = 0;
        var linksChanged = false;
        foreach (var entry in configuration.Connections)
        {
            var desired = entry.Configuration();
            var connection = connections.SingleOrDefault(x => x.ManagedKey == entry.Key);
            if (connection is null)
            {
                connection = new SignInConnection
                {
                    TenantId = tenant,
                    ConnectionId = Guid.NewGuid(),
                    ManagedKey = entry.Key,
                    Name = entry.Name,
                    State = SignInConnectionState.Enabled,
                    WorkingRevision = 1,
                    LastConfigurationRevision = 1,
                    CreatedAt = now,
                };
                db.SignInConnections.Add(connection);
                db.SignInConnectionRevisions.Add(Revision(connection, 1, desired,
                    secrets.AddInstallation(SecretStorage.SignInPurpose, clientSecrets[entry.Key]), now));
                connections.Add(connection);
                created++;
                Record(connection, source, AuditActions.SignInConnectionCreated.For(Subject(connection),
                    new() { Template = AuditNames.Of(desired.Template), ManagedKey = entry.Key }), now);
                continue;
            }

            var working = await db.SignInConnectionRevisions
                .SingleAsync(x => x.ConnectionId == connection.ConnectionId && x.Revision == connection.WorkingRevision, cancellationToken);
            var secret = await secrets.ReadInstallationAsync(working.InstallationSecretId!.Value, SecretStorage.SignInPurpose, cancellationToken);
            bool sameSecret;
            try
            {
                sameSecret = CryptographicOperations.FixedTimeEquals(secret, clientSecrets[entry.Key]);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }

            var configure = !SignInAdministration.Same(working, desired) || !sameSecret;
            if (!configure && connection.Name == entry.Name && connection.State == SignInConnectionState.Enabled)
            {
                unchanged++;
                continue;
            }

            connection.Name = entry.Name;
            connection.State = SignInConnectionState.Enabled;
            if (configure)
            {
                if (desired.GroupsClaim is null)
                {
                    await SignInAdministration.RequireNoClaimsGroupsAsync(db, connection.ConnectionId,
                        $"Managed connection {entry.Key} without a groups claim", cancellationToken);
                }

                var secretId = sameSecret
                    ? working.InstallationSecretId!.Value
                    : secrets.AddInstallation(SecretStorage.SignInPurpose, clientSecrets[entry.Key]);
                connection.LastConfigurationRevision = checked(connection.LastConfigurationRevision + 1);
                var replacement = Revision(connection, connection.LastConfigurationRevision, desired, secretId, now);
                // No test sign-in can repeat a directory's proof through a managed connection, so its identity stays while one is linked.
                if (SignInAdministration.IsIdentityMigration(working, replacement)
                    && await SignInAdministration.LinkedDirectoryAsync(db, connection.ConnectionId, cancellationToken) is not null)
                {
                    throw new OperationFailure(FailureCode.Conflict,
                        $"Managed connection {entry.Key} has provisioning set up. Detach its directory before changing its issuer, client ID or identity key.");
                }

                if (SignInAdministration.IsIdentityMigration(working, replacement)) connection.IdentityRevision = checked(connection.IdentityRevision + 1);
                db.SignInConnectionRevisions.Add(replacement);
                db.SignInConnectionRevisions.Remove(working);
                connection.WorkingRevision = replacement.Revision;
                await db.SaveChangesAsync(cancellationToken);
                if (!sameSecret) await secrets.DeleteInstallationAsync(working.InstallationSecretId!.Value, cancellationToken);
            }

            connection.Revision = checked(connection.Revision + 1);
            changed++;
            Record(connection, source, AuditActions.SignInConnectionChanged.For(Subject(connection), new()
            {
                Change = configure ? SignInConnectionChange.Configured : SignInConnectionChange.Renamed,
                Revision = connection.WorkingRevision,
                ManagedKey = entry.Key,
            }), now);
        }

        foreach (var connection in connections.Where(x => x.ManagedKey is { } key && configuration.Connections.All(entry => entry.Key != key)
            && x.State == SignInConnectionState.Enabled))
        {
            connection.State = SignInConnectionState.Disabled;
            connection.Revision = checked(connection.Revision + 1);
            disabled++;
            Record(connection, source, AuditActions.SignInConnectionDisabled.For(Subject(connection), new() { ManagedKey = connection.ManagedKey }), now);
        }

        // Managed connections stay allowed; the preferred one must be enabled.
        var preferred = configuration.Connections.SingleOrDefault(x => x.Preferred) is { } chosen
            ? connections.Single(x => x.ManagedKey == chosen.Key).ConnectionId
            : (Guid?)null;
        foreach (var link in links.Where(x => x.Preferred && (preferred is { } named ? x.ConnectionId != named
            : connections.Single(c => c.ConnectionId == x.ConnectionId).ManagedKey is not null)))
        {
            link.Preferred = false;
            linksChanged = true;
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var connection in connections.Where(x => x.ManagedKey is not null && links.All(link => link.ConnectionId != x.ConnectionId)))
        {
            var link = new TenantSignInConnection { TenantId = tenant, ConnectionId = connection.ConnectionId };
            db.TenantSignInConnections.Add(link);
            links.Add(link);
            linksChanged = true;
        }

        if (preferred is { } id && links.Single(x => x.ConnectionId == id) is { Preferred: false } preferredLink)
        {
            preferredLink.Preferred = true;
            linksChanged = true;
        }

        if (linksChanged)
        {
            access.Revision = checked(access.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.TenantAccess, tenant, null, access.Revision);
            audit.Append(db, source, AuditActions.AllowedSignInChanged.For(AuditRef.Tenant(tenant), new()
            {
                Allowed = links.Count,
                Preferred = links.SingleOrDefault(x => x.Preferred)?.ConnectionId,
                Managed = true,
            }).WithTime(now));
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Created = created, Changed = changed, Disabled = disabled, Unchanged = unchanged };
    }

    internal static Guid Workspace(Corfedo.Data.Entities.System.Installation? installation)
    {
        if (installation is null) throw new OperationFailure(FailureCode.Conflict, "Managed connections require an initialized installation.");
        return installation is { SingleTenant: true, DefaultTenantId: { } tenant } ? tenant
            : throw new OperationFailure(FailureCode.Conflict,
                "Managed connections are available only in a single-tenant installation whose workspace setup created.");
    }

    private void Record(SignInConnection connection, AuditSource source, AuditEntry entry, DateTimeOffset now)
    {
        ChangeFeed.Record(db, ChangeKind.ConnectionConfiguration, connection.TenantId, connection.ConnectionId, connection.Revision);
        audit.Append(db, source, entry.WithTime(now));
    }

    private static AuditRef Subject(SignInConnection connection) => AuditRef.SignInConnection(connection.ConnectionId, connection.Name);

    private static SignInConnectionRevision Revision(SignInConnection connection, long revision, SignInConfigurationInput input, Guid installationSecret,
        DateTimeOffset now)
    {
        var row = SignInAdministration.Revision(connection, revision, input, Guid.Empty, now);
        row.SecretId = null;
        row.InstallationSecretId = installationSecret;
        return row;
    }
}
