using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;

namespace Corfedo.Ai.Runs;

/// <summary>
/// The starting invocation of a run as the run records it: the channel the chain started on with its credential, client and network
/// address.
/// </summary>
public sealed class RunProvenance(InvocationContext invocation)
{
    public AgentRunOrigin Origin => invocation.Authority.Provenance.Origin switch
    {
        InvocationChannel.Browser => AgentRunOrigin.Browser,
        InvocationChannel.Api => AgentRunOrigin.Api,
        InvocationChannel.Mcp => AgentRunOrigin.Mcp,
        InvocationChannel.Integration => AgentRunOrigin.Integration,
        _ => throw new OperationFailure(FailureCode.PermissionDenied, "Runs start from a user-facing channel.")
    };

    /// <summary>The starting credential: the session, client connection or integration installation.</summary>
    public Guid? CredentialReference => invocation.Authority.Provenance.CredentialReference;

    /// <summary>The starting credential's revision, from a channel whose revocation cancels runs (<see cref="CredentialFence"/>).</summary>
    public long? CredentialRevision => invocation.Authority.Provenance.CredentialRevision;

    /// <summary>The integration installation the invocation arrives through; null for every other channel.</summary>
    public Guid? Installation => invocation.Authority.Provenance.Channel == InvocationChannel.Integration ? CredentialReference : null;

    /// <summary>The starting client: its name, or an integration's provider kind.</summary>
    public string? ClientName => invocation.Authority.Provenance.ClientName;

    /// <summary>
    /// The source of a conversation the run starts: Slack or Teams for runs started through an installation of the provider, Api for runs started on the public
    /// API, Mcp for runs started over MCP, otherwise Web. A run continues only a conversation of its own source.
    /// </summary>
    public ConversationSource ConversationSource => Origin switch
    {
        AgentRunOrigin.Integration when ClientName == IntegrationProviders.Slack => ConversationSource.Slack,
        AgentRunOrigin.Integration when ClientName == IntegrationProviders.Teams => ConversationSource.Teams,
        AgentRunOrigin.Api => ConversationSource.Api,
        AgentRunOrigin.Mcp => ConversationSource.Mcp,
        _ => ConversationSource.Web
    };

    /// <summary>Whether a run of this invocation may continue the conversation: one of its own source, and never a Web conversation through an integration.</summary>
    public bool MayContinue(Conversation conversation) =>
        conversation.Source == ConversationSource && !(Origin == AgentRunOrigin.Integration && conversation.Source == ConversationSource.Web);

    /// <summary>
    /// Whether the invocation may read or delete the conversation: the public API sees only API conversations and MCP only MCP conversations,
    /// which no other channel sees.
    /// </summary>
    public bool MaySee(Conversation conversation) => MaySee(conversation.Source);

    /// <summary>Whether the invocation may see a conversation of the source, or watch and cancel its runs.</summary>
    public bool MaySee(ConversationSource source) => invocation.Authority.Provenance.Origin switch
    {
        InvocationChannel.Api => source == ConversationSource.Api,
        InvocationChannel.Mcp => source == ConversationSource.Mcp,
        _ => source != ConversationSource.Mcp
    };

    /// <summary>The invocation's originating connection; a run accepts client tool results only from the connection that started it.</summary>
    public Guid ContinuityId => invocation.Authority.ContinuityId;

    public void Record(AgentRun run)
    {
        var authority = invocation.Authority;
        var provenance = authority.Provenance;
        run.Origin = Origin;
        run.CredentialReference = provenance.CredentialReference;
        run.CredentialRevision = provenance.CredentialRevision;
        run.ContinuityId = authority.ContinuityId;
        run.CorrelationId = provenance.CorrelationId;
        run.UserAgent = provenance.UserAgent;
        run.ClientName = provenance.ClientName;
        run.ClientVersion = provenance.ClientVersion;
        run.NetworkAddress = provenance.NetworkAddress;
    }
}

/// <summary>The stored fields of a run that make up the authority of its tool calls.</summary>
public sealed record StoredRunAuthority
{
    public required Guid RunId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required AgentRunAuthority Authority { get; init; }
    public required DateTimeOffset Deadline { get; init; }
    public required AgentRunOrigin Origin { get; init; }
    public Guid? CredentialReference { get; init; }
    public required Guid CorrelationId { get; init; }
    public string? UserAgent { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public string? NetworkAddress { get; init; }
    public override string ToString() => $"StoredRunAuthority {{ RunId = {RunId} }}";

    public static IQueryable<StoredRunAuthority> Of(IQueryable<AgentRun> runs) => runs.Select(x => new StoredRunAuthority
    {
        RunId = x.Id, TenantId = x.TenantId, ActorId = x.EffectiveActorId, Authority = x.Authority, Deadline = x.Deadline, Origin = x.Origin,
        CredentialReference = x.CredentialReference, CorrelationId = x.CorrelationId, UserAgent = x.UserAgent, ClientName = x.ClientName,
        ClientVersion = x.ClientVersion, NetworkAddress = x.NetworkAddress
    });

    /// <summary>
    /// The authority of one tool call: the run's actor, its stored delegated permissions and selection, the run as continuity and the run's
    /// origin provenance with the call's IDs, valid until <paramref name="validUntil"/> or the run deadline, whichever is earlier.
    /// </summary>
    public InvocationAuthority Invocation(Guid toolInvocationId, DateTimeOffset validUntil)
    {
        var deadline = Deadline.ToUniversalTime();
        return new()
        {
            ActorId = ActorId, TenantId = TenantId,
            Permissions = new() { Repository = (RepositoryPermissions)Authority.RepositoryPermissions, Tenant = (TenantPermissions)Authority.TenantPermissions },
            Selection = new()
            {
                Repositories = Authority.AllRepositories
                    ? ResourceKindSelection.All : new() { Mode = ResourceSelectionMode.Only, Ids = Authority.RepositoryIds }
            },
            ValidUntil = validUntil < deadline ? validUntil : deadline, ContinuityId = RunId,
            Provenance = new()
            {
                CorrelationId = CorrelationId, Channel = InvocationChannel.Ai, Origin = (InvocationChannel)Origin, CredentialReference = CredentialReference,
                RunId = RunId, ToolInvocationId = toolInvocationId, UserAgent = UserAgent, ClientName = ClientName, ClientVersion = ClientVersion,
                NetworkAddress = NetworkAddress
            }
        };
    }
}
