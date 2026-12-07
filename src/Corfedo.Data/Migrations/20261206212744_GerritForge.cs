using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Corfedo.Data.Migrations
{
    /// <inheritdoc />
    public partial class GerritForge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "repository_identity",
                schema: "catalog",
                table: "repositories");

            migrationBuilder.DropCheckConstraint(
                name: "forge_connection_state",
                schema: "catalog",
                table: "forge_connections");

            migrationBuilder.AddCheckConstraint(
                name: "repository_identity",
                schema: "catalog",
                table: "repositories",
                sql: "\"RepositoryId\" > 0 AND \"Provider\" BETWEEN 0 AND 7 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND octet_length(\"ExternalRepositoryId\") BETWEEN 1 AND 256");

            migrationBuilder.AddCheckConstraint(
                name: "forge_connection_state",
                schema: "catalog",
                table: "forge_connections",
                sql: "\"Provider\" BETWEEN 0 AND 7 AND \"Revision\" > 0 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND \"CredentialKind\" BETWEEN 0 AND 6");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "repository_identity",
                schema: "catalog",
                table: "repositories");

            migrationBuilder.DropCheckConstraint(
                name: "forge_connection_state",
                schema: "catalog",
                table: "forge_connections");

            migrationBuilder.AddCheckConstraint(
                name: "repository_identity",
                schema: "catalog",
                table: "repositories",
                sql: "\"RepositoryId\" > 0 AND \"Provider\" BETWEEN 0 AND 6 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND octet_length(\"ExternalRepositoryId\") BETWEEN 1 AND 256");

            migrationBuilder.AddCheckConstraint(
                name: "forge_connection_state",
                schema: "catalog",
                table: "forge_connections",
                sql: "\"Provider\" BETWEEN 0 AND 6 AND \"Revision\" > 0 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND \"CredentialKind\" BETWEEN 0 AND 5");
        }
    }
}
