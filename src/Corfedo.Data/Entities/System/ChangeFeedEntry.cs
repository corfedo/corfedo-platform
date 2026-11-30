namespace Corfedo.Data.Entities.System;

/// <summary>Identifies the authority that changed. Key holds the identifier the kind defines.</summary>
public enum ChangeKind : short
{
    // TenantId; Revision is the tenant access revision. Tenant-wide changes only: base repository role, tenant state, client
    // and API-key policy, the sign-in allowed set and preferred connection, and setup's workspace creation and completion.
    // Client policy changes record the unchanged revision.
    TenantAccess = 1,
    // Key is the actor ID; Revision is the actor security revision.
    ActorSecurity = 2,
    // Key is the session ID; Revision is the session revision.
    SessionSecurity = 3,
    // Key is the OIDC connection ID; Revision is the connection revision.
    ConnectionConfiguration = 4,
    // TenantId; Key is the repository ID; Revision is the tenant catalogue revision.
    Catalogue = 5,
    // TenantId; Key is the affected repository ID, or null when the change has no single repository.
    Routing = 6,
    // Revision is the installation serving policy revision.
    ServingPolicy = 7,
    // Key is the node ID; Revision is the node authority revision.
    Node = 8,
    // TenantId; Key is the client connection ID; Revision is the connection revision. Also announces framework credential revocations.
    ClientConnection = 9,
    // TenantId; Key is the actor ID; Revision is the tenant access revision. Membership, member API-key policy, service
    // accounts and the actor's grants and group memberships.
    MemberAccess = 11,
    // TenantId; Key is the group ID; Revision is the tenant access revision. Group grants and group deletion.
    GroupAccess = 12,
    // 13 is reserved and never reused.
    // TenantId; Key is the saved context ID; Revision is the tenant catalogue revision.
    SavedContext = 14,
    // TenantId; Revision is the tenant settings revision.
    TenantSettings = 15,
    // TenantId; Revision is 1. A tenant was created or changed its slug, which adds a workspace host or alias.
    TenantHost = 16,
    // Key is the integration app ID; Revision is the app revision. TenantId is null for the deployment's app.
    IntegrationApp = 17,
    // TenantId; Key is the integration installation ID; Revision is the installation revision.
    IntegrationInstallation = 18,
    // Revision is 1. Control started a health sweep and advanced serving.observation; Gateways bound routability by it.
    FleetObservation = 19,
    // TenantId; Key is the SCIM directory ID; Revision is the directory revision. The directory's state and its credentials.
    ScimDirectory = 20
}

/// <summary>Committed change announcement. Rows carry identities and revisions, never state; readers load current rows.</summary>
public sealed class ChangeFeedEntry
{
    public long Id { get; set; }
    // Assigned by PostgreSQL from the writing transaction; readers bound windows by snapshot xmin.
    public ulong TransactionId { get; set; }
    public ChangeKind Kind { get; set; }
    public Guid? TenantId { get; set; }
    public string? Key { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
