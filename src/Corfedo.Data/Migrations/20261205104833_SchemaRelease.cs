using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Corfedo.Data.Migrations
{
    /// <inheritdoc />
    public partial class SchemaRelease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "schema_release",
                schema: "system",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Release = table.Column<string>(type: "text", nullable: false),
                    Starts = table.Column<string[]>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_schema_release", x => x.Id);
                    table.CheckConstraint("schema_release_row", "\"Id\" = 1 AND octet_length(\"Release\") BETWEEN 1 AND 64 AND cardinality(\"Starts\") <= 32 AND array_position(\"Starts\", NULL) IS NULL\nAND octet_length(array_to_string(\"Starts\", ',')) <= 2048");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "schema_release",
                schema: "system");
        }
    }
}
