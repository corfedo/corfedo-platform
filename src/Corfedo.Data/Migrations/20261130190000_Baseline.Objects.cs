namespace Corfedo.Data.Migrations
{
    public partial class Baseline
    {
        // Objects the model cannot express: expression and sort-order indexes, the group source key that claim values reference, the
        // exclusion that keeps an app's installations in one provider workspace with one tenant, and the single completion capacity
        // row that artifact-storage configure updates.
        private const string DatabaseObjects = """
        CREATE INDEX "IX_repositories_directory_name" ON catalog.repositories USING btree ("TenantId", "ForgeOrigin" COLLATE "C", lower(("CurrentName")::text) COLLATE "C", "RepositoryId") WHERE ("Lifecycle" = 0);
        CREATE UNIQUE INDEX "IX_saved_contexts_personal_name" ON catalog.saved_contexts USING btree ("TenantId", "ActorId", lower(("Name")::text) COLLATE "C") WHERE ("ActorId" IS NOT NULL);
        CREATE UNIQUE INDEX "IX_saved_contexts_workspace_name" ON catalog.saved_contexts USING btree ("TenantId", lower(("Name")::text) COLLATE "C") WHERE ("ActorId" IS NULL);
        CREATE INDEX "IX_memberships_name_search" ON identity.memberships USING btree ("TenantId", lower(("DisplayName")::text) COLLATE "C", "ActorId");
        CREATE UNIQUE INDEX "IX_service_accounts_TenantId_Name" ON identity.service_accounts USING btree ("TenantId", lower(("Name")::text));
        CREATE INDEX "IX_advisory_group_members_token_search" ON intelligence.advisory_group_members USING btree (upper(("Token")::text) COLLATE "C");
        CREATE INDEX "IX_dependency_packages_name_search" ON intelligence.dependency_packages USING btree ("TenantId", lower(("CanonicalName")::text) COLLATE "C", "Ecosystem", "BuildId");
        CREATE INDEX "IX_dependency_requirements_name_search" ON intelligence.dependency_requirements USING btree ("TenantId", lower(("CanonicalName")::text) COLLATE "C", "Ecosystem", "BuildId") WHERE ("FromPackageOrdinal" IS NULL);
        CREATE INDEX "IX_dependency_workspace_packages_name_search" ON intelligence.dependency_workspace_packages USING btree ("TenantId", lower(("CanonicalName")::text));
        CREATE INDEX "IX_repository_publications_directory_committed" ON serving.repository_publications USING btree ("TenantId", "ServingCommittedAt" DESC NULLS LAST, "RepositoryId" DESC);
        CREATE INDEX "IX_repository_publications_directory_published" ON serving.repository_publications USING btree ("TenantId", "PublishedAt" DESC NULLS LAST, "RepositoryId" DESC);
        ALTER TABLE identity.groups ADD CONSTRAINT "AK_groups_TenantId_GroupId_SourceKind" UNIQUE ("TenantId", "GroupId", "SourceKind");
        ALTER TABLE identity.group_claim_values ADD CONSTRAINT "FK_group_claim_values_groups_source" FOREIGN KEY ("TenantId", "GroupId", "SourceKind") REFERENCES identity.groups ("TenantId", "GroupId", "SourceKind");
        ALTER TABLE channels.integration_installations ADD CONSTRAINT "EX_integration_installations_workspace_tenant"
            EXCLUDE USING gist ("AppId" WITH =, "ExternalWorkspaceId" WITH =, "TenantId" WITH <>);
        INSERT INTO indexing.completion_capacity
          ("Id", "MaximumOutstanding", "MaximumOutstandingPerTenant", "BudgetBytes", "Volume", "HeadroomBytes", "Outstanding", "ChargeBytes", "UnattributedBytes")
        VALUES (1, 32, 8, 0, 0, 0, 0, 0, 0);
        """;

        private const string DropDatabaseObjects = """
        ALTER TABLE channels.integration_installations DROP CONSTRAINT "EX_integration_installations_workspace_tenant";
        ALTER TABLE identity.group_claim_values DROP CONSTRAINT "FK_group_claim_values_groups_source";
        ALTER TABLE identity.groups DROP CONSTRAINT "AK_groups_TenantId_GroupId_SourceKind";
        DROP INDEX catalog."IX_repositories_directory_name", catalog."IX_saved_contexts_personal_name", catalog."IX_saved_contexts_workspace_name",
            identity."IX_memberships_name_search", identity."IX_service_accounts_TenantId_Name", intelligence."IX_advisory_group_members_token_search",
            intelligence."IX_dependency_packages_name_search", intelligence."IX_dependency_requirements_name_search",
            intelligence."IX_dependency_workspace_packages_name_search", serving."IX_repository_publications_directory_committed",
            serving."IX_repository_publications_directory_published";
        """;
    }
}
