using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Identity;

/// <summary>Client identifiers that are Client ID Metadata Document URLs.</summary>
public static class ClientIdentifiers
{
    public const int MaximumLength = 512;

    /// <summary>
    /// A client identifier URL in canonical form: HTTPS, a path other than /, no userinfo, query, fragment or dot segments, at most
    /// <see cref="MaximumLength"/> characters. Comparison stays exact.
    /// </summary>
    public static bool IsClientIdUrl(string? value) =>
        value is { Length: <= MaximumLength } && value.StartsWith("https://", StringComparison.Ordinal)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.AbsoluteUri == value && uri.UserInfo.Length == 0
        && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath != "/"
        && !value.Contains("/./", StringComparison.Ordinal) && !value.Contains("/../", StringComparison.Ordinal)
        && !value.EndsWith("/.", StringComparison.Ordinal) && !value.EndsWith("/..", StringComparison.Ordinal);
}

/// <summary>A supported client: the catalogue name administrators select and the client ID URLs its vendor publishes.</summary>
public sealed record ClientCatalogueEntry
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<string> ClientIds { get; init; }
}

/// <summary>
/// Clients qualified with Corfedo, selectable by name, with the metadata documents their vendors publish or, for clients that publish
/// none but accept a configured document URL, Corfedo's document at clients.corfedo.ai.
/// </summary>
public static class ClientCatalogue
{
    public static readonly IReadOnlyList<ClientCatalogueEntry> Entries =
    [
        new() { Name = "claude-code", DisplayName = "Claude Code", ClientIds = ["https://claude.ai/oauth/claude-code-client-metadata"] },
        new() { Name = "claude", DisplayName = "Claude", ClientIds = ["https://claude.ai/oauth/mcp-oauth-client-metadata"] },
        new() { Name = "cursor", DisplayName = "Cursor", ClientIds = ["https://cursor.com/oauth/mcp-client.json"] },
        new() { Name = "codex", DisplayName = "OpenAI Codex", ClientIds = ["https://chatgpt.com/oauth/codex/client.json"] },
        new() { Name = "vscode", DisplayName = "Visual Studio Code", ClientIds = ["https://vscode.dev/oauth/client-metadata.json"] },
        new() { Name = "antigravity", DisplayName = "Antigravity", ClientIds = ["https://antigravity.google/oauth/client-metadata.json"] },
        new() { Name = "copilot-cli", DisplayName = "GitHub Copilot CLI", ClientIds = ["https://github.com/copilot/cli/client-metadata.json"] },
        // Kiro publishes no document; users configure Corfedo's document for it as oauth.clientMetadataUrl.
        new() { Name = "kiro", DisplayName = "Kiro", ClientIds = ["https://clients.corfedo.ai/kiro.json"] },
        new() { Name = "goose", DisplayName = "Goose", ClientIds = ["https://goose-docs.ai/oauth/client-metadata.json"] }
    ];

    public static ClientCatalogueEntry? Find(string name) => Entries.FirstOrDefault(x => x.Name == name);

    public static ClientCatalogueEntry? FindByClientId(string clientId) => Entries.FirstOrDefault(x => x.ClientIds.Contains(clientId, StringComparer.Ordinal));

    /// <summary>An app's name: the catalogue's, else its registered display name; null when it has neither.</summary>
    public static string? DisplayName(string clientId, string? registeredName) =>
        FindByClientId(clientId)?.DisplayName ?? (string.IsNullOrEmpty(registeredName) ? null : registeredName);
}

public enum McpClientSelection { All, Selected }

/// <summary>Who may connect clients on a channel, with interactive connections and API keys alike.</summary>
public enum ChannelAccess { AllMembers, Groups, Off }

/// <summary>A group whose members may connect on a channel, named so that administrators without group administration can read it.</summary>
[MessagePackObject]
public sealed record ClientAccessGroup
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
}

/// <summary>
/// Which channels and MCP clients the workspace admits the caller on, for members choosing how to connect: whether each channel is open
/// to the caller, catalogue names of the selected clients and whether custom client IDs are selected, without the custom client IDs,
/// the groups or the policy revision.
/// </summary>
[Operation("identity.client_access.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetClientAccessRequest : IOperation<GetClientAccessResponse>;

[MessagePackObject]
public sealed record GetClientAccessResponse
{
    /// <summary>Whether the caller may connect on the API: the channel is open to every member or to a group the caller belongs to.</summary>
    [Key(0)] public required bool ApiEnabled { get; init; }
    /// <summary>Whether the caller may connect on MCP, as for <see cref="ApiEnabled"/>.</summary>
    [Key(1)] public required bool McpEnabled { get; init; }
    [Key(2)] public required McpClientSelection McpClients { get; init; }
    /// <summary>With <see cref="McpClientSelection.Selected"/>: the selected catalogue names; empty otherwise.</summary>
    [Key(3)] public required IReadOnlyList<string> SelectedCatalogueClients { get; init; }
    /// <summary>With <see cref="McpClientSelection.Selected"/>: whether custom client ID URLs are selected.</summary>
    [Key(4)] public required bool CustomClientsSelected { get; init; }
}

/// <summary>The workspace's client policy and the catalogue administrators select MCP clients from.</summary>
[Operation("identity.client_policy.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ClientApplicationsRead)]
[MessagePackObject]
public sealed record GetClientPolicyRequest : IOperation<GetClientPolicyResponse>;

[MessagePackObject]
public sealed record GetClientPolicyResponse
{
    [Key(0)] public required ClientPolicyView Policy { get; init; }
    /// <summary>The groups the caller belongs to, so that an administrator sees when a change would close a channel to them.</summary>
    [Key(1)] public required IReadOnlyList<Guid> CallerGroups { get; init; }
}

/// <summary>
/// Replaces the workspace's client policy: who may connect on the API and MCP, and which MCP clients members may authorize. Existing
/// connections and API keys a change excludes lose access once the change feed delivers it.
/// </summary>
[Operation("identity.client_policy.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ClientApplicationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetClientPolicyRequest : IOperation<SetClientPolicyResponse>
{
    public const int MaximumSelectedClients = 100;
    public const int MaximumGroups = 100;

    [Key(0)] public required ChannelAccess ApiAccess { get; init; }
    /// <summary>With <see cref="ChannelAccess.Groups"/>: 1–<see cref="MaximumGroups"/> distinct groups; empty otherwise.</summary>
    [Key(1)] public required IReadOnlyList<Guid> ApiGroups { get; init; }
    [Key(2)] public required ChannelAccess McpAccess { get; init; }
    /// <summary>With <see cref="ChannelAccess.Groups"/>: 1–<see cref="MaximumGroups"/> distinct groups; empty otherwise.</summary>
    [Key(3)] public required IReadOnlyList<Guid> McpGroups { get; init; }
    [Key(4)] public required McpClientSelection McpClients { get; init; }
    /// <summary>With <see cref="McpClientSelection.Selected"/>: catalogue names and custom client ID URLs; empty otherwise.</summary>
    [Key(5)] public required IReadOnlyList<string> SelectedMcpClients { get; init; }
    [Key(6)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        Channel(ApiAccess, ApiGroups);
        Channel(McpAccess, McpGroups);
        if (!Enum.IsDefined(McpClients) || ExpectedRevision < 0 || SelectedMcpClients is null || SelectedMcpClients.Count > MaximumSelectedClients
            || (McpClients == McpClientSelection.All && SelectedMcpClients.Count > 0)
            || SelectedMcpClients.Any(x => x is null || (ClientCatalogue.Find(x) is null && !ClientIdentifiers.IsClientIdUrl(x)))
            || SelectedMcpClients.Distinct(StringComparer.Ordinal).Count() != SelectedMcpClients.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                "A supported MCP client mode, distinct catalogue names or client ID URLs (only when selecting) and a non-negative revision are required.");
    }

    private static void Channel(ChannelAccess access, IReadOnlyList<Guid>? groups)
    {
        if (!Enum.IsDefined(access) || groups is null || groups.Count > MaximumGroups || groups.Any(x => x == Guid.Empty)
            || groups.Distinct().Count() != groups.Count || (access == ChannelAccess.Groups) != (groups.Count > 0))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Channel access is all members or off without groups, or 1–{MaximumGroups} distinct groups.");
    }
}

[MessagePackObject]
public sealed record SetClientPolicyResponse
{
    [Key(0)] public required ClientPolicyView Policy { get; init; }
}

[MessagePackObject]
public sealed record ClientPolicyView
{
    [Key(0)] public required ChannelAccess ApiAccess { get; init; }
    [Key(1)] public required IReadOnlyList<ClientAccessGroup> ApiGroups { get; init; }
    [Key(2)] public required ChannelAccess McpAccess { get; init; }
    [Key(3)] public required IReadOnlyList<ClientAccessGroup> McpGroups { get; init; }
    [Key(4)] public required McpClientSelection McpClients { get; init; }
    [Key(5)] public required IReadOnlyList<string> SelectedMcpClients { get; init; }
    [Key(6)] public required IReadOnlyList<ClientCatalogueItem> Catalogue { get; init; }
    [Key(7)] public required long Revision { get; init; }
}

[MessagePackObject]
public sealed record ClientCatalogueItem
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required string DisplayName { get; init; }
    [Key(2)] public required IReadOnlyList<string> ClientIds { get; init; }
}
