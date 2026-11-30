using Corfedo.Contracts.Execution;
using Corfedo.Features.Access.Scim.Endpoint;

namespace Corfedo.Features.Access.Scim.Users;

/// <summary>A stored directory user as the endpoint renders it.</summary>
public sealed record ScimUserResource
{
    public required Guid UserId { get; init; }
    public required ScimUserValues Values { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>The user a request reads or changes, or the SCIM error it receives.</summary>
public sealed record ScimUserOutcome
{
    public ScimUserResource? User { get; init; }
    public ScimProblem? Problem { get; init; }
}

/// <summary>An <c>eq</c> comparison of a list filter; comparisons are joined by <c>and</c>.</summary>
public sealed record ScimUserCondition
{
    public required ScimUserFilterAttribute Attribute { get; init; }
    public required string Value { get; init; }
}

public enum ScimUserFilterAttribute { Id, UserName, ExternalId }

/// <summary>One page of the users a list request matches, in a stable order, with the number of all matches.</summary>
public sealed record ScimUserPage
{
    public required int Total { get; init; }
    public required int StartIndex { get; init; }
    public required IReadOnlyList<ScimUserResource> Users { get; init; }
}

/// <summary>Reads one live user. Reads trust the endpoint's credential check and record the credential's use.</summary>
[Operation("access.scim.users.get", PlatformRole.Scim)]
public sealed record GetScimUser : ScimRequest, ITenantSystemOperation<ScimUserOutcome>
{
    public required Guid UserId { get; init; }
}

/// <summary>Lists the live users matching every condition, one page at a time.</summary>
[Operation("access.scim.users.list", PlatformRole.Scim)]
public sealed record ListScimUsers : ScimRequest, ITenantSystemOperation<ScimUserPage>
{
    public IReadOnlyList<ScimUserCondition> Conditions { get; init; } = [];
    /// <summary>The 1-based index of the first user of the page.</summary>
    public required int StartIndex { get; init; }
    public required int Count { get; init; }

    public override void Validate()
    {
        base.Validate();
        if (StartIndex < 1 || Count is < 0 or > ScimDiscovery.MaximumResults || Conditions is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "A page starts at 1 and holds at most 200 users.");
    }
}

/// <summary>Creates a user. Changes run under the tenant access lock and check the credential again in PostgreSQL.</summary>
[Operation("access.scim.users.create", PlatformRole.Scim)]
public sealed record CreateScimUser : ScimRequest, ITenantSystemOperation<ScimUserOutcome>
{
    public required ScimUserValues Values { get; init; }
}

/// <summary>
/// Replaces a user's stored attributes; one that is not sent is cleared, except <c>active</c> and <c>externalId</c>, which stay. Okta's custom apps
/// send updates without <c>externalId</c>; a different <c>externalId</c> is refused, since it identifies the person.
/// </summary>
[Operation("access.scim.users.replace", PlatformRole.Scim)]
public sealed record ReplaceScimUser : ScimRequest, ITenantSystemOperation<ScimUserOutcome>
{
    public required Guid UserId { get; init; }
    public required ScimUserValues Values { get; init; }
}

/// <summary>Applies PATCH operations to a user in order; the result is stored only when every operation applies.</summary>
[Operation("access.scim.users.patch", PlatformRole.Scim)]
public sealed record PatchScimUser : ScimRequest, ITenantSystemOperation<ScimUserOutcome>
{
    public required Guid UserId { get; init; }
    public required IReadOnlyList<ScimUserPatch> Operations { get; init; }
}

/// <summary>Deletes a user, which becomes a tombstone: later requests for its <c>id</c> receive <c>404</c>.</summary>
[Operation("access.scim.users.delete", PlatformRole.Scim)]
public sealed record DeleteScimUser : ScimRequest, ITenantSystemOperation<ScimUserOutcome>
{
    public required Guid UserId { get; init; }
}
