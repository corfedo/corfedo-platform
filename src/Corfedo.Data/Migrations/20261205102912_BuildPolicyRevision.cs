using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Corfedo.Data.Migrations
{
    /// <inheritdoc />
    public partial class BuildPolicyRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "index_build_inputs",
                schema: "indexing",
                table: "builds");

            migrationBuilder.AddColumn<int>(
                name: "PolicyRevision",
                schema: "indexing",
                table: "builds",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            // Existing builds were built under build policy revision 1; new builds always set their revision.
            migrationBuilder.AlterColumn<int>(
                name: "PolicyRevision",
                schema: "indexing",
                table: "builds",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 1);

            migrationBuilder.AddCheckConstraint(
                name: "index_build_inputs",
                schema: "indexing",
                table: "builds",
                sql: "octet_length(\"SettingsHash\") = 32 AND octet_length(\"WorkspaceInputsHash\") = 32 AND octet_length(\"PolicyHash\") = 32 AND \"PolicyRevision\" > 0 AND \"ArtifactFormat\" > 0 AND \"OutputRevision\" >= 0 AND \"PinnedCommit\" ~ '^([0-9a-f]{40}|[0-9a-f]{64})$' AND (\"AcceptedManifestHash\" IS NULL OR octet_length(\"AcceptedManifestHash\") = 32) AND (\"AcceptedManifestHash\" IS NULL) = (\"CommittedAt\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "index_build_inputs",
                schema: "indexing",
                table: "builds");

            migrationBuilder.DropColumn(
                name: "PolicyRevision",
                schema: "indexing",
                table: "builds");

            migrationBuilder.AddCheckConstraint(
                name: "index_build_inputs",
                schema: "indexing",
                table: "builds",
                sql: "octet_length(\"SettingsHash\") = 32 AND octet_length(\"WorkspaceInputsHash\") = 32 AND octet_length(\"PolicyHash\") = 32 AND \"ArtifactFormat\" > 0 AND \"OutputRevision\" >= 0 AND \"PinnedCommit\" ~ '^([0-9a-f]{40}|[0-9a-f]{64})$' AND (\"AcceptedManifestHash\" IS NULL OR octet_length(\"AcceptedManifestHash\") = 32) AND (\"AcceptedManifestHash\" IS NULL) = (\"CommittedAt\" IS NULL)");
        }
    }
}
