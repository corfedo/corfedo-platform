GRANT USAGE ON SCHEMA system, identity, secrets, audit TO {runtime_role};
GRANT SELECT ON system.installation, system."__EFMigrationsHistory", identity.tenants, identity.tenant_slugs, identity.memberships TO {runtime_role};
-- The startup check reads the releases allowed to start, which migrate records.
GRANT SELECT ON system.schema_release TO {runtime_role};
-- Sign-in loads connection trust and the workspace's allowed set; the Gateway writes them.
GRANT SELECT ON identity.sign_in_connections, identity.sign_in_connection_revisions, identity.tenant_sign_in_connections TO {runtime_role};
-- Sign-in records the groups-claim values the connection's claims groups list; the Gateway writes the groups.
GRANT SELECT ON identity.groups, identity.group_claim_values TO {runtime_role};
-- Browser admission, sign-in completion and the issuer's token endpoint check the workspace's network allowlist; the Gateway writes it.
GRANT SELECT ON identity.tenant_network_policies TO {runtime_role};
GRANT SELECT, INSERT, UPDATE ON identity.actors, identity.external_identities, identity.sessions TO {runtime_role};
-- Sign-in keeps the stored directory name of the user's memberships current.
GRANT UPDATE ("DisplayName") ON identity.memberships TO {runtime_role};
-- Effective access and the stored directory name of managed members depend on the workspace's SCIM directories; the scim role writes them.
GRANT SELECT ON identity.scim_directories, identity.scim_directory_users TO {runtime_role};
GRANT SELECT ON secrets.installation_envelopes, secrets.sign_in_envelopes TO {runtime_role};
GRANT SELECT, INSERT ON system.data_protection_keys, audit.events, audit.event_references TO {runtime_role};
GRANT SELECT, INSERT, UPDATE, DELETE ON system.browser_tickets TO {runtime_role};
-- Web keeps setup sessions and consumes recovery capabilities, which only the deployment credential issues.
GRANT SELECT, INSERT, UPDATE ON system.setup_sessions TO {runtime_role};
GRANT SELECT, UPDATE ("ConsumedAt") ON system.recovery_capabilities TO {runtime_role};
-- Identity mutations announce session/actor changes in their own transaction. Browser admission follows the change feed,
-- whose listener also reads search node qualification on every tick.
GRANT SELECT, INSERT ON system.change_feed TO {runtime_role};
GRANT USAGE ON SCHEMA serving TO {runtime_role};
GRANT SELECT ON serving.engine_nodes, serving.node_manifests, serving.engine_incarnations TO {runtime_role};
