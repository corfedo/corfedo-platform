using System.Globalization;
using Corfedo.Data.Configuration.Audit;
using Corfedo.Data.Entities.Audit;

namespace Corfedo.Runtime.Audit;

/// <summary>
/// An audited object: its kind, canonical key and, for objects, a display label recorded at write time. Keys are GUIDs in lowercase
/// <c>D</c> format, numeric IDs in invariant decimal and OAuth client IDs as stored. People are never labelled.
/// </summary>
public sealed record AuditRef
{
    public required AuditObjectKind Kind { get; init; }
    public required string Key { get; init; }
    public string? Label { get; init; }

    public static AuditRef Installation() => Of(AuditObjectKind.Installation, "1");
    public static AuditRef Tenant(Guid tenantId, string? slug = null) => Of(AuditObjectKind.Tenant, tenantId, slug);
    public static AuditRef Actor(Guid actorId) => Of(AuditObjectKind.Actor, actorId);
    public static AuditRef Group(Guid groupId, string? name) => Of(AuditObjectKind.Group, groupId, name);
    public static AuditRef Repository(long repositoryId, string? name) => Of(AuditObjectKind.Repository, repositoryId, name);
    public static AuditRef SignInConnection(Guid connectionId, string? name) => Of(AuditObjectKind.SignInConnection, connectionId, name);
    public static AuditRef ScimDirectory(Guid directoryId, string? name) => Of(AuditObjectKind.ScimDirectory, directoryId, name);
    public static AuditRef ClientConnection(Guid connectionId, string? label = null) => Of(AuditObjectKind.ClientConnection, connectionId, label);
    public static AuditRef Session(Guid sessionId) => Of(AuditObjectKind.Session, sessionId);
    public static AuditRef Client(string clientId, string? name = null) => Of(AuditObjectKind.Client, clientId, name);
    public static AuditRef RecoveryCapability(Guid capabilityId) => Of(AuditObjectKind.RecoveryCapability, capabilityId);
    public static AuditRef RecoverySession(Guid sessionId) => Of(AuditObjectKind.RecoverySession, sessionId);
    public static AuditRef ForgeConnection(Guid connectionId, string? name) => Of(AuditObjectKind.ForgeConnection, connectionId, name);
    public static AuditRef DiscoveryRule(Guid ruleId, string? name) => Of(AuditObjectKind.DiscoveryRule, ruleId, name);
    public static AuditRef DiscoveryRun(Guid runId) => Of(AuditObjectKind.DiscoveryRun, runId);
    public static AuditRef Build(Guid buildId) => Of(AuditObjectKind.Build, buildId);
    public static AuditRef ArtifactStorage(Guid storageIdentity) => Of(AuditObjectKind.ArtifactStorage, storageIdentity);
    public static AuditRef Node(string nodeId) => Of(AuditObjectKind.Node, nodeId);
    public static AuditRef Finding(long findingId) => Of(AuditObjectKind.Finding, findingId);
    public static AuditRef AiProvider(Guid providerId, string? name) => Of(AuditObjectKind.AiProvider, providerId, name);
    public static AuditRef AiProfile(Guid profileId, string? name) => Of(AuditObjectKind.AiProfile, profileId, name);
    public static AuditRef Run(Guid runId) => Of(AuditObjectKind.Run, runId);
    public static AuditRef Conversation(Guid conversationId) => Of(AuditObjectKind.Conversation, conversationId);
    public static AuditRef IntegrationInstallation(Guid installationId, string? workspaceName) => Of(AuditObjectKind.IntegrationInstallation, installationId, workspaceName);
    public static AuditRef IntegrationApp(Guid appId, string? name) => Of(AuditObjectKind.IntegrationApp, appId, name);
    public static AuditRef SavedContext(Guid contextId, string? name) => Of(AuditObjectKind.SavedContext, contextId, name);

    private static AuditRef Of(AuditObjectKind kind, Guid id, string? label = null) =>
        id == Guid.Empty ? throw new ArgumentException("An audited object has a stored identity.", nameof(id)) : Of(kind, id.ToString("D"), label);

    private static AuditRef Of(AuditObjectKind kind, long id, string? label = null) => Of(kind, id.ToString(CultureInfo.InvariantCulture), label);

    private static AuditRef Of(AuditObjectKind kind, string key, string? label = null)
    {
        if (string.IsNullOrEmpty(key) || key.Length > AuditConfiguration.KeyLength)
            throw new ArgumentException("Invalid audit key.", nameof(key));
        return new() { Kind = kind, Key = key, Label = string.IsNullOrEmpty(label) ? null : label[..Math.Min(label.Length, AuditConfiguration.LabelLength)] };
    }
}
