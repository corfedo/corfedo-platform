using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

/// <summary>
/// The workspace's audit events newest first, with ties broken by descending ID. Filters combine: the acting principal, any of the
/// categories, settings changes or activity, and the time range [From, To). The cursor is signed, holds the last row's time and ID, belongs to
/// the caller and the filters, and expires 15 minutes after its page. Each read without a cursor is audited as <c>audit.viewed</c>, so every
/// page a caller reads follows a recorded first page. Network addresses are returned only while the workspace shows them. Installation events
/// are not part of a workspace's log.
/// </summary>
[Operation("access.audit.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AuditRead)]
[MessagePackObject]
public sealed record ListAuditEventsRequest : IOperation<ListAuditEventsResponse>
{
    public const int MaximumCursorLength = 320, MaximumLimit = 100;

    [Key(0)] public Guid? ActorId { get; init; }
    [Key(1)] public IReadOnlyList<AuditEventCategory> Categories { get; init; } = [];
    [Key(2)] public DateTimeOffset? From { get; init; }
    [Key(3)] public DateTimeOffset? To { get; init; }
    [Key(4)] public string? Cursor { get; init; }
    [Key(5)] public int Limit { get; init; } = 50;
    [Key(6)] public AuditEventKind? Kind { get; init; }

    public void Validate()
    {
        if (ActorId == Guid.Empty || Categories.Any(x => !Enum.IsDefined(x)) || Categories.Distinct().Count() != Categories.Count
            || (Kind is { } kind && !Enum.IsDefined(kind)) || From > To
            || Cursor is { Length: 0 or > MaximumCursorLength } || Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"An audit page has known distinct categories, a known kind, a range that does not end before it starts, a cursor from a previous page and 1–{MaximumLimit} events.");
    }
}

[MessagePackObject]
public sealed record ListAuditEventsResponse
{
    [Key(0)] public required IReadOnlyList<AuditEventSummary> Events { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

/// <summary>
/// The workspace's latest settings changes, newest first, for the Settings overview. It is a summary of the workspace rather than a read of
/// the audit log, so it is not audited.
/// </summary>
[Operation("access.audit.recent_changes", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AuditRead)]
[MessagePackObject]
public sealed record ListRecentAuditChangesRequest : IOperation<ListRecentAuditChangesResponse>
{
    public const int MaximumLimit = 10;

    [Key(0)] public int Limit { get; init; } = 5;

    public void Validate()
    {
        if (Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"Recent changes list 1–{MaximumLimit} events.");
    }
}

[MessagePackObject]
public sealed record ListRecentAuditChangesResponse
{
    [Key(0)] public required IReadOnlyList<AuditEventSummary> Events { get; init; }
}

/// <summary>How the audit log groups actions.</summary>
public enum AuditEventCategory { Access, SignIn, Identity, Sources, Processing, Ai, Security, Integrations }

/// <summary>Settings changes made by administrators, or activity: sign-ins, sessions, discovery, indexing, serving, runs and content views.</summary>
public enum AuditEventKind { Change, Activity }

/// <summary>How a change entered: a product operation, a sign-in, an OAuth exchange, an operator command, a background job, a search node or a SCIM directory.</summary>
public enum AuditEventSource { Invocation, SignIn, OAuth, Operator, Worker, Engine, Directory }

public enum AuditObjectType
{
    Installation, Tenant, Actor, Group, Repository, SignInConnection, ClientConnection, Session, Client, RecoveryCapability, RecoverySession,
    ForgeConnection, DiscoveryRule, DiscoveryRun, Build, ArtifactStorage, DiscoverySnapshot, Node, Finding, AiProvider, AiProfile, Run,
    Conversation, IntegrationInstallation, IntegrationApp, SavedContext, ScimDirectory
}

public enum AuditObjectRole { Member, Holder, Repository, Owner, Requester, Node, Connection, Profile, Client, Directory }

/// <summary>
/// One audited change. Actors are named by their workspace display name, read now; other objects by the label recorded with the change.
/// Detail is the action's detail record as JSON.
/// </summary>
[MessagePackObject]
public sealed record AuditEventSummary
{
    [Key(0)] public required Guid AuditEventId { get; init; }
    [Key(1)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(2)] public required string Action { get; init; }
    [Key(3)] public required Guid ActorId { get; init; }
    /// <summary>The actor's display name in the workspace; null for the system actor and for actors without a membership.</summary>
    [Key(4)] public string? ActorName { get; init; }
    [Key(5)] public required bool ActorIsSystem { get; init; }
    [Key(6)] public required AuditEventSource Source { get; init; }
    /// <summary>The operator command or job kind; empty for other sources.</summary>
    [Key(7)] public required string SourceName { get; init; }
    [Key(8)] public InvocationChannel? Channel { get; init; }
    /// <summary>The run that made the change; set exactly for agent changes.</summary>
    [Key(9)] public Guid? RunId { get; init; }
    [Key(10)] public Guid? CorrelationId { get; init; }
    [Key(11)] public string? UserAgent { get; init; }
    [Key(12)] public string? ClientName { get; init; }
    [Key(13)] public string? ClientVersion { get; init; }
    /// <summary>Present only while the workspace shows network addresses.</summary>
    [Key(14)] public string? NetworkAddress { get; init; }
    [Key(15)] public required AuditObject Subject { get; init; }
    /// <summary>The other objects the change affects, by role; the subject is not repeated.</summary>
    [Key(16)] public required IReadOnlyList<AuditObjectReference> References { get; init; }
    [Key(17)] public string? Detail { get; init; }
}

/// <summary>An audited object: its type, canonical key and display name.</summary>
[MessagePackObject]
public sealed record AuditObject
{
    [Key(0)] public required AuditObjectType Type { get; init; }
    [Key(1)] public required string Key { get; init; }
    [Key(2)] public string? Name { get; init; }
}

[MessagePackObject]
public sealed record AuditObjectReference
{
    [Key(0)] public required AuditObjectRole Role { get; init; }
    [Key(1)] public required AuditObject Object { get; init; }
}
