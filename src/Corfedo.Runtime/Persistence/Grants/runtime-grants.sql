GRANT USAGE ON SCHEMA system, identity, catalog, indexing, serving, intelligence, weaknesses, audit, ai, channels TO {runtime_role};
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA system, identity, catalog, indexing, serving, intelligence, weaknesses, audit, ai, channels TO {runtime_role};
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA system, identity, catalog, indexing, serving, intelligence, weaknesses, audit, ai, channels TO {runtime_role};
REVOKE INSERT, UPDATE, DELETE ON system."__EFMigrationsHistory" FROM {runtime_role};
-- migrate records the release that migrated the schema and the releases allowed to start; every process reads it at startup.
REVOKE INSERT, UPDATE, DELETE ON system.schema_release FROM {runtime_role};
REVOKE ALL ON system.data_protection_keys, system.browser_tickets FROM {runtime_role};
-- Recovery capabilities are issued with the deployment credential only; the Gateway reads them.
REVOKE INSERT, UPDATE, DELETE ON system.recovery_capabilities FROM {runtime_role};
-- artifact-storage configure claims the shared storage identity with the deployment credential; Control and the Worker read it.
REVOKE INSERT, UPDATE, DELETE ON system.shared_storage FROM {runtime_role};
GRANT USAGE ON SCHEMA secrets TO {runtime_role};
GRANT SELECT, INSERT, UPDATE, DELETE ON secrets.tenant_envelopes TO {runtime_role};
-- Workspace sign-in administration writes connection client secrets, which the authentication role reads.
GRANT SELECT, INSERT, UPDATE, DELETE ON secrets.sign_in_envelopes TO {runtime_role};
-- Slack app administration writes signing secrets, which the webhooks role reads.
GRANT SELECT, INSERT, UPDATE, DELETE ON secrets.verification_envelopes TO {runtime_role};
-- Gateway credential management creates API-key applications, grants and connections, rotates public keys and revokes tokens.
GRANT USAGE ON SCHEMA oauth TO {runtime_role};
GRANT SELECT ON ALL TABLES IN SCHEMA oauth TO {runtime_role};
GRANT INSERT, UPDATE ON oauth.applications, oauth.authorizations, oauth.client_connections, oauth.tenant_client_policies TO {runtime_role};
GRANT UPDATE ON oauth.tokens TO {runtime_role};
GRANT INSERT ON oauth.client_connection_repositories TO {runtime_role};
-- Client policy administration replaces the groups of each channel.
GRANT INSERT, DELETE ON oauth.tenant_client_policy_groups TO {runtime_role};
-- Member removal deletes the member's consents in the workspace.
GRANT DELETE ON oauth.client_consents TO {runtime_role};

-- Repository deletion clears immutable connection selections inside its product transaction.
GRANT DELETE ON oauth.client_connection_repositories TO {runtime_role};
