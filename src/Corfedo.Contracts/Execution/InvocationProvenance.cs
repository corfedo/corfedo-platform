using MessagePack;

namespace Corfedo.Contracts.Execution;

/// <summary>The provider kinds integration ingress records as the client name.</summary>
public static class IntegrationProviders
{
    public const string Slack = "slack";
    public const string Teams = "teams";
}

[MessagePackObject]
public sealed record InvocationProvenance
{
    [Key(0)] public required Guid CorrelationId { get; init; }
    [Key(1)] public required InvocationChannel Channel { get; init; }
    [Key(2)] public required InvocationChannel Origin { get; init; }
    [Key(3)] public Guid? CredentialReference { get; init; }
    [Key(4)] public Guid? RunId { get; init; }
    [Key(5)] public Guid? ToolInvocationId { get; init; }
    [Key(6)] public string? UserAgent { get; init; }
    [Key(7)] public string? ClientName { get; init; }
    [Key(8)] public string? ClientVersion { get; init; }
    [Key(9)] public string? NetworkAddress { get; init; }
    /// <summary>
    /// The credential's revision, from a channel whose revocation cancels runs; a run start at or below the credential's revoked revision is
    /// refused.
    /// </summary>
    [Key(10)] public long? CredentialRevision { get; init; }
    [IgnoreMember] public InvocationPerformerKind PerformerKind => RunId is null ? InvocationPerformerKind.Actor : InvocationPerformerKind.Agent;

    public void Validate()
    {
        if (CorrelationId == Guid.Empty || !Enum.IsDefined(Channel) || Channel == InvocationChannel.Unspecified
            || !Enum.IsDefined(Origin) || Origin == InvocationChannel.Unspecified || CredentialReference == Guid.Empty
            || RunId == Guid.Empty || ToolInvocationId == Guid.Empty || (RunId is null) != (ToolInvocationId is null)
            || UserAgent?.Length > 512 || ClientName?.Length > 128 || ClientVersion?.Length > 64 || NetworkAddress?.Length > 64
            || (NetworkAddress is not null && !System.Net.IPAddress.TryParse(NetworkAddress, out _))
            || CredentialRevision < 0 || (CredentialRevision is not null && CredentialReference is null)
            // Integration ingress names its installation with its revision and provider kind; the provider's servers have no user agent or
            // address worth recording.
            || (Channel == InvocationChannel.Integration
                && (CredentialReference is null || CredentialRevision is null || string.IsNullOrEmpty(ClientName) || UserAgent is not null
                    || NetworkAddress is not null)))
            throw new OperationFailure(FailureCode.Unauthenticated, "Invalid invocation provenance.");
    }
}
