using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;

namespace Corfedo.Runtime.Audit;

/// <summary>
/// How an audited change entered and under whose authority: the actor, the tenant of tenant-scope entries and the provenance recorded on each
/// row. Provenance identifies the credential used to make the change; subjects and references identify credentials it created or revoked.
/// </summary>
public sealed record AuditSource
{
    public required Guid ActorId { get; init; }
    /// <summary>The tenant of the source's tenant-scope entries; installation-scope entries have none.</summary>
    public Guid? TenantId { get; init; }
    public required AuditSourceKind Kind { get; init; }
    public string SourceName { get; init; } = "";
    public AuditChannel? Channel { get; init; }
    public AuditChannel? Origin { get; init; }
    public AuditCredentialKind? CredentialKind { get; init; }
    public Guid? CredentialReference { get; init; }
    public Guid? RunId { get; init; }
    public Guid? ToolInvocationId { get; init; }
    public Guid? CorrelationId { get; init; }
    public string? UserAgent { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public string? NetworkAddress { get; init; }

    /// <summary>
    /// An admitted invocation: its bound actor, tenant and provenance. A run's tool call records the run and its tool invocation instead of a
    /// credential and client; the run's channel, origin and correlation are kept.
    /// </summary>
    public static AuditSource Invocation(InvocationAuthority authority)
    {
        var provenance = authority.Provenance;
        var run = provenance.RunId is not null;
        var credential = run ? null : provenance.Channel switch
        {
            InvocationChannel.Browser or InvocationChannel.Issuer => AuditCredentialKind.Session,
            InvocationChannel.Api or InvocationChannel.Mcp => AuditCredentialKind.ClientConnection,
            InvocationChannel.Integration => AuditCredentialKind.IntegrationInstallation,
            _ => (AuditCredentialKind?)null
        };
        return new()
        {
            ActorId = authority.ActorId,
            TenantId = authority.TenantId,
            Kind = AuditSourceKind.Invocation,
            Channel = (AuditChannel)provenance.Channel,
            Origin = (AuditChannel)provenance.Origin,
            CredentialKind = credential is null || provenance.CredentialReference is null ? null : credential,
            CredentialReference = credential is null ? null : provenance.CredentialReference,
            RunId = provenance.RunId,
            ToolInvocationId = provenance.ToolInvocationId,
            CorrelationId = provenance.CorrelationId,
            UserAgent = run ? null : provenance.UserAgent,
            ClientName = run ? null : provenance.ClientName,
            ClientVersion = run ? null : provenance.ClientVersion,
            NetworkAddress = run ? null : provenance.NetworkAddress
        };
    }

    /// <summary>Sign-in and sign-out by the authenticated user on the session's workspace; sign-out records the session as its credential.</summary>
    public static AuditSource SignIn(Guid actorId, Guid tenantId, RequestOrigin request, Guid? session = null) => new()
    {
        ActorId = actorId,
        TenantId = tenantId,
        Kind = AuditSourceKind.SignIn,
        CredentialKind = session is null ? null : AuditCredentialKind.Session,
        CredentialReference = session,
        CorrelationId = request.CorrelationId,
        UserAgent = request.UserAgent,
        NetworkAddress = request.NetworkAddress?.ToString()
    };

    /// <summary>OAuth protocol handling: the user for authorization decisions, the system actor for client metadata and replay revocation.</summary>
    public static AuditSource OAuth(Guid actorId, Guid? tenantId, RequestOrigin? request, AuditCredentialKind? credentialKind = null, Guid? credential = null) => new()
    {
        ActorId = actorId,
        TenantId = tenantId,
        Kind = AuditSourceKind.OAuth,
        CredentialKind = credential is null ? null : credentialKind ?? throw new ArgumentNullException(nameof(credentialKind)),
        CredentialReference = credential,
        CorrelationId = request?.CorrelationId,
        UserAgent = request?.UserAgent,
        NetworkAddress = request?.NetworkAddress?.ToString()
    };

    /// <summary>A Host command, attributed to the system actor and named by the command.</summary>
    public static AuditSource Operator(Guid systemActorId, string command, Guid? tenantId = null) =>
        new() { ActorId = systemActorId, TenantId = tenantId, Kind = AuditSourceKind.Operator, SourceName = command };

    /// <summary>Background work, attributed to the system actor and named by the job kind.</summary>
    public static AuditSource Worker(Guid systemActorId, string jobKind, Guid? tenantId = null) =>
        new() { ActorId = systemActorId, TenantId = tenantId, Kind = AuditSourceKind.Worker, SourceName = jobKind };

    /// <summary>An engine node's request, attributed to the system actor; entries reference the node.</summary>
    public static AuditSource Engine(Guid systemActorId, Guid? tenantId = null) =>
        new() { ActorId = systemActorId, TenantId = tenantId, Kind = AuditSourceKind.Engine };

    /// <summary>
    /// A SCIM request of a workspace's directory, attributed to the system actor; the credential it presented is the credential, and each entry
    /// references the directory.
    /// </summary>
    public static AuditSource Directory(Guid systemActorId, Guid tenantId, Guid credentialId, RequestOrigin request) => new()
    {
        ActorId = systemActorId,
        TenantId = tenantId,
        Kind = AuditSourceKind.Directory,
        CredentialKind = AuditCredentialKind.ScimCredential,
        CredentialReference = credentialId,
        CorrelationId = request.CorrelationId,
        UserAgent = request.UserAgent,
        NetworkAddress = request.NetworkAddress?.ToString()
    };

    /// <summary>The same source for a change of another tenant's row, as background and engine work handle several tenants.</summary>
    public AuditSource ForTenant(Guid tenantId) => this with { TenantId = tenantId };
}
