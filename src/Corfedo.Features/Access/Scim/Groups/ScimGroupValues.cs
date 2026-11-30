using System.Text;
using Corfedo.Contracts.Access;

namespace Corfedo.Features.Access.Scim.Groups;

/// <summary>The attributes of a directory group that Corfedo stores: its name, its <c>externalId</c> and its members, by directory user ID.</summary>
public sealed record ScimGroupValues
{
    public const int IdentifierBytes = 512;

    /// <summary>The group's name, which follows the rule of every group name (<see cref="GroupRules.IsName"/>).</summary>
    public required string DisplayName { get; init; }
    public string? ExternalId { get; init; }
    /// <summary>The members' directory user IDs; null when a request does not send members, and then a replaced group keeps its members.</summary>
    public IReadOnlyList<Guid>? Members { get; init; }

    /// <summary>Why the values cannot be stored; null when they can.</summary>
    public string? Problem()
    {
        if (ScimValues.HasControl(DisplayName) || ScimValues.HasControl(ExternalId)) return "Values cannot contain control characters.";
        if (!GroupRules.IsName(DisplayName))
            return $"displayName is required: 1–{GroupRules.MaximumNameLength} characters without surrounding spaces.";
        if (ExternalId is { } external && (external.Length == 0 || Encoding.UTF8.GetByteCount(external) > IdentifierBytes))
            return $"externalId is at most {IdentifierBytes} bytes long.";
        return null;
    }
}

/// <summary>The stored attribute a group PATCH operation's path names.</summary>
public enum ScimGroupAttribute { DisplayName, ExternalId, Members }

/// <summary>
/// One PATCH operation on a group. Members are added, replaced or removed by directory user ID; a remove of <c>members</c> without values
/// removes every member.
/// </summary>
public sealed record ScimGroupPatch
{
    public required ScimPatchOp Op { get; init; }
    public required ScimGroupAttribute Attribute { get; init; }
    public string? Text { get; init; }
    /// <summary>The members an operation names; null for a remove of every member.</summary>
    public IReadOnlyList<Guid>? Members { get; init; }
}

/// <summary>PATCH operations applied in order to a group's values.</summary>
public static class ScimGroupPatching
{
    /// <summary>The values after every operation, or why an operation does not apply.</summary>
    public static (ScimGroupValues? Values, string? Problem) Apply(ScimGroupValues current, IReadOnlyList<Guid> members, IEnumerable<ScimGroupPatch> operations)
    {
        var (name, external) = (current.DisplayName, current.ExternalId);
        var list = new List<Guid>(members);
        foreach (var operation in operations)
            switch (operation.Attribute)
            {
                case ScimGroupAttribute.DisplayName when operation.Op == ScimPatchOp.Remove:
                    return (null, "displayName is required and cannot be removed.");
                case ScimGroupAttribute.DisplayName:
                    name = operation.Text ?? "";
                    break;
                case ScimGroupAttribute.ExternalId:
                    external = operation.Op == ScimPatchOp.Remove ? null : operation.Text;
                    break;
                case ScimGroupAttribute.Members when operation.Op == ScimPatchOp.Remove:
                    if (operation.Members is { } removed) list.RemoveAll(removed.ToHashSet().Contains);
                    else list.Clear();
                    break;
                case ScimGroupAttribute.Members when operation.Op == ScimPatchOp.Replace:
                    list = [.. (operation.Members ?? []).Distinct()];
                    break;
                case ScimGroupAttribute.Members:
                    var present = list.ToHashSet();
                    list.AddRange((operation.Members ?? []).Where(present.Add));
                    break;
            }
        return (new() { DisplayName = name, ExternalId = external, Members = list }, null);
    }
}
