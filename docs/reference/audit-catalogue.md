# Audit catalogue

The list of audited actions, kept up to date by hand. Each implemented action is an entry of the `AuditActions` registry in
`Corfedo.Runtime.Audit`; the **Implemented** tables list the same actions with the same scope, subject kind, kind and detail record.
Audit covers changes and commits in the transaction of the change; reads produce read events, not audit; private actions of an actor on
their own data are not audited.

**Scope:** Tenant entries carry the tenant and are visible to that tenant's administrators; Installation entries have no tenant and are
visible to installation operators only. **Subject** is the changed object's kind; every entry also references its subject with role
`Subject`. **Kind** is Change for a settings change (an administrator changed workspace or installation configuration) and Activity
for everything else (sign-ins, sessions, credentials issued to clients, discovery, indexing, serving, runs, content views, automatic
safeguards); the audit read filters by it and the Settings overview's Recent changes shows changes only. **Detail** is the action's detail record, stored as camelCase JSON with snake-case enum values; changes are `{ from, to }`
pairs, removals carry counts. **References** are the other objects the change affects, by role. Every entry carries its source and
provenance; the source column below names the source when it is not the operation's invocation. Secrets, content, descriptions and query
text are never recorded; people are not labelled.

## Implemented

### Setup and recovery

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `installation.workspace_created` | Tenant | Tenant | Change | — | Setup creates the first workspace; the label is the slug |
| `installation.setup_completed` | Tenant | Actor | Change | — | Setup confirms the tested identity as the first administrator |
| `recovery.issued` | Tenant | RecoveryCapability | Activity | — | `Operator` source `recovery issue` creates a recovery capability |
| `membership.recovery_appointed` | Tenant | Actor | Change | `RecoveryAppointedDetail` `{ appointment }`: `created`, `restored` or `reactivated` | Recovery appoints the verified identity as an administrator |
| `recovery.ended` | Tenant | RecoverySession | Activity | — | A recovery session ends without an appointment |

### Sign-in and identities

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `identity.created` | Installation | Actor | Activity | — | First authentication (`SignIn` source), or setup and recovery verification, creates a user actor and its identity |
| `identity.linked` | Installation | Actor | Activity | — | A signed-in actor links another sign-in identity (`SignIn` source) |
| `session.created` | Tenant | Session | Activity | — | `Owner`, `Connection` (sign-in connection). `SignIn` source without credential. A session is created for anyone who authenticates through an allowed connection; it does not mean the person was admitted |
| `session.revoked` | Tenant | Session | Activity | `SessionRevokedDetail` `{ cause }`: `signed_out`, `member_removed`, `membership_suspended`, `directory_deactivated` or `directory_not_provisioned` | `Owner`. Sign-out has the `SignIn` source with the session as credential; member removal, suspension, directory deactivation and turning on a directory's Required state have their change's source |

### Members, groups and repository access

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `membership.admitted` | Tenant | Actor | Activity | `MembershipAdmittedDetail` `{ admission }`: `created` or `restored` | `Connection` (sign-in connection the session used) |
| `membership.changed` | Tenant | Actor | Change | `MembershipChangedDetail` `{ role?, state? }`, each `{ from, to }` | Suspension also revokes the member's API keys, interactive client connections and sessions in the workspace, each with its own `oauth.connection.revoked` or `session.revoked` row. Allow to rejoin records the state change `suspended` → `active` of a removed member |
| `membership.removed` | Tenant | Actor | Change | `MembershipRemovedDetail` `{ groups, tenantRoles, repositoryGrants, apiKeys, interactiveConnections, sessions }` | Each revoked connection and session also has its own row in the same change set |
| `group.created` | Tenant | Group | Change | — | |
| `group.changed` | Tenant | Group | Change | `GroupChangedDetail` `{ name?, descriptionChanged, tenantRolesAdded, tenantRolesRemoved, source?, claimValuesChanged, membersCleared, membersAdded, membersRemoved }` | A change of name, description, tenant roles, membership source or, from a directory, members; `source` is `{ from, to }` of `manual`, `sign_in_claims` and `directory`, `membersCleared` counts the members a source change to claims removed, `membersAdded` and `membersRemoved` the members one directory request changed (an administrator's member changes are `group.member.*` entries). The description text and claim values are not recorded. A source change, and creating a claims group, references the `Connection` it sets or leaves; a change to or from a directory, and every directory request, references the `Directory` |
| `group.deleted` | Tenant | Group | Change | `GroupDeletedDetail` `{ members, tenantRoles, repositoryBindings }` | A SCIM `DELETE` references the `Directory` |
| `group.member.added` | Tenant | Group | Change | — | `Member`; one row per added member. Sign-in reconciliation of a claims group also references the `Connection` |
| `group.member.removed` | Tenant | Group | Change | — | `Member`; one row per removed member. Sign-in reconciliation of a claims group also references the `Connection` |
| `grant.repository.added` | Tenant | Repository | Change | `RepositoryGrantDetail` `{ role }` | `Holder` (actor or group) |
| `grant.repository.removed` | Tenant | Repository | Change | `RepositoryGrantDetail` `{ role }` | `Holder` (actor or group) |
| `tenant.base_repository_role.changed` | Tenant | Tenant | Change | `AuditChange<string>` `{ from, to }` | |

### Workspace settings

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `tenant.slug.changed` | Tenant | Tenant | Change | `AuditChange<string>` `{ from, to }` | The label is the new slug |
| `tenant.settings.search_diagnostics.changed` | Tenant | Tenant | Change | `AuditChange<string>` `{ from, to }` | Written by `TenantSettingsWriter`; each setting has its own action |
| `tenant.settings.network_addresses.changed` | Tenant | Tenant | Change | `AuditChange<string>` `{ from, to }`: `hidden` or `shown` | Whether audit readers see network addresses |
| `tenant.settings.credential_masking.changed` | Tenant | Tenant | Change | `AuditChange<string>` `{ from, to }`: `on` or `off` | Whether builds mask credentials found in code (the stored workspace choice) |
| `audit.viewed` | Tenant | Tenant | Activity | `AuditViewedDetail` `{ categories, kind?, since?, until? }` | `Member` (the filtered person). Each read of the audit log without a cursor: opening the log, changing its filters and refreshing it; later pages and the Settings overview's recent changes (`access.audit.recent_changes`) are not recorded, and their signed cursors start from a recorded read |

### Workspace sign-in connections

Administrators, setup, recovery and the `Operator` source `connections apply` (managed connections; the detail names the managed key)
change sign-in connections. The client secret is never recorded.

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `tenant.sign_in.allowed_changed` | Tenant | Tenant | Change | `AllowedSignInChangedDetail` `{ allowed, preferred?, managed }` | The allowed connections or the preferred connection change |
| `sign_in.connection.created` | Tenant | SignInConnection | Change | `SignInConnectionCreatedDetail` `{ template, managedKey? }` | |
| `sign_in.connection.changed` | Tenant | SignInConnection | Change | `SignInConnectionChangedDetail` `{ change, candidate?, revision?, managedKey? }`; `change` is `configured`, `candidate_discarded` or `renamed` | |
| `sign_in.connection.secret_rotated` | Tenant | SignInConnection | Change | `SignInConnectionManagedDetail` `{ managedKey? }` | |
| `sign_in.connection.tested` | Tenant | SignInConnection | Activity | `SignInConnectionRevisionDetail` `{ revision }` | The tested candidate revision |
| `sign_in.connection.activated` | Tenant | SignInConnection | Change | `SignInConnectionRevisionDetail` `{ revision?, identityMigration, reenabled }` | A promoted candidate, or a re-enabled connection |
| `sign_in.connection.disabled` | Tenant | SignInConnection | Change | `SignInConnectionManagedDetail` `{ managedKey? }` | |
| `sign_in.connection.removed` | Tenant | SignInConnection | Change | `SignInConnectionRemovedDetail` `{ state }`: the state before removal, `draft`, `tested`, `enabled` or `disabled` | Its configuration and secret are deleted; repeating a removal records nothing |

### SCIM provisioning directories

Administrators and recovery change directories. A credential's token is never recorded. Changes a SCIM request makes have the `Directory`
source: the system actor, the presented directory credential as the credential and a `Directory` reference.

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `scim.directory.created` | Tenant | ScimDirectory | Change | `ScimDirectoryCreatedDetail` `{ preset }` | `Connection` (the linked sign-in connection) |
| `scim.directory.proven` | Tenant | ScimDirectory | Activity | `ScimDirectoryProvenDetail` `{ identityRevision }` | `Member` (the tester); a test sign-in matched a provisioned directory user, or the activation of a connection's new client ID whose test sign-in reached the tester's directory user |
| `scim.directory.state_changed` | Tenant | ScimDirectory | Change | `AuditChange<string>` `{ from, to }`: `draft`, `syncing` or `required` | |
| `scim.directory.detached` | Tenant | ScimDirectory | Change | `ScimDirectoryDetachedDetail` `{ managed, suspended, restored, removed, groups, credentials }`: the counts of members passed to administrators, suspended, let in again and kept removed, groups made manual and credentials revoked | Each suspended member is a `membership.changed` and each group a `group.changed` entry with the `Directory` reference; members let in again advance their access revisions without an entry. An administrator or a recovery session detaches |
| `scim.credential.created` | Tenant | ScimDirectory | Change | `ScimCredentialDetail` `{ credential, previousExpiresAt? }` | A rotation gives the earlier credentials the expiry |
| `scim.credential.revoked` | Tenant | ScimDirectory | Change | `ScimCredentialDetail` `{ credential }` | |
| `scim.user.provisioned` | Tenant | Actor | Change | `ScimUserProvisionedDetail` `{ membership, identityCreated, active }`: membership `created`, `restored` or `adopted` | `Directory`; a request or the application of staged users (`Worker` source `access.scim-directory-application`) applied a directory user. A SCIM `DELETE` of an applied user is `membership.removed` with the `Directory` source and reference |
| `scim.user.changed` | Tenant | Actor | Change | `ScimUserChangedDetail` `{ active?, attributes }`: `active` when it changed and the changed profile attribute names | `Directory`; deactivation revokes the member's credentials with cause `directory_deactivated`. A request that changes nothing records nothing |
| `scim.handover.created` | Tenant | Group | Change | `ScimHandoverDetail` `{ match }`: `object_id` or `name` | `Directory`; an administrator offered the group to the directory, whose first write to it takes it over (a `group.changed` entry with the directory source) |
| `scim.handover.deleted` | Tenant | Group | Change | none | `Directory`; an administrator withdrew the offer |

### Client access, API keys and service accounts

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `oauth.service_account.created` | Tenant | Actor | Change | `ServiceAccountCreatedDetail` `{ tenantRoles }` | A service-account actor, membership, profile and grants are created; each repository reader grant has its own `grant.repository.added` row with the account as `Holder` in the same change set |
| `oauth.service_account.changed` | Tenant | Actor | Change | `ServiceAccountChangedDetail` `{ name?, descriptionChanged, state?, tenantRolesAdded, tenantRolesRemoved }` | Never the description itself; each repository reader grant added or removed has its own `grant.repository.*` row; suspension revokes its API keys, each with its own row |
| `oauth.client_policy.changed` | Tenant | Tenant | Change | `ClientPolicyChangedDetail` `{ api?, mcp?, mcpClients?, catalogueClientsAdded, catalogueClientsRemoved, customClientsAdded, customClientsRemoved }` | API and MCP access or the MCP client selection change; catalogue clients are named, custom client ID URLs are counted |
| `tenant.network_policy.changed` | Tenant | Tenant | Change | `AuditChange<IReadOnlyList<string>>` `{ from, to }`: the canonical networks, null without a list | The workspace network allowlist is set, changed or removed, from the Web or by the `network-policy clear` operator command. Refused requests are not audited; they are logged and counted |
| `oauth.api_key_policy.changed` | Tenant | Tenant | Change | `ApiKeyPolicyChangedDetail` `{ personalApiKeys?, personalMaxLifetimeDays?, serviceMaxLifetimeDays? }` | The personal-key setting or lifetime limits change; a null lifetime is the installation's limit |
| `oauth.member_api_key_policy.changed` | Tenant | Actor | Change | `AuditChange<string>` `{ from, to }` | A user member's personal-key override changes |
| `oauth.api_key.created` | Tenant | ClientConnection | Change | `ApiKeyCreatedDetail` `{ scopes, repositories, selectedRepositories?, expiresAt?, networks? }`: `repositories` is `all` or `selected`; selected repositories are counted, not listed | `Owner`; the label is the key's label |
| `oauth.api_key.keys_changed` | Tenant | ClientConnection | Change | — | `Owner`; public signing keys are replaced |
| `oauth.api_key.networks_changed` | Tenant | ClientConnection | Change | `AuditChange<IReadOnlyList<string>>` `{ from, to }`: the canonical networks, null without a list | `Owner`; the key's own allowed networks change |
| `oauth.connection.authorized` | Tenant | ClientConnection | Activity | `ConnectionAuthorizedDetail` `{ resource, scopes, repositories, selectedRepositories?, expiresAt, authenticationExpiresAt, inactivityExpiresAt, existingConsent, redirect? }`: `repositories` is `all` or `selected`; selected repositories are counted, not listed; `existingConsent` means a matching consent existed, and the user still chose Allow; `redirect` is the scheme and host receiving the response | `Client` (the app, keyed by client ID), `Connection` (sign-in connection the session used). `OAuth` source: the user's decision, with the browser session as credential, creates the connection. The label is the app's name: the catalogue's, else its registered display name, else the client ID |
| `oauth.connection.revoked` | Tenant | ClientConnection | Activity | `ConnectionRevokedDetail` `{ cause }`: `requested`, `member_removed`, `membership_suspended`, `directory_deactivated`, `directory_not_provisioned`, `service_account_suspended`, `maintenance` or `client_id_mismatch` | `Owner`; an interactive connection also `Client`, labelled with the app's name, and an API key keeps its own label. Its owner, an administrator, an operator (`Operator` source), maintenance (`Worker` source `oauth-maintenance`) or the issuer as the system actor (`OAuth` source) when the client's metadata document names another client ID |
| `oauth.connection.replay_revoked` | Tenant | ClientConnection | Activity | `ConnectionRevokedDetail` `{ cause }`: `replay` | `Owner`, `Client`. `OAuth` source: the system actor, with the connection presenting the replayed token as credential |
| `oauth.client.resolved` | Installation | Client | Activity | `ClientDocumentDetail` `{ hash }` | `OAuth` source, system actor: a Client ID Metadata Document is materialized for a new client; the signed-in browser session is the credential |
| `oauth.client.document_changed` | Installation | Client | Activity | `ClientDocumentDetail` `{ hash }` | `OAuth` source, system actor: a refetched document with a different hash replaces the stored one |
| `oauth.client.not_allowed` | Installation | Client | Activity | `ClientNotAllowedDetail` `{ workspace, resource }` | `OAuth` source, system actor: the workspace client policy refuses a signed-in browser's new authorization |

### Sources and repositories

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `forge.connection.created` | Tenant | ForgeConnection | Change | `ForgeConnectionCreatedDetail` `{ provider, origin, credentialKind }` | |
| `forge.connection.changed` | Tenant | ForgeConnection | Change | `ForgeConnectionChangedDetail` `{ name?, enabled?, credentialReplaced }` | Never the credential |
| `forge.connection.tested` | Tenant | ForgeConnection | Activity | — | An explicit test; checks made by other operations are not audited |
| `forge.connection.deleted` | Tenant | ForgeConnection | Change | — | |
| `forge.sync.changed` | Tenant | ForgeConnection | Change | `ForgeSyncChangedDetail` `{ changeCheckMinutes?, discoveryMinutes? }` | Check and discovery schedule; a null interval is manual only |
| `forge.sync.requested` | Tenant | ForgeConnection | Activity | — | Manual discovery or change check; the Worker runs it |
| `discovery.rule.created` | Tenant | DiscoveryRule | Change | `DiscoveryRuleCreatedDetail` `{ owner?, enabled, includeArchived, indexAutomatically, includePatterns, excludePatterns, listSize? }` | Patterns and listed repositories are counted, not recorded |
| `discovery.rule.changed` | Tenant | DiscoveryRule | Change | `DiscoveryRuleChangedDetail` `{ name?, owner?, enabled?, includeArchived?, indexAutomatically?, includeChanged, excludeChanged, listSize? }` | Never pattern text or repository names; a list rule's size is `{ from, to }` |
| `discovery.rule.deleted` | Tenant | DiscoveryRule | Change | — | |
| `discovery.run.started` | Tenant | DiscoveryRun | Activity | — | `Worker` source `forge-sync` for scheduled runs |
| `discovery.page.accepted` | Tenant | DiscoveryRun | Activity | `DiscoveryPageDetail` `{ page }` | `Worker` source `forge-sync` |
| `repository.configuration.changed` | Tenant | Repository | Change | `RepositoryConfigurationChangedDetail` `{ refSelector?, settings }`: the changed settings by snake-case name | The repository's indexing configuration changes; never pattern text. A ref selector near its 1,024-character limit with many escaped characters can exceed the detail limit and fail the save |
| `repository.indexing.enabled` | Tenant | Repository | Change | — | Indexing of the repository is turned on |
| `repository.indexing.disabled` | Tenant | Repository | Change | — | Indexing of the repository is turned off |
| `catalog.repository.deleted` | Tenant | Repository | Change | `RepositoryDeletedDetail` `{ savedContexts }` | Deletion is requested; the repository leaves the counted saved contexts at once, and its other data is cleaned up afterwards |
| `saved_context.created` | Tenant | SavedContext | Change | — | Workspace contexts only; the label is the context name |
| `saved_context.changed` | Tenant | SavedContext | Change | `SavedContextChangedDetail` `{ name?, descriptionChanged, repositoriesAdded, repositoriesRemoved }` | Workspace contexts only; the description text and repository names are not recorded |
| `saved_context.deleted` | Tenant | SavedContext | Change | — | Workspace contexts only |

### Indexing and serving lifecycle

Automated transitions are the system actor's, with the `Engine` source and a `Node` reference when an engine node's request made them, or
the `Worker` source named by the job kind. The build's requester is a `Requester` reference.

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `indexing.build.requested` | Tenant | Build | Activity | — | `Repository`; `Requester`: the member, the rule of an automatic first build or the connection of a change check (`Worker` source `forge-sync`) |
| `indexing.build.accepted` | Tenant | Build | Activity | `BuildAttemptDetail` `{ attempt, commit }` | `Repository`, `Requester`; `Worker` source `completion-recovery` |
| `indexing.attempt.reserved` | Tenant | Build | Activity | `BuildAttemptDetail` `{ attempt, commit }` | `Repository`, `Requester`, `Node`; `Engine` source |
| `indexing.attempt.claimed` | Tenant | Build | Activity | `BuildAttemptDetail` `{ attempt, commit }` | `Repository`, `Requester`, `Node`; `Engine` source |
| `indexing.attempt.expired` | Tenant | Build | Activity | `BuildAttemptDetail` `{ attempt, commit }` | `Repository`, `Requester`; `Worker` source `build-lease-recovery` |
| `indexing.attempt.failed` | Tenant | Build | Activity | `BuildFailureDetail` `{ attempt, commit, failureKind }`: the engine's failure kind (`fetch`, `extraction`, `storage`, `cancelled`, `resource_limit`, `internal`) | `Repository`, `Requester`; `Worker` source `completion-recovery` |
| `indexing.reservation.released` | Tenant | Build | Activity | `BuildAttemptDetail` `{ attempt, commit }` | `Repository`, `Requester`, `Node`; `Engine` source |
| `indexing.completion.received` | Tenant | Build | Activity | `BuildAttemptDetail` `{ attempt, commit }` | `Repository`, `Requester`, `Node`; `Engine` source |
| `indexing.completion.rejected` | Tenant | Build | Activity | `BuildFailureDetail` `{ attempt, commit, errorCode }`: the validation error code | `Repository`, `Requester`; `Worker` source `completion-recovery` |
| `indexing.completion.revoked` | Tenant | Build | Activity | `CompletionRevokedDetail` `{ attempt, commit?, cause }`; cause `superseded`, `repository_deleted`, `tenant_inactive` | `Repository`; `Requester` and `Worker` source `completion-recovery`; or the invocation whose change (a new build request, a repository deletion) revoked a received completion |
| `indexing.storage.limits.changed` | Installation | ArtifactStorage | Change | `StorageLimitsChangedDetail` `{ volume?, budgetBytes?, headroomBytes?, maximumOutstanding?, maximumOutstandingPerTenant? }`: the first configuration changes from null | `Operator` source `artifact-storage configure` |
| `serving.build.published` | Tenant | Build | Activity | `BuildPublishedDetail` `{ commit, previousBuild? }`: the build it replaced, if one was serving | `Repository`, `Requester`; `Worker` source `fleet-reconciliation` |
| `serving.discovery.prepared` | Tenant | DiscoverySnapshot | Activity | — | `Worker` source `fleet-reconciliation` |
| `serving.discovery.published` | Tenant | DiscoverySnapshot | Activity | — | `Worker` source `fleet-reconciliation` |

### Fleet

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `serving.policy.configured` | Installation | Installation | Change | `RevisionDetail` `{ revision }` | `Operator` source `serving-policy configure` |
| `engine.node.admit` | Installation | Node | Activity | — | `Engine` source: the node ID's first registration creates the node |
| `engine.node.revoke` | Installation | Node | Change | `EngineNodeRevokedDetail` `{ revokedBefore }` | `Operator` source `engine-node revoke`; certificates issued before `revokedBefore` are refused |
| `engine.node.drain` | Installation | Node | Change | — | `Operator` source `engine-node drain`; a search node's state becomes `Draining`. Draining a draining node records nothing |
| `engine.node.resume` | Installation | Node | Change | — | `Operator` source `engine-node resume`; a search node's state becomes `Active`. Resuming an active node records nothing |

### Security findings

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `security.finding.dismissed` | Tenant | Finding | Activity | `FindingDismissedDetail` `{ reason }` | `Repository`; the comment is not recorded |
| `security.finding.reopened` | Tenant | Finding | Activity | `FindingReopenedDetail` `{ reason }`: the cleared dismissal reason | `Repository`; the comment is not recorded |
| `security.finding.merged` | Tenant | Finding | Activity | `FindingMergedDetail` `{ into, dismissal? }` | `Repository`; `Worker` source `intelligence.vulnerability-projection`: the subject finding was absorbed when advisory groups merged |
| `security.finding.split` | Tenant | Finding | Activity | `FindingSplitDetail` `{ from }` | `Repository`; `Worker` source `intelligence.vulnerability-projection`: the subject finding starts from a split group |

### AI

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `ai.provider.created` | Tenant | AiProvider | Change | — | Never the API key |
| `ai.provider.changed` | Tenant | AiProvider | Change | `AiProviderChangedDetail` `{ name?, settingsChanged, credentialReplaced }` | Never the API key; settings are the endpoint, region, project or deployment |
| `ai.provider.disabled` | Tenant | AiProvider | Change | `AiProviderChangedDetail` `{ name?, settingsChanged, credentialReplaced }` | The other fields changed in the same save |
| `ai.provider.enabled` | Tenant | AiProvider | Change | `AiProviderChangedDetail` `{ name?, settingsChanged, credentialReplaced }` | A disabled provider is turned on; the other fields changed in the same save |
| `ai.provider.prices.changed` | Tenant | AiProvider | Change | `AiProviderModelsChangedDetail` `{ modelsAdded, modelsRemoved, modelsChanged }` | The price schedule is replaced; models are counted, prices are not recorded |
| `ai.provider.model_limits.changed` | Tenant | AiProvider | Change | `AiProviderModelsChangedDetail` `{ modelsAdded, modelsRemoved, modelsChanged }` | The model limits are replaced; models are counted |
| `ai.provider.deleted` | Tenant | AiProvider | Change | — | The key, model limits and prices are removed |
| `ai.profile.created` | Tenant | AiProfile | Change | `ProfileVersionDetail` `{ version }` | |
| `ai.profile.version.published` | Tenant | AiProfile | Change | `ProfileVersionDetail` `{ version }` | |
| `ai.profile.availability.changed` | Tenant | AiProfile | Change | `ProfileAvailabilityDetail` `{ allMembers, groups }` | |
| `ai.profile.deleted` | Tenant | AiProfile | Change | — | |
| `ai.profile.default.changed` | Tenant | Tenant | Change | `AiDefaultProfileChangedDetail` `{ previousProfile? }`: the previous default's ID | A `Profile` reference names the new default; none when it is removed |
| `ai.limits.changed` | Tenant | Tenant | Change | `AiLimitsChangedDetail` `{ tenantMonthlyLimit?, actorMonthlyLimit?, actorOverride? }`, each `{ from, to }` | Only changed limits; an actor override has a `Member` reference |
| `ai.instructions.changed` | Tenant | Tenant | Change | `AiInstructionsChangedDetail` `{ change }`: `set`, `changed`, `cleared` or `unchanged` | The text is not recorded |
| `ai.traces.levels.changed` | Tenant | Tenant | Change | `AuditChange<string>` `{ from, to }` | Both rows of the Agent traces setting, for example `own_runs: structure, content, costs; every_run: none` |
| `ai.client_agent.changed` | Tenant | Tenant | Change | `AiClientAgentChangedDetail` `{ channel, enabled }` | One per changed channel (`api`, `mcp`); a `Profile` reference names the channel's profile |
| `ai.run.started` | Tenant | Run | Activity | `RunStartedDetail` `{ profileVersion }` | `Profile`; the message text is not recorded |
| `ai.run.cancel_requested` | Tenant | Run | Activity | `RunCancelRequestedDetail` `{ runningInstances }` | |
| `agent_trace.content_viewed` | Tenant | Run | Activity | `AgentTraceContentViewedDetail` `{ levels, node? }` | `Owner` (the run's actor). Content or System prompt of another actor's run read through the Every run path; at most once per viewer, run and level per hour |
| `conversation.deleted` | Tenant | Conversation | Activity | `ConversationDeletedDetail` `{ cancelledRun? }` | The title is not recorded |

### Integrations

| Action | Scope | Subject | Kind | Detail | References and recording |
| --- | --- | --- | --- | --- | --- |
| `integration.changed` | Tenant | IntegrationInstallation | Change | `IntegrationChangedDetail` `{ fields }`: `profile`, `selection`, `channels`, `channel_mode`, and for Teams `personal_chat_threads` | The label is the external workspace name |
| `integration.suspended` | Tenant | IntegrationInstallation | Change | — | Cancellation of the installation's runs follows, each with its own `ai.run.cancel_requested` row (`Worker` source `ai.integration-run-cancellation`) |
| `integration.resumed` | Tenant | IntegrationInstallation | Change | — | |
| `integration.uninstalled` | Tenant | IntegrationInstallation | Change | `IntegrationUninstalledDetail` `{ links }` | The bot token, links, pending link requests and conversation bindings are removed; run cancellation as for suspension. Slack's `app_uninstalled` uninstalls with `Worker` source `integrations.slack-lifecycle` |
| `integration.account.linked` | Tenant | IntegrationInstallation | Activity | `IntegrationAccountLinkedDetail` `{ externalUserId }` | `Member` (the linked actor, the caller) |
| `integration.account.unlinked` | Tenant | IntegrationInstallation | Activity | `IntegrationAccountUnlinkedDetail` `{ externalUserId, cause }`: `requested`, `member_removed`, `token_revoked` | `Member` (the linked actor). Removal of the membership unlinks with `Worker` source `integrations.member-link-removal`, Slack's `tokens_revoked` for the user with `integrations.slack-lifecycle`; uninstall removes links without a row per link |
| `integration.installed` | Tenant | IntegrationInstallation | Change | — | `Owner` (the app). Through the install flow; the label is the external workspace name |
| `integration.reauthorization_required` | Tenant | IntegrationInstallation | Activity | — | Slack rejected the bot token or `tokens_revoked` named the bot user (`Worker` source `integrations.slack-lifecycle`); run cancellation as for suspension |
| `integration.reinstalled` | Tenant | IntegrationInstallation | Change | — | `Owner` (the app). The install flow completed again for the workspace's installation: a new bot token, and `Reauthorization required` returns to `Active` |
| `integration.app.created` | Tenant | IntegrationApp | Change | — | A draft tenant Slack app; the label is the app name |
| `integration.app.credentials_changed` | Tenant | IntegrationApp | Change | `IntegrationChangedDetail` `{ fields }`: `app_id`, `client_id`, `client_secret`, `signing_secret`, `app_token` | Names the changed credentials, never their values |
| `integration.app.disabled` | Tenant | IntegrationApp | Change | — | Cancellation of the runs of the app's installations follows, as for suspension |
| `integration.app.enabled` | Tenant | IntegrationApp | Change | — | |
| `integration.app.ready` | Tenant | IntegrationApp | Activity | — | A Socket Mode app's app-level token opened a connection of its Slack app (`Worker` source `integrations.slack-socket-mode`) |
| `integration.app.removed` | Tenant | IntegrationApp | Change | — | A tenant app that no installation used; its credentials are deleted with it |

The audit view groups actions by the registry's category (Access, Sign-in, Identity, Sources, Processing, AI, Security, Fleet,
Integrations) and hides Processing (shown as Indexing) unless it is selected.

## Planned

| Action | Scope |
| --- | --- |
| `ai.run.limit_reached` | Tenant |
| `conversation.shared`, `conversation.share.revoked` | Tenant |
| `integration.trigger.changed` | Tenant |
| `integration.service_account.grant.changed` | Tenant |
| `privacy.settings.changed` | Tenant |
| `api.credential.issued`, `api.credential.revoked` | Tenant, when product-issued credentials exist |

## Not audited

- Search history operations and the keep-history preference.
- Theme, send key and other personal preferences.
- Reads of any kind (search, file reads, Discover, downloads); they are read events.
- Delivery retries and other internal progress that changes no product state visible to administrators.
