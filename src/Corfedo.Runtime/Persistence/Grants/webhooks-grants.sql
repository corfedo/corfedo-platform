-- Provider ingress verifies requests, records them due for processing and acknowledges. It reads hosting, the change
-- feed and app verification state, and holds no credential that acts in a provider: bot and app-level tokens, OAuth client
-- secrets and every other secret envelope stay unreadable.
GRANT USAGE ON SCHEMA system, identity, channels, secrets, serving TO {runtime_role};
GRANT SELECT ON system.installation, system."__EFMigrationsHistory" TO {runtime_role};
-- The startup check reads the releases allowed to start, which migrate records.
GRANT SELECT ON system.schema_release TO {runtime_role};
-- The change-feed listener reads committed change rows and search node qualification on every tick.
GRANT SELECT ON system.change_feed, serving.engine_nodes, serving.node_manifests, serving.engine_incarnations TO {runtime_role};
GRANT SELECT ON identity.tenants, identity.tenant_slugs TO {runtime_role};
GRANT SELECT ON channels.integration_apps, channels.slack_apps, channels.teams_apps, secrets.verification_envelopes TO {runtime_role};
-- A signed URL verification records the check of the app's signing secret; the upsert compares the stored outcome.
GRANT SELECT, INSERT, UPDATE ON channels.integration_app_checks TO {runtime_role};
-- Recording inserts the request with its body and due time, deduplicates on the conflict target, which PostgreSQL reads with SELECT on
-- those columns, and resolves the installation of the request's workspace. Its due signal is a notification in the same transaction and
-- needs no grant.
GRANT INSERT ON channels.integration_inbound_records TO {runtime_role};
GRANT SELECT ("AppId", "Kind", "DeduplicationKey") ON channels.integration_inbound_records TO {runtime_role};
GRANT SELECT ("InstallationId", "TenantId", "AppId", "ExternalWorkspaceId", "State") ON channels.integration_installations TO {runtime_role};
-- A forwarded Teams consent link leads to admin consent for its pending binding, and its callback records the consenting tenant on it
-- under a row lock, which needs UPDATE on a column of the locked table.
GRANT SELECT ("PendingId", "TenantId", "AppId", "ExpiresAt", "UsedAt") ON channels.integration_pending_installs TO {runtime_role};
GRANT SELECT ON channels.teams_pending_bindings TO {runtime_role};
GRANT UPDATE ("Consent", "ConsentTenantId", "ConsentAt") ON channels.teams_pending_bindings TO {runtime_role};
