using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.Secrets;
using Corfedo.Data.Entities.System;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantSlug> TenantSlugs => Set<TenantSlug>();
    public DbSet<Actor> Actors => Set<Actor>();
    public DbSet<ServiceAccount> ServiceAccounts => Set<ServiceAccount>();
    public DbSet<TenantMembership> Memberships => Set<TenantMembership>();
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<GroupClaimValue> GroupClaimValues => Set<GroupClaimValue>();
    public DbSet<ScimDirectory> ScimDirectories => Set<ScimDirectory>();
    public DbSet<ScimDirectoryUser> ScimDirectoryUsers => Set<ScimDirectoryUser>();
    public DbSet<ScimDirectoryCredential> ScimDirectoryCredentials => Set<ScimDirectoryCredential>();
    public DbSet<ScimGroupHandover> ScimGroupHandovers => Set<ScimGroupHandover>();
    public DbSet<ScimRequestProblem> ScimRequestProblems => Set<ScimRequestProblem>();
    public DbSet<TenantAccessState> TenantAccessStates => Set<TenantAccessState>();
    public DbSet<TenantSettingsState> TenantSettings => Set<TenantSettingsState>();
    public DbSet<TenantNetworkPolicy> NetworkPolicies => Set<TenantNetworkPolicy>();
    public DbSet<ExternalIdentity> ExternalIdentities => Set<ExternalIdentity>();
    public DbSet<SignInConnection> SignInConnections => Set<SignInConnection>();
    public DbSet<SignInConnectionRevision> SignInConnectionRevisions => Set<SignInConnectionRevision>();
    public DbSet<TenantSignInConnection> TenantSignInConnections => Set<TenantSignInConnection>();
    public DbSet<SignInSecret> SignInSecrets => Set<SignInSecret>();
    public DbSet<VerificationSecret> VerificationSecrets => Set<VerificationSecret>();
    public DbSet<AuthenticationSession> AuthenticationSessions => Set<AuthenticationSession>();
    public DbSet<TenantActorGrant> ActorGrants => Set<TenantActorGrant>();
    public DbSet<TenantGroupGrant> GroupGrants => Set<TenantGroupGrant>();
    public DbSet<SecretEnvelope> SecretEnvelopes => Set<SecretEnvelope>();
    public DbSet<InstallationSecret> InstallationSecrets => Set<InstallationSecret>();
    public DbSet<Installation> Installations => Set<Installation>();
    public DbSet<BrowserTicket> BrowserTickets => Set<BrowserTicket>();
    public DbSet<SetupSession> SetupSessions => Set<SetupSession>();
    public DbSet<RecoveryCapability> RecoveryCapabilities => Set<RecoveryCapability>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<ChangeFeedEntry> ChangeFeed => Set<ChangeFeedEntry>();
    public DbSet<SharedStorageClaim> SharedStorageClaims => Set<SharedStorageClaim>();
    public DbSet<SchemaRelease> SchemaReleases => Set<SchemaRelease>();
}
