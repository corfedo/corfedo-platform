using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;

namespace Corfedo.Channel.Web;

internal static class BrowserMapping
{
    internal static BrowserApiKeyPolicy ApiKeyPolicy(ApiKeyPolicyView policy) => new()
    { PersonalApiKeys = (BrowserTenantApiKeySetting)policy.PersonalApiKeys,
        PersonalMaxLifetimeDays = policy.PersonalMaxLifetimeDays, ServiceMaxLifetimeDays = policy.ServiceMaxLifetimeDays,
        PersonalKeysEnabled = policy.PersonalKeysEnabled, PersonalDefaultLifetime = policy.PersonalDefaultLifetime,
        PersonalMaximumLifetime = policy.PersonalMaximumLifetime, ServiceMaximumLifetime = policy.ServiceMaximumLifetime,
        InstallationDefaults = new() { Enabled = policy.InstallationDefaults.Enabled, DefaultLifetime = policy.InstallationDefaults.DefaultLifetime,
            MaximumLifetime = policy.InstallationDefaults.MaximumLifetime }, Revision = Revision(policy.Revision) };
    internal static BrowserRepositoryChoice RepositoryChoice(RepositoryChoice choice) => new()
    { RepositoryId = Revision(choice.RepositoryId), Name = choice.Name, Provider = choice.Provider, ForgeHost = choice.ForgeHost, CodeReadable = choice.CodeReadable };
    internal static RepositoryPermissions Permission(BrowserRepositoryListAccess? access) => access switch
    {
        null or BrowserRepositoryListAccess.Metadata => RepositoryPermissions.MetadataRead,
        BrowserRepositoryListAccess.Code => RepositoryPermissions.CodeRead,
        BrowserRepositoryListAccess.Dependencies => RepositoryPermissions.DependenciesRead,
        BrowserRepositoryListAccess.Security => RepositoryPermissions.SecurityRead,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unknown repository access.")
    };
    internal static string Revision(long revision) => revision.ToString(CultureInfo.InvariantCulture);
    internal static long Revision(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) && revision > 0
        ? revision : throw new OperationFailure(FailureCode.InvalidArgument, "A positive decimal access revision is required.");
    internal static long RepositoryId(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
        ? id : throw new OperationFailure(FailureCode.InvalidArgument, "A positive decimal repository ID is required.");
    internal static long RevisionOrZero(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
        ? revision : throw new OperationFailure(FailureCode.InvalidArgument, "A non-negative decimal revision is required.");
    internal static AccessMemberRole Role(BrowserMemberRole role) => role switch
    {
        BrowserMemberRole.Member => AccessMemberRole.Member, BrowserMemberRole.Administrator => AccessMemberRole.Administrator,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported member role.")
    };
    internal static BrowserMemberRole Role(AccessMemberRole role) => role switch
    {
        AccessMemberRole.Member => BrowserMemberRole.Member, AccessMemberRole.Administrator => BrowserMemberRole.Administrator,
        _ => throw new InvalidOperationException("Unsupported member role.")
    };
    internal static AccessMemberState State(BrowserMemberState state) => state switch
    {
        BrowserMemberState.Active => AccessMemberState.Active, BrowserMemberState.Suspended => AccessMemberState.Suspended,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported member state.")
    };
    internal static BrowserMemberStanding Standing(MemberStanding standing) => standing switch
    {
        MemberStanding.Active => BrowserMemberStanding.Active, MemberStanding.Suspended => BrowserMemberStanding.Suspended,
        MemberStanding.DirectoryDeactivated => BrowserMemberStanding.DirectoryDeactivated, MemberStanding.NotProvisioned => BrowserMemberStanding.NotProvisioned,
        MemberStanding.RemovedByDirectory => BrowserMemberStanding.RemovedByDirectory,
        _ => throw new InvalidOperationException("Unsupported member standing.")
    };
    internal static MemberStatus Status(BrowserMemberStatus status) => status switch
    {
        BrowserMemberStatus.Active => MemberStatus.Active, BrowserMemberStatus.Suspended => MemberStatus.Suspended,
        BrowserMemberStatus.DirectoryDeactivated => MemberStatus.DirectoryDeactivated, BrowserMemberStatus.NotProvisioned => MemberStatus.NotProvisioned,
        BrowserMemberStatus.AccountDisabled => MemberStatus.AccountDisabled,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported member status.")
    };
    internal static BrowserMemberStatus[] Status(IReadOnlyList<MemberStatus> status) => status.Select(x => x switch
    {
        MemberStatus.Active => BrowserMemberStatus.Active, MemberStatus.Suspended => BrowserMemberStatus.Suspended,
        MemberStatus.DirectoryDeactivated => BrowserMemberStatus.DirectoryDeactivated, MemberStatus.NotProvisioned => BrowserMemberStatus.NotProvisioned,
        MemberStatus.AccountDisabled => BrowserMemberStatus.AccountDisabled,
        _ => throw new InvalidOperationException("Unsupported member status.")
    }).ToArray();
    internal static BrowserMemberDirectory Directory(ManagingDirectory directory) => new()
        { DirectoryId = directory.DirectoryId, ConnectionId = directory.ConnectionId, ConnectionName = directory.ConnectionName, Preset = (BrowserSignInTemplate)directory.Preset };
    internal static BrowserClientConnection Connection(ClientConnectionSummary x) => new()
    {
        ClientConnectionId = x.ClientConnectionId, ActorId = x.ActorId, ClientId = x.ClientId, Resource = x.Resource, Kind = Kind(x.Kind),
        ActorKind = x.ActorKind switch { ClientConnectionActorKind.User => BrowserClientConnectionActorKind.User,
            ClientConnectionActorKind.ServiceAccount => BrowserClientConnectionActorKind.ServiceAccount, _ => throw new InvalidOperationException("Unsupported connection actor kind.") },
        Label = x.Label, KeyIds = x.KeyIds, RepositorySelection = new()
        { Mode = x.RepositorySelection.Mode == ResourceSelectionMode.All ? BrowserRepositorySelectionMode.All : BrowserRepositorySelectionMode.Only, Count = x.RepositorySelection.Count }, CreatedByActorId = x.CreatedByActorId,
        Capabilities = x.Capabilities, CreatedAt = x.CreatedAt, ExpiresAt = x.ExpiresAt, LastUsedAt = x.LastUsedAt, Revision = Revision(x.Revision),
        ClientName = x.ClientName, Networks = x.Networks, Status = x.Status switch
        {
            ClientConnectionStatus.Active => BrowserClientConnectionStatus.Active, ClientConnectionStatus.Revoked => BrowserClientConnectionStatus.Revoked,
            ClientConnectionStatus.Expired => BrowserClientConnectionStatus.Expired, _ => throw new InvalidOperationException("Unsupported connection status.")
        }
    };
    internal static ClientConnectionScope Scope(BrowserClientConnectionScope scope) => scope switch
    {
        BrowserClientConnectionScope.Own => ClientConnectionScope.Own, BrowserClientConnectionScope.Tenant => ClientConnectionScope.Tenant,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "A supported connection scope is required.")
    };
    internal static ServiceAccountTenantRole Role(BrowserServiceAccountRole role) => role switch
    {
        BrowserServiceAccountRole.RepositoryAdministrator => ServiceAccountTenantRole.RepositoryAdministrator,
        BrowserServiceAccountRole.RepositoryReader => ServiceAccountTenantRole.RepositoryReader,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported service-account role.")
    };
    internal static BrowserServiceAccountRole Role(ServiceAccountTenantRole role) => role switch
    {
        ServiceAccountTenantRole.RepositoryAdministrator => BrowserServiceAccountRole.RepositoryAdministrator,
        ServiceAccountTenantRole.RepositoryReader => BrowserServiceAccountRole.RepositoryReader,
        _ => throw new InvalidOperationException("Unsupported service-account role.")
    };
    internal static ServiceAccountState State(BrowserServiceAccountState state) => state switch
    {
        BrowserServiceAccountState.Active => ServiceAccountState.Active, BrowserServiceAccountState.Disabled => ServiceAccountState.Disabled,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported service-account state.")
    };
    internal static BrowserServiceAccountState State(ServiceAccountState state) => state switch
    {
        ServiceAccountState.Active => BrowserServiceAccountState.Active, ServiceAccountState.Disabled => BrowserServiceAccountState.Disabled,
        _ => throw new InvalidOperationException("Unsupported service-account state.")
    };
    internal static BrowserServiceAccount ServiceAccount(ServiceAccountSummary account) => new()
    {
        ActorId = account.ActorId, Name = account.Name, Description = account.Description,
        State = State(account.State),
        TenantRoles = account.TenantRoles.Select(Role).ToArray(), RepositoryReaderIds = account.RepositoryReaderIds.Select(Revision).ToArray(),
        KeyCount = account.KeyCount, CreatedByActorId = account.CreatedByActorId, CreatedAt = account.CreatedAt, Revision = Revision(account.Revision)
    };
    internal static ResourceKindSelection Selection(BrowserRepositorySelection selection)
    {
        if (selection is null || !Enum.IsDefined(selection.Mode) || selection.RepositoryIds is null
            || selection.RepositoryIds.Count > ResourceKindSelection.MaximumResources
            || (selection.Mode == BrowserRepositorySelectionMode.All && selection.RepositoryIds.Count != 0))
            throw new OperationFailure(FailureCode.InvalidArgument, "A valid All or Only repository selection is required.");
        return new() { Mode = selection.Mode == BrowserRepositorySelectionMode.All ? ResourceSelectionMode.All : ResourceSelectionMode.Only,
            Ids = selection.RepositoryIds.Select(Revision).ToArray() };
    }
    internal static BrowserApiKeyCreated ApiKey(ApiKeyCreated key) => new()
    { ClientConnectionId = key.ClientConnectionId, ClientId = key.ClientId, KeyId = key.KeyId, TenantId = key.TenantId, ActorId = key.ActorId,
        ApiBaseUri = key.ApiBaseUri, Label = key.Label, Capabilities = key.Capabilities, ExpiresAt = key.ExpiresAt, Revision = Revision(key.Revision),
        Networks = key.Networks };
    internal static ClientConnectionType Kind(BrowserClientConnectionKind kind) => kind switch
    { BrowserClientConnectionKind.Interactive => ClientConnectionType.Interactive, BrowserClientConnectionKind.ApiKey => ClientConnectionType.ApiKey,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported connection kind.") };
    internal static BrowserClientConnectionKind Kind(ClientConnectionType kind) => kind switch
    { ClientConnectionType.Interactive => BrowserClientConnectionKind.Interactive, ClientConnectionType.ApiKey => BrowserClientConnectionKind.ApiKey,
        _ => throw new InvalidOperationException("Unsupported connection kind.") };
}
