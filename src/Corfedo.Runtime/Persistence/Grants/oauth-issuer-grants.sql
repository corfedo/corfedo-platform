-- The issuer role is granted in addition to authentication-grants.sql. It owns OAuth lifecycle writes and reads the
-- membership, permission and tenant policy state its decisions depend on.
GRANT USAGE ON SCHEMA oauth, identity, catalog TO {runtime_role};
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA oauth TO {runtime_role};
GRANT SELECT ON identity.tenants, identity.memberships, identity.tenant_access, identity.actor_grants, identity.group_grants, identity.group_members, identity.groups, identity.repository_actor_grants, identity.repository_group_grants TO {runtime_role};
GRANT SELECT ON catalog.repositories TO {runtime_role};
-- Credential issuance locks the tenant access row in share mode and the member's row before it issues (MemberIssuanceLock), so it is
-- ordered with restrictions. PostgreSQL locks rows only with an UPDATE privilege on one of their columns; these columns hold revisions only.
GRANT UPDATE ("Revision") ON identity.tenant_access TO {runtime_role};
GRANT UPDATE ("CredentialRevision") ON identity.memberships TO {runtime_role};
