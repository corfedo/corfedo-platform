using System.Text.Json;
using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser view of the workspace audit log. Enums mirror the Gateway enums by member name.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAuditCategory>))]
public enum BrowserAuditCategory { Access, SignIn, Identity, Sources, Processing, Ai, Security, Integrations }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAuditKind>))]
public enum BrowserAuditKind { Change, Activity }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAuditSource>))]
public enum BrowserAuditSource { Invocation, SignIn, OAuth, Operator, Worker, Engine, Directory }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAuditChannel>))]
public enum BrowserAuditChannel { Browser, Api, Mcp, Ai, Issuer, Integration }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAuditObjectType>))]
public enum BrowserAuditObjectType
{
    Installation, Tenant, Actor, Group, Repository, SignInConnection, ClientConnection, Session, Client, RecoveryCapability, RecoverySession,
    ForgeConnection, DiscoveryRule, DiscoveryRun, Build, ArtifactStorage, DiscoverySnapshot, Node, Finding, AiProvider, AiProfile, Run,
    Conversation, IntegrationInstallation, IntegrationApp, SavedContext, ScimDirectory
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAuditObjectRole>))]
public enum BrowserAuditObjectRole { Member, Holder, Repository, Owner, Requester, Node, Connection, Profile, Client, Directory }

public sealed record BrowserAuditPage
{
    public required IReadOnlyList<BrowserAuditEvent> Events { get; init; }
    public string? NextCursor { get; init; }
}

/// <summary>The Settings overview's latest settings changes.</summary>
public sealed record BrowserRecentAuditChanges
{
    public required IReadOnlyList<BrowserAuditEvent> Events { get; init; }
}

/// <summary>One audited change; the network address is present only while the workspace shows network addresses.</summary>
public sealed record BrowserAuditEvent
{
    public required Guid AuditEventId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string Action { get; init; }
    public required Guid ActorId { get; init; }
    public string? ActorName { get; init; }
    public required bool ActorIsSystem { get; init; }
    public required BrowserAuditSource Source { get; init; }
    public required string SourceName { get; init; }
    public BrowserAuditChannel? Channel { get; init; }
    public Guid? RunId { get; init; }
    public Guid? CorrelationId { get; init; }
    public string? UserAgent { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public string? NetworkAddress { get; init; }
    public required BrowserAuditObject Subject { get; init; }
    public required IReadOnlyList<BrowserAuditReference> References { get; init; }
    /// <summary>The action's detail record.</summary>
    public JsonElement? Detail { get; init; }
}

public sealed record BrowserAuditObject
{
    public required BrowserAuditObjectType Type { get; init; }
    public required string Key { get; init; }
    public string? Name { get; init; }
}

public sealed record BrowserAuditReference
{
    public required BrowserAuditObjectRole Role { get; init; }
    public required BrowserAuditObject Object { get; init; }
}

public sealed record BrowserNetworkAddressesChange
{
    public required bool Show { get; init; }
}
public sealed record BrowserCredentialMaskingChange
{
    public required bool Enabled { get; init; }
}
/// <summary>
/// The workspace's repositories with a serving build, each in the first state that applies: built with the current workspace inputs, paused
/// (indexing disabled, no eligible connection or no indexer that can run the build), failed at the current inputs, or pending.
/// </summary>
public sealed record BrowserBuildInputProgress
{
    public required int Current { get; init; }
    public required int Paused { get; init; }
    public required int Failed { get; init; }
    public required int Pending { get; init; }
    public required int Total { get; init; }
}
