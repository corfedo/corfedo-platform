namespace Corfedo.Contracts.Execution;

/// <summary>Endpoint metadata: requests to this endpoint are admitted for the channel before the handler runs.</summary>
public sealed record ChannelAdmission
{
    public required InvocationChannel Channel { get; init; }
    public ChannelCredential Credential { get; init; } = ChannelCredential.Default;
    /// <summary>
    /// Admits when a credential is presented: a request without a current credential reaches the handler anonymously, without an authority.
    /// Other admission failures fail the request as for a required label.
    /// </summary>
    public bool Optional { get; init; }
    /// <summary>The authentication scheme challenged when admission fails as unauthenticated; null for the token validation scheme.</summary>
    public string? ChallengeScheme { get; init; }
    /// <summary>Scopes appended to the challenge, from which clients take their initial scope.</summary>
    public IReadOnlyList<string>? ChallengeScopes { get; init; }
}

/// <summary>The credential a channel's label names: the channel's default credential or, on Browser, the setup session cookie.</summary>
public enum ChannelCredential { Default, Setup }

/// <summary>Request feature set when admission failed; the channel's error stage writes the body in its format.</summary>
public sealed record ChannelAdmissionFailure
{
    public required FailureCode Code { get; init; }
    /// <summary>The failure's message for channels whose bodies carry one.</summary>
    public required string Message { get; init; }
}
