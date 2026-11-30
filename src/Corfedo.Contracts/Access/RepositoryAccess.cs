using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

/// <summary>The tenant setting applied to every active human member on every active repository.</summary>
public enum AccessBaseRepositoryRole { None = 0, Reader = 1 }

public enum RepositoryBindingSubjectKind { User, ServiceAccount, Group }

internal static class RepositoryAccessRules
{
    public const int MaximumBindingChanges = 100;
    public const int MaximumListedBindings = 500;

    public static void Repository(long repositoryId)
    {
        if (repositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID is required.");
    }
}

/// <summary>
/// Who has access to one repository and through what: direct user, service-account and group bindings, the tenant roles that confer
/// repository permissions on every repository, the number of active administrators and the base repository role. Lists hold at most
/// 500 entries each; the counts include the rest.
/// </summary>
[Operation("access.repositories.access.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.AdministrationRead)]
[MessagePackObject]
public sealed record GetRepositoryAccessRequest : IOperation<GetRepositoryAccessResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    public void Validate() => RepositoryAccessRules.Repository(RepositoryId);
}

[MessagePackObject]
public sealed record GetRepositoryAccessResponse
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
    [Key(2)] public required IReadOnlyList<RepositoryBinding> Bindings { get; init; }
    [Key(3)] public required int BindingCount { get; init; }
    [Key(4)] public required IReadOnlyList<RepositoryTenantRoleBinding> TenantRoleBindings { get; init; }
    [Key(5)] public required int TenantRoleBindingCount { get; init; }
    [Key(6)] public required int AdministratorCount { get; init; }
    [Key(7)] public required AccessBaseRepositoryRole BaseRole { get; init; }
}

[MessagePackObject]
public sealed record RepositoryBindingSubject
{
    [Key(0)] public required RepositoryBindingSubjectKind Kind { get; init; }
    [Key(1)] public required Guid Id { get; init; }
    [Key(2)] public string? Name { get; init; }
}

[MessagePackObject]
public sealed record RepositoryBinding
{
    [Key(0)] public required RepositoryBindingSubject Subject { get; init; }
    [Key(1)] public required AccessRepositoryRole Role { get; init; }
}

/// <summary>A tenant role that confers repository permissions on every repository, bound to an actor or a group.</summary>
[MessagePackObject]
public sealed record RepositoryTenantRoleBinding
{
    [Key(0)] public required RepositoryBindingSubject Subject { get; init; }
    [Key(1)] public required AccessTenantRole Role { get; init; }
}

/// <summary>A user or group binding to add or remove; service-account access is edited on the service account.</summary>
[MessagePackObject]
public sealed record RepositoryBindingChange
{
    [Key(0)] public required RepositoryBindingSubjectKind Kind { get; init; }
    [Key(1)] public required Guid Id { get; init; }
    [Key(2)] public required AccessRepositoryRole Role { get; init; }
}

/// <summary>
/// Adds and removes user and group bindings on one repository. Users must be tenant members and groups live. Each added or removed
/// binding requires the caller to hold, on that repository, administration plus every permission the role confers.
/// </summary>
[Operation("access.repositories.access.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.AdministrationWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeRepositoryAccessRequest : IOperation<ChangeRepositoryAccessResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public IReadOnlyList<RepositoryBindingChange> Add { get; init; } = [];
    [Key(2)] public IReadOnlyList<RepositoryBindingChange> Remove { get; init; } = [];
    [Key(3)] public required long ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        RepositoryAccessRules.Repository(RepositoryId);
        if (Add is null || Remove is null || Add.Count > RepositoryAccessRules.MaximumBindingChanges || Remove.Count > RepositoryAccessRules.MaximumBindingChanges
            || Add.Count + Remove.Count == 0 || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Add or remove 1–{RepositoryAccessRules.MaximumBindingChanges} bindings each against a positive access revision.");
        var all = Add.Concat(Remove).ToArray();
        if (all.Any(x => x is null || x.Id == Guid.Empty || x.Kind is not (RepositoryBindingSubjectKind.User or RepositoryBindingSubjectKind.Group)
                || !Enum.IsDefined(x.Role))
            || all.Distinct().Count() != all.Length)
            throw new OperationFailure(FailureCode.InvalidArgument, "Name each user or group binding once, with a supported repository role.");
    }
}

[MessagePackObject]
public sealed record ChangeRepositoryAccessResponse
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}

public enum RepositoryAccessSourceKind { Administrator, BaseRole, Direct, Group, TenantRole, GroupTenantRole }

/// <summary>
/// One reason a member has access to a repository. <see cref="RepositoryRole"/> is set for administrator, base-role, direct and group
/// sources; <see cref="TenantRole"/> for tenant-role sources; <see cref="Group"/> for sources through a group.
/// </summary>
[MessagePackObject]
public sealed record RepositoryAccessSource
{
    [Key(0)] public required RepositoryAccessSourceKind Kind { get; init; }
    [Key(1)] public AccessRepositoryRole? RepositoryRole { get; init; }
    [Key(2)] public AccessTenantRole? TenantRole { get; init; }
    [Key(3)] public RepositoryBindingSubject? Group { get; init; }
}

/// <summary>
/// Why one member has access to one repository: every source, additively. A member whose status is not Active has none of it in effect; its
/// sources are still listed so an administrator sees what restoring the member's access brings back.
/// </summary>
[Operation("access.repositories.access.explain", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.AdministrationRead)]
[MessagePackObject]
public sealed record ExplainRepositoryAccessRequest : IOperation<ExplainRepositoryAccessResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required Guid ActorId { get; init; }
    public void Validate()
    {
        RepositoryAccessRules.Repository(RepositoryId);
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A member is required.");
    }
}

[MessagePackObject]
public sealed record ExplainRepositoryAccessResponse
{
    [Key(0)] public required RepositoryBindingSubject Member { get; init; }
    /// <summary>The member's status, as <see cref="MemberSummary.Status"/>.</summary>
    [Key(1)] public required IReadOnlyList<MemberStatus> Status { get; init; }
    [Key(2)] public required IReadOnlyList<RepositoryAccessSource> Sources { get; init; }
    [Key(3)] public required long AccessRevision { get; init; }
}

/// <summary>Sets the base repository role. Requires the Administrator membership role, because it grants a role on every repository.</summary>
[Operation("access.base_repository_role.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetBaseRepositoryRoleRequest : IOperation<SetBaseRepositoryRoleResponse>
{
    [Key(0)] public required AccessBaseRepositoryRole Role { get; init; }
    [Key(1)] public required long ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        if (!Enum.IsDefined(Role) || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A supported base repository role and positive access revision are required.");
    }
}

[MessagePackObject]
public sealed record SetBaseRepositoryRoleResponse
{
    [Key(0)] public required AccessBaseRepositoryRole Role { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}
