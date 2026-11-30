using Corfedo.Contracts.Authorization;
using MessagePack;

namespace Corfedo.Contracts.Execution;

/// <summary>
/// The platform roles, which own operations. <see cref="Operator"/> is not a serving role: it owns the system operations of the operator
/// commands, which only the command process hosts, on the deployment credential. <see cref="Scim"/> serves the SCIM endpoint of workspace
/// directories.
/// </summary>
public enum PlatformRole
{
    Web, Api, Mcp, [ExposedOwner] Gateway, Control, Worker, [ExposedOwner] AiApi, AiExecutor, Issuer, Webhooks, Integrations, [ExposedOwner] AiScripts,
    Operator, Scim
}

/// <summary>
/// An owner whose operations other processes invoke over the internal listener. The process that hosts it serves that listener; callers in
/// other processes reach it at <c>Workload:Addresses:&lt;owner&gt;</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class ExposedOwnerAttribute : Attribute;

/// <summary>
/// The channel an invocation arrives through. <see cref="Issuer"/> is the issuer's sign-in callback, which invokes only workspace admission and
/// test sign-in recording;
/// <see cref="Integration"/> is integration ingress, such as Slack events, on behalf of a linked user.
/// </summary>
public enum InvocationChannel { Unspecified, Browser, Api, Mcp, Ai, Issuer, Integration }
public enum InvocationPerformerKind { Actor, Agent }

[MessagePackObject]
public sealed record InvocationAuthority
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required Guid TenantId { get; init; }
    [Key(2)] public required DelegatedPermissions Permissions { get; init; }
    [Key(3)] public required ResourceSelection Selection { get; init; }
    [Key(4)] public required DateTimeOffset ValidUntil { get; init; }
    [Key(5)] public required Guid ContinuityId { get; init; }
    [Key(6)] public required InvocationProvenance Provenance { get; init; }
    public override string ToString() => nameof(InvocationAuthority);

    public void Validate()
    {
        if (ActorId == Guid.Empty || TenantId == Guid.Empty || ContinuityId == Guid.Empty
            || ValidUntil.Offset != TimeSpan.Zero || ValidUntil == default
            || Permissions is null || Selection is null || Provenance is null)
            throw new OperationFailure(FailureCode.Unauthenticated, "Invalid invocation authority.");
        Permissions.Validate();
        Selection.Validate();
        Provenance.Validate();
    }
}

public sealed class OperationFailure : Exception
{
    public OperationFailure(FailureCode code, string message) : base(message) => Code = code;

    /// <summary>A failure caused by <paramref name="cause"/>, which stays in the process; the transport carries only the code and message.</summary>
    public OperationFailure(FailureCode code, string message, Exception cause) : base(message, cause) => Code = code;

    public FailureCode Code { get; }
    // Authorized canonical repository names the caller may mean, at most 10: matches of an AmbiguousRepository name, or similar names of a
    // RepositoryNotFound name.
    public IReadOnlyList<string> Candidates { get; init; } = [];
}
