-- Validation-only API and MCP processes read credential, connection and current-authority state. They cannot issue,
-- revoke, write policy or read browser tickets, data-protection keys or secrets.
GRANT USAGE ON SCHEMA oauth, identity, system, serving TO {runtime_role};
-- Framework token/authorization lookups include their application navigation.
GRANT SELECT ON oauth.applications, oauth.tokens, oauth.authorizations, oauth.client_connections, oauth.client_connection_repositories, oauth.tenant_client_policies,
    oauth.tenant_client_policy_groups TO {runtime_role};
GRANT SELECT ON identity.actors, identity.tenants, identity.tenant_slugs, identity.memberships, identity.tenant_access, identity.tenant_sign_in_connections, identity.sign_in_connections,
    identity.tenant_network_policies, identity.group_members TO {runtime_role};
GRANT SELECT ON system.installation, system."__EFMigrationsHistory" TO {runtime_role};
-- The startup check reads the releases allowed to start, which migrate records.
GRANT SELECT ON system.schema_release TO {runtime_role};
-- The change-feed listener reads committed change rows and search node qualification on every tick.
GRANT SELECT ON system.change_feed, serving.engine_nodes, serving.node_manifests, serving.engine_incarnations TO {runtime_role};
