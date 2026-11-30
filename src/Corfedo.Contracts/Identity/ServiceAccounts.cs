using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Identity;

public enum ServiceAccountTenantRole { RepositoryAdministrator = 1, RepositoryReader = 2 }
public enum ServiceAccountState { Active, Disabled }

[Operation("identity.service_accounts.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ServiceAccountsRead)]
[MessagePackObject]
public sealed record ListServiceAccountsRequest : IOperation<ListServiceAccountsResponse>
{
    [Key(0)] public int Limit { get; init; } = 50;
    [Key(1)] public string? Cursor { get; init; }
    public void Validate()
    {
        if (Limit is < 1 or > 100 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A service-account page requires a limit of 1–100 and a valid optional cursor.");
    }
}

[Operation("identity.service_accounts.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ServiceAccountsRead)]
[MessagePackObject]
public sealed record GetServiceAccountRequest : IOperation<GetServiceAccountResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    public void Validate()
    {
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A service account is required.");
    }
}

[MessagePackObject]
public sealed record GetServiceAccountResponse
{
    [Key(0)] public required ServiceAccountSummary ServiceAccount { get; init; }
}

[Operation("identity.service_accounts.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ServiceAccountsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateServiceAccountRequest : IOperation<CreateServiceAccountResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public string? Description { get; init; }
    [Key(2)] public required IReadOnlyList<ServiceAccountTenantRole> TenantRoles { get; init; }
    [Key(3)] public required IReadOnlyList<long> RepositoryReaderIds { get; init; }
    public void Validate() => ServiceAccountRules.Validate(Name, Description, TenantRoles, RepositoryReaderIds);
}

[MessagePackObject]
public sealed record CreateServiceAccountResponse
{
    [Key(0)] public required ServiceAccountSummary ServiceAccount { get; init; }
}

[Operation("identity.service_accounts.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ServiceAccountsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeServiceAccountRequest : IOperation<ChangeServiceAccountResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public string? Description { get; init; }
    [Key(3)] public required ServiceAccountState State { get; init; }
    [Key(4)] public required IReadOnlyList<ServiceAccountTenantRole> TenantRoles { get; init; }
    [Key(5)] public required IReadOnlyList<long> RepositoryReaderIds { get; init; }
    [Key(6)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        ServiceAccountRules.Validate(Name, Description, TenantRoles, RepositoryReaderIds);
        if (ActorId == Guid.Empty || !Enum.IsDefined(State) || ExpectedRevision <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A service-account edit requires an actor, supported state and positive revision.");
    }
}

[MessagePackObject]
public sealed record ServiceAccountSummary
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public string? Description { get; init; }
    [Key(3)] public required ServiceAccountState State { get; init; }
    [Key(4)] public required IReadOnlyList<ServiceAccountTenantRole> TenantRoles { get; init; }
    [Key(5)] public required IReadOnlyList<long> RepositoryReaderIds { get; init; }
    [Key(6)] public required int KeyCount { get; init; }
    [Key(7)] public required Guid CreatedByActorId { get; init; }
    [Key(8)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(9)] public required long Revision { get; init; }
}

[MessagePackObject]
public sealed record ListServiceAccountsResponse
{
    [Key(0)] public required IReadOnlyList<ServiceAccountSummary> ServiceAccounts { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[MessagePackObject]
public sealed record ChangeServiceAccountResponse
{
    [Key(0)] public required ServiceAccountSummary ServiceAccount { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}

public static class ServiceAccountRules
{
    public static void Validate(string name, string? description, IReadOnlyList<ServiceAccountTenantRole> roles, IReadOnlyList<long> repositoryIds)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || description is { Length: > 500 }
            || roles is null || roles.Count > 2 || roles.Any(x => !Enum.IsDefined(x)) || roles.Distinct().Count() != roles.Count
            || repositoryIds is null || repositoryIds.Any(x => x <= 0) || repositoryIds.Distinct().Count() != repositoryIds.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Provide a bounded name and description, distinct repository roles and positive repository IDs.");
    }
}
