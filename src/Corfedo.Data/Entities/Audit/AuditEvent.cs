namespace Corfedo.Data.Entities.Audit;

/// <summary>
/// One audited change, written in the transaction of the change. Rows are built only by the audit writer, which attributes them from
/// their source and validates the action, subject and detail against the action registry.
/// </summary>
public sealed class AuditEvent
{
    public Guid AuditEventId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    // Set exactly when the action is tenant-scoped.
    public Guid? TenantId { get; set; }
    public string Action { get; set; } = "";
    // The committed database transaction the row belongs to; stamped when the context saves.
    public Guid ChangeSetId { get; set; }
    // The principal whose authority made the change; automated transitions use the system actor.
    public Guid ActorId { get; set; }
    public AuditSourceKind Source { get; set; }
    // The operator command or worker job kind; empty for other sources.
    public string SourceName { get; set; } = "";
    public AuditChannel? Channel { get; set; }
    public AuditChannel? Origin { get; set; }
    public AuditCredentialKind? CredentialKind { get; set; }
    public Guid? CredentialReference { get; set; }
    public Guid? RunId { get; set; }
    public Guid? ToolInvocationId { get; set; }
    public Guid? CorrelationId { get; set; }
    public string? UserAgent { get; set; }
    public string? ClientName { get; set; }
    public string? ClientVersion { get; set; }
    public string? NetworkAddress { get; set; }
    public AuditObjectKind SubjectKind { get; set; }
    public string SubjectKey { get; set; } = "";
    public string? SubjectLabel { get; set; }
    // The action's typed detail record as JSON; never secrets, content, descriptions or query text.
    public string? Detail { get; set; }
}

/// <summary>An object an audited change affects. The event's subject is also a reference with role <see cref="AuditReferenceRole.Subject"/>.</summary>
public sealed class AuditEventReference
{
    public Guid AuditEventId { get; set; }
    // Copies of the event's values, for ordered lookups.
    public Guid? TenantId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public AuditReferenceRole Role { get; set; }
    public AuditObjectKind Kind { get; set; }
    public string Key { get; set; } = "";
    public string? Label { get; set; }
}

public enum AuditSourceKind { Invocation = 1, SignIn = 2, OAuth = 3, Operator = 4, Worker = 5, Engine = 6, Directory = 7 }

// Values match the invocation channels.
public enum AuditChannel { Browser = 1, Api = 2, Mcp = 3, Ai = 4, Issuer = 5, Integration = 6 }

public enum AuditCredentialKind { Session = 1, ClientConnection = 2, IntegrationInstallation = 3, ScimCredential = 4 }

public enum AuditObjectKind
{
    Installation = 1, Tenant = 2, Actor = 3, Group = 4, Repository = 5, SignInConnection = 6, ClientConnection = 7, Session = 8, Client = 9,
    RecoveryCapability = 10, RecoverySession = 11, ForgeConnection = 12, DiscoveryRule = 13, DiscoveryRun = 14, Build = 15,
    ArtifactStorage = 16, DiscoverySnapshot = 17, Node = 18, Finding = 19, AiProvider = 20, AiProfile = 21, Run = 22, Conversation = 23,
    IntegrationInstallation = 24, IntegrationApp = 25, SavedContext = 26, ScimDirectory = 27
}

public enum AuditReferenceRole
{
    Subject = 1, Member = 2, Holder = 3, Repository = 4, Owner = 5, Requester = 6, Node = 7, Connection = 8, Profile = 9, Client = 10, Directory = 11
}
