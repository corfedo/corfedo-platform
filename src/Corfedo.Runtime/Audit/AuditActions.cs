using System.Reflection;
using Kind = Corfedo.Data.Entities.Audit.AuditObjectKind;

namespace Corfedo.Runtime.Audit;

/// <summary>
/// Every audited action with its scope, subject kind, category and detail record. The audit writer accepts only these definitions; the audit
/// catalogue lists the same actions.
/// </summary>
public static class AuditActions
{
    // Installation setup and recovery.
    public static readonly AuditAction WorkspaceCreated = new("installation.workspace_created", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction SetupCompleted = new("installation.setup_completed", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction RecoveryIssued = new("recovery.issued", AuditScope.Tenant, Kind.RecoveryCapability, AuditCategory.Access, AuditActionKind.Activity);
    public static readonly AuditAction<RecoveryAppointedDetail> RecoveryAppointed = new("membership.recovery_appointed", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction RecoveryEnded = new("recovery.ended", AuditScope.Tenant, Kind.RecoverySession, AuditCategory.Access, AuditActionKind.Activity);

    // Sign-in and identities.
    public static readonly AuditAction IdentityCreated = new("identity.created", AuditScope.Installation, Kind.Actor, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction IdentityLinked = new("identity.linked", AuditScope.Installation, Kind.Actor, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction SessionCreated = new("session.created", AuditScope.Tenant, Kind.Session, AuditCategory.SignIn, AuditActionKind.Activity);
    public static readonly AuditAction<SessionRevokedDetail> SessionRevoked = new("session.revoked", AuditScope.Tenant, Kind.Session, AuditCategory.SignIn, AuditActionKind.Activity);

    // Members, groups and repository access.
    public static readonly AuditAction<MembershipAdmittedDetail> MembershipAdmitted = new("membership.admitted", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Activity);
    public static readonly AuditAction<MembershipChangedDetail> MembershipChanged = new("membership.changed", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<MembershipRemovedDetail> MembershipRemoved = new("membership.removed", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction GroupCreated = new("group.created", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<GroupChangedDetail> GroupChanged = new("group.changed", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<GroupDeletedDetail> GroupDeleted = new("group.deleted", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction GroupMemberAdded = new("group.member.added", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction GroupMemberRemoved = new("group.member.removed", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<RepositoryGrantDetail> RepositoryGrantAdded = new("grant.repository.added", AuditScope.Tenant, Kind.Repository, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<RepositoryGrantDetail> RepositoryGrantRemoved = new("grant.repository.removed", AuditScope.Tenant, Kind.Repository, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> BaseRepositoryRoleChanged = new("tenant.base_repository_role.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);

    // Workspace settings.
    public static readonly AuditAction<AuditChange<string>> TenantSlugChanged = new("tenant.slug.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> SearchDiagnosticsChanged = new("tenant.settings.search_diagnostics.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> NetworkAddressesChanged = new("tenant.settings.network_addresses.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> CredentialMaskingChanged = new("tenant.settings.credential_masking.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<IReadOnlyList<string>?>> NetworkPolicyChanged = new("tenant.network_policy.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditViewedDetail> AuditViewed = new("audit.viewed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Access, AuditActionKind.Activity);

    // Workspace sign-in connections.
    public static readonly AuditAction<AllowedSignInChangedDetail> AllowedSignInChanged = new("tenant.sign_in.allowed_changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.SignIn, AuditActionKind.Change);
    public static readonly AuditAction<SignInConnectionCreatedDetail> SignInConnectionCreated = new("sign_in.connection.created", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Change);
    public static readonly AuditAction<SignInConnectionChangedDetail> SignInConnectionChanged = new("sign_in.connection.changed", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Change);
    public static readonly AuditAction<SignInConnectionManagedDetail> SignInConnectionSecretRotated = new("sign_in.connection.secret_rotated", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Change);
    public static readonly AuditAction<SignInConnectionRevisionDetail> SignInConnectionTested = new("sign_in.connection.tested", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Activity);
    public static readonly AuditAction<SignInConnectionRevisionDetail> SignInConnectionActivated = new("sign_in.connection.activated", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Change);
    public static readonly AuditAction<SignInConnectionManagedDetail> SignInConnectionDisabled = new("sign_in.connection.disabled", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Change);
    public static readonly AuditAction<SignInConnectionRemovedDetail> SignInConnectionRemoved = new("sign_in.connection.removed", AuditScope.Tenant, Kind.SignInConnection, AuditCategory.SignIn, AuditActionKind.Change);

    // SCIM provisioning directories.
    public static readonly AuditAction<ScimDirectoryCreatedDetail> ScimDirectoryCreated = new("scim.directory.created", AuditScope.Tenant, Kind.ScimDirectory, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<ScimDirectoryProvenDetail> ScimDirectoryProven = new("scim.directory.proven", AuditScope.Tenant, Kind.ScimDirectory, AuditCategory.Access, AuditActionKind.Activity);
    public static readonly AuditAction<ScimDirectoryDetachedDetail> ScimDirectoryDetached = new("scim.directory.detached", AuditScope.Tenant, Kind.ScimDirectory, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> ScimDirectoryStateChanged = new("scim.directory.state_changed", AuditScope.Tenant, Kind.ScimDirectory, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<ScimCredentialDetail> ScimCredentialCreated = new("scim.credential.created", AuditScope.Tenant, Kind.ScimDirectory, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<ScimCredentialDetail> ScimCredentialRevoked = new("scim.credential.revoked", AuditScope.Tenant, Kind.ScimDirectory, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<ScimUserProvisionedDetail> ScimUserProvisioned = new("scim.user.provisioned", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<ScimUserChangedDetail> ScimUserChanged = new("scim.user.changed", AuditScope.Tenant, Kind.Actor, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction<ScimHandoverDetail> ScimHandoverCreated = new("scim.handover.created", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);
    public static readonly AuditAction ScimHandoverDeleted = new("scim.handover.deleted", AuditScope.Tenant, Kind.Group, AuditCategory.Access, AuditActionKind.Change);

    // Client access, API keys and service accounts.
    public static readonly AuditAction<ServiceAccountCreatedDetail> ServiceAccountCreated = new("oauth.service_account.created", AuditScope.Tenant, Kind.Actor, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<ServiceAccountChangedDetail> ServiceAccountChanged = new("oauth.service_account.changed", AuditScope.Tenant, Kind.Actor, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<ClientPolicyChangedDetail> ClientPolicyChanged = new("oauth.client_policy.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<ApiKeyPolicyChangedDetail> ApiKeyPolicyChanged = new("oauth.api_key_policy.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> MemberApiKeyPolicyChanged = new("oauth.member_api_key_policy.changed", AuditScope.Tenant, Kind.Actor, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<ApiKeyCreatedDetail> ApiKeyCreated = new("oauth.api_key.created", AuditScope.Tenant, Kind.ClientConnection, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction ApiKeyKeysChanged = new("oauth.api_key.keys_changed", AuditScope.Tenant, Kind.ClientConnection, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<IReadOnlyList<string>?>> ApiKeyNetworksChanged = new("oauth.api_key.networks_changed", AuditScope.Tenant, Kind.ClientConnection, AuditCategory.Identity, AuditActionKind.Change);
    public static readonly AuditAction<ConnectionAuthorizedDetail> ConnectionAuthorized = new("oauth.connection.authorized", AuditScope.Tenant, Kind.ClientConnection, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction<ConnectionRevokedDetail> ConnectionRevoked = new("oauth.connection.revoked", AuditScope.Tenant, Kind.ClientConnection, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction<ConnectionRevokedDetail> ConnectionReplayRevoked = new("oauth.connection.replay_revoked", AuditScope.Tenant, Kind.ClientConnection, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction<ClientDocumentDetail> ClientResolved = new("oauth.client.resolved", AuditScope.Installation, Kind.Client, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction<ClientDocumentDetail> ClientDocumentChanged = new("oauth.client.document_changed", AuditScope.Installation, Kind.Client, AuditCategory.Identity, AuditActionKind.Activity);
    public static readonly AuditAction<ClientNotAllowedDetail> ClientNotAllowed = new("oauth.client.not_allowed", AuditScope.Installation, Kind.Client, AuditCategory.Identity, AuditActionKind.Activity);

    // Sources and repositories.
    public static readonly AuditAction<ForgeConnectionCreatedDetail> ForgeConnectionCreated = new("forge.connection.created", AuditScope.Tenant, Kind.ForgeConnection, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction<ForgeConnectionChangedDetail> ForgeConnectionChanged = new("forge.connection.changed", AuditScope.Tenant, Kind.ForgeConnection, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction ForgeConnectionTested = new("forge.connection.tested", AuditScope.Tenant, Kind.ForgeConnection, AuditCategory.Sources, AuditActionKind.Activity);
    public static readonly AuditAction ForgeConnectionDeleted = new("forge.connection.deleted", AuditScope.Tenant, Kind.ForgeConnection, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction<ForgeSyncChangedDetail> ForgeSyncChanged = new("forge.sync.changed", AuditScope.Tenant, Kind.ForgeConnection, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction ForgeSyncRequested = new("forge.sync.requested", AuditScope.Tenant, Kind.ForgeConnection, AuditCategory.Sources, AuditActionKind.Activity);
    public static readonly AuditAction<DiscoveryRuleCreatedDetail> DiscoveryRuleCreated = new("discovery.rule.created", AuditScope.Tenant, Kind.DiscoveryRule, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction<DiscoveryRuleChangedDetail> DiscoveryRuleChanged = new("discovery.rule.changed", AuditScope.Tenant, Kind.DiscoveryRule, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction DiscoveryRuleDeleted = new("discovery.rule.deleted", AuditScope.Tenant, Kind.DiscoveryRule, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction DiscoveryRunStarted = new("discovery.run.started", AuditScope.Tenant, Kind.DiscoveryRun, AuditCategory.Sources, AuditActionKind.Activity);
    public static readonly AuditAction<DiscoveryPageDetail> DiscoveryPageAccepted = new("discovery.page.accepted", AuditScope.Tenant, Kind.DiscoveryRun, AuditCategory.Sources, AuditActionKind.Activity);
    public static readonly AuditAction<RepositoryConfigurationChangedDetail> RepositoryConfigurationChanged = new("repository.configuration.changed", AuditScope.Tenant, Kind.Repository, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction RepositoryIndexingEnabled = new("repository.indexing.enabled", AuditScope.Tenant, Kind.Repository, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction RepositoryIndexingDisabled = new("repository.indexing.disabled", AuditScope.Tenant, Kind.Repository, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction<RepositoryDeletedDetail> RepositoryDeleted = new("catalog.repository.deleted", AuditScope.Tenant, Kind.Repository, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction SavedContextCreated = new("saved_context.created", AuditScope.Tenant, Kind.SavedContext, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction<SavedContextChangedDetail> SavedContextChanged = new("saved_context.changed", AuditScope.Tenant, Kind.SavedContext, AuditCategory.Sources, AuditActionKind.Change);
    public static readonly AuditAction SavedContextDeleted = new("saved_context.deleted", AuditScope.Tenant, Kind.SavedContext, AuditCategory.Sources, AuditActionKind.Change);

    // Indexing and serving lifecycle.
    public static readonly AuditAction BuildRequested = new("indexing.build.requested", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildAttemptDetail> BuildAccepted = new("indexing.build.accepted", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildAttemptDetail> AttemptReserved = new("indexing.attempt.reserved", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildAttemptDetail> AttemptClaimed = new("indexing.attempt.claimed", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildAttemptDetail> AttemptExpired = new("indexing.attempt.expired", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildFailureDetail> AttemptFailed = new("indexing.attempt.failed", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildAttemptDetail> ReservationReleased = new("indexing.reservation.released", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildAttemptDetail> CompletionReceived = new("indexing.completion.received", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<BuildFailureDetail> CompletionRejected = new("indexing.completion.rejected", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<CompletionRevokedDetail> CompletionRevoked = new("indexing.completion.revoked", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction<StorageLimitsChangedDetail> StorageLimitsChanged = new("indexing.storage.limits.changed", AuditScope.Installation, Kind.ArtifactStorage, AuditCategory.Processing, AuditActionKind.Change);
    public static readonly AuditAction<BuildPublishedDetail> BuildPublished = new("serving.build.published", AuditScope.Tenant, Kind.Build, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction DiscoveryPrepared = new("serving.discovery.prepared", AuditScope.Tenant, Kind.DiscoverySnapshot, AuditCategory.Processing, AuditActionKind.Activity);
    public static readonly AuditAction DiscoveryPublished = new("serving.discovery.published", AuditScope.Tenant, Kind.DiscoverySnapshot, AuditCategory.Processing, AuditActionKind.Activity);

    // Fleet.
    public static readonly AuditAction<RevisionDetail> ServingPolicyConfigured = new("serving.policy.configured", AuditScope.Installation, Kind.Installation, AuditCategory.Fleet, AuditActionKind.Change);
    public static readonly AuditAction EngineNodeAdmitted = new("engine.node.admit", AuditScope.Installation, Kind.Node, AuditCategory.Fleet, AuditActionKind.Activity);
    public static readonly AuditAction<EngineNodeRevokedDetail> EngineNodeRevoked = new("engine.node.revoke", AuditScope.Installation, Kind.Node, AuditCategory.Fleet, AuditActionKind.Change);
    public static readonly AuditAction EngineNodeDrained = new("engine.node.drain", AuditScope.Installation, Kind.Node, AuditCategory.Fleet, AuditActionKind.Change);
    public static readonly AuditAction EngineNodeResumed = new("engine.node.resume", AuditScope.Installation, Kind.Node, AuditCategory.Fleet, AuditActionKind.Change);

    // Security findings.
    public static readonly AuditAction<FindingDismissedDetail> FindingDismissed = new("security.finding.dismissed", AuditScope.Tenant, Kind.Finding, AuditCategory.Security, AuditActionKind.Activity);
    public static readonly AuditAction<FindingReopenedDetail> FindingReopened = new("security.finding.reopened", AuditScope.Tenant, Kind.Finding, AuditCategory.Security, AuditActionKind.Activity);
    public static readonly AuditAction<FindingMergedDetail> FindingMerged = new("security.finding.merged", AuditScope.Tenant, Kind.Finding, AuditCategory.Security, AuditActionKind.Activity);
    public static readonly AuditAction<FindingSplitDetail> FindingSplit = new("security.finding.split", AuditScope.Tenant, Kind.Finding, AuditCategory.Security, AuditActionKind.Activity);

    // AI.
    public static readonly AuditAction AiProviderCreated = new("ai.provider.created", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiProviderChangedDetail> AiProviderChanged = new("ai.provider.changed", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiProviderChangedDetail> AiProviderDisabled = new("ai.provider.disabled", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiProviderChangedDetail> AiProviderEnabled = new("ai.provider.enabled", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiProviderModelsChangedDetail> AiProviderPricesChanged = new("ai.provider.prices.changed", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiProviderModelsChangedDetail> AiProviderModelLimitsChanged = new("ai.provider.model_limits.changed", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction AiProviderDeleted = new("ai.provider.deleted", AuditScope.Tenant, Kind.AiProvider, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<ProfileVersionDetail> AiProfileCreated = new("ai.profile.created", AuditScope.Tenant, Kind.AiProfile, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<ProfileVersionDetail> AiProfileVersionPublished = new("ai.profile.version.published", AuditScope.Tenant, Kind.AiProfile, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<ProfileAvailabilityDetail> AiProfileAvailabilityChanged = new("ai.profile.availability.changed", AuditScope.Tenant, Kind.AiProfile, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction AiProfileDeleted = new("ai.profile.deleted", AuditScope.Tenant, Kind.AiProfile, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiDefaultProfileChangedDetail> AiDefaultProfileChanged = new("ai.profile.default.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiLimitsChangedDetail> AiLimitsChanged = new("ai.limits.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiInstructionsChangedDetail> AiInstructionsChanged = new("ai.instructions.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AuditChange<string>> AgentTracesChanged = new("ai.traces.levels.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<AiClientAgentChangedDetail> AiClientAgentChanged = new("ai.client_agent.changed", AuditScope.Tenant, Kind.Tenant, AuditCategory.Ai, AuditActionKind.Change);
    public static readonly AuditAction<RunStartedDetail> AiRunStarted = new("ai.run.started", AuditScope.Tenant, Kind.Run, AuditCategory.Ai, AuditActionKind.Activity);
    public static readonly AuditAction<RunCancelRequestedDetail> AiRunCancelRequested = new("ai.run.cancel_requested", AuditScope.Tenant, Kind.Run, AuditCategory.Ai, AuditActionKind.Activity);
    public static readonly AuditAction<AgentTraceContentViewedDetail> AgentTraceContentViewed = new("agent_trace.content_viewed", AuditScope.Tenant, Kind.Run, AuditCategory.Ai, AuditActionKind.Activity);
    public static readonly AuditAction<ConversationDeletedDetail> ConversationDeleted = new("conversation.deleted", AuditScope.Tenant, Kind.Conversation, AuditCategory.Ai, AuditActionKind.Activity);

    // Integrations.
    public static readonly AuditAction<IntegrationChangedDetail> IntegrationChanged = new("integration.changed", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationSuspended = new("integration.suspended", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationResumed = new("integration.resumed", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction<IntegrationUninstalledDetail> IntegrationUninstalled = new("integration.uninstalled", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction<IntegrationAccountLinkedDetail> IntegrationAccountLinked = new("integration.account.linked", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Activity);
    public static readonly AuditAction IntegrationInstalled = new("integration.installed", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationReinstalled = new("integration.reinstalled", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationReauthorizationRequired = new("integration.reauthorization_required", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Activity);
    public static readonly AuditAction IntegrationAppCreated = new("integration.app.created", AuditScope.Tenant, Kind.IntegrationApp, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction<IntegrationChangedDetail> IntegrationAppCredentialsChanged = new("integration.app.credentials_changed", AuditScope.Tenant, Kind.IntegrationApp, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationAppDisabled = new("integration.app.disabled", AuditScope.Tenant, Kind.IntegrationApp, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationAppEnabled = new("integration.app.enabled", AuditScope.Tenant, Kind.IntegrationApp, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction IntegrationAppReady = new("integration.app.ready", AuditScope.Tenant, Kind.IntegrationApp, AuditCategory.Integrations, AuditActionKind.Activity);
    public static readonly AuditAction IntegrationAppRemoved = new("integration.app.removed", AuditScope.Tenant, Kind.IntegrationApp, AuditCategory.Integrations, AuditActionKind.Change);
    public static readonly AuditAction<IntegrationAccountUnlinkedDetail> IntegrationAccountUnlinked = new("integration.account.unlinked", AuditScope.Tenant, Kind.IntegrationInstallation, AuditCategory.Integrations, AuditActionKind.Activity);

    /// <summary>Every registered action.</summary>
    public static IReadOnlyList<AuditAction> All { get; } = typeof(AuditActions).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(x => typeof(AuditAction).IsAssignableFrom(x.FieldType)).Select(x => (AuditAction)x.GetValue(null)!).ToArray();

    private static readonly HashSet<AuditAction> Registered = new(All, ReferenceEqualityComparer.Instance);

    internal static bool IsRegistered(AuditAction action) => Registered.Contains(action);
}
