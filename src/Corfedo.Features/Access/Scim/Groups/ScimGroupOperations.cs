using Corfedo.Contracts.Execution;
using Corfedo.Features.Access.Scim.Endpoint;

namespace Corfedo.Features.Access.Scim.Groups;

/// <summary>A directory group, or a group offered to the directory, as the endpoint renders it; members are directory user IDs.</summary>
public sealed record ScimGroupResource
{
    public required Guid GroupId { get; init; }
    public required string DisplayName { get; init; }
    public string? ExternalId { get; init; }
    public IReadOnlyList<Guid> Members { get; init; } = [];
}

/// <summary>An <c>eq</c> comparison of a group list filter; comparisons are joined by <c>and</c>.</summary>
public sealed record ScimGroupCondition
{
    public required ScimGroupFilterAttribute Attribute { get; init; }
    public required string Value { get; init; }
}

public enum ScimGroupFilterAttribute { Id, DisplayName, ExternalId }

/// <summary>One page of the groups a list request matches, in a stable order, with the number of all matches.</summary>
public sealed record ScimGroupPage
{
    public required int Total { get; init; }
    public required int StartIndex { get; init; }
    public required IReadOnlyList<ScimGroupResource> Groups { get; init; }
    /// <summary>The SCIM error the request receives instead of the page.</summary>
    public ScimProblem? Problem { get; init; }
}

/// <summary>The group a request reads or changes, or the SCIM error it receives.</summary>
public sealed record ScimGroupOutcome
{
    public ScimGroupResource? Group { get; init; }
    public ScimProblem? Problem { get; init; }
}

/// <summary>Reads one group of the directory, or one offered to it. Reads trust the endpoint's credential check and record the credential's
/// use.</summary>
[Operation("access.scim.groups.get", PlatformRole.Scim)]
public sealed record GetScimGroup : ScimRequest, ITenantSystemOperation<ScimGroupOutcome>
{
    public required Guid GroupId { get; init; }
    /// <summary>Whether the resource lists its members; <c>excludedAttributes=members</c> leaves them out.</summary>
    public bool Members { get; init; } = true;
}

/// <summary>
/// Lists the groups matching every condition, one page at a time: the directory's groups, groups offered to it by name, and groups offered to it
/// by object ID when a condition names their <c>externalId</c> or <c>id</c>.
/// </summary>
[Operation("access.scim.groups.list", PlatformRole.Scim)]
public sealed record ListScimGroups : ScimRequest, ITenantSystemOperation<ScimGroupPage>
{
    public IReadOnlyList<ScimGroupCondition> Conditions { get; init; } = [];
    /// <summary>The 1-based index of the first group of the page.</summary>
    public required int StartIndex { get; init; }
    public required int Count { get; init; }
    public bool Members { get; init; } = true;

    public override void Validate()
    {
        base.Validate();
        if (StartIndex < 1 || Count is < 0 or > ScimDiscovery.MaximumResults || Conditions is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "A page starts at 1 and holds at most 200 groups.");
    }
}

/// <summary>
/// Creates a group, or takes over the group offered to the directory with the same object ID (<c>externalId</c>) or name. Changes run under the
/// tenant access lock and check the credential again in PostgreSQL.
/// </summary>
[Operation("access.scim.groups.create", PlatformRole.Scim)]
public sealed record CreateScimGroup : ScimRequest, ITenantSystemOperation<ScimGroupOutcome>
{
    public required ScimGroupValues Values { get; init; }
}

/// <summary>Replaces a group's name and members; a request without <c>externalId</c> or <c>members</c> keeps them.</summary>
[Operation("access.scim.groups.replace", PlatformRole.Scim)]
public sealed record ReplaceScimGroup : ScimRequest, ITenantSystemOperation<ScimGroupOutcome>
{
    public required Guid GroupId { get; init; }
    public required ScimGroupValues Values { get; init; }
}

/// <summary>Applies PATCH operations to a group in order; the result is stored only when every operation applies.</summary>
[Operation("access.scim.groups.patch", PlatformRole.Scim)]
public sealed record PatchScimGroup : ScimRequest, ITenantSystemOperation<ScimGroupOutcome>
{
    public required Guid GroupId { get; init; }
    public required IReadOnlyList<ScimGroupPatch> Operations { get; init; }
}

/// <summary>Deletes a directory group through the workspace's group deletion; a group only offered to the directory is not found.</summary>
[Operation("access.scim.groups.delete", PlatformRole.Scim)]
public sealed record DeleteScimGroup : ScimRequest, ITenantSystemOperation<ScimGroupOutcome>
{
    public required Guid GroupId { get; init; }
}
