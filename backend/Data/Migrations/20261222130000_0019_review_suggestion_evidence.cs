using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0019_review_suggestion_evidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<JsonDocument>(
                name: "suggested_category_evidence",
                table: "import_review_rows",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<JsonDocument>(
                name: "suggested_tag_evidence",
                table: "import_review_rows",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'{}'::jsonb");

            migrationBuilder.Sql($"""
                GRANT UPDATE (suggested_tag_evidence, suggested_category_evidence)
                    ON TABLE import_review_rows TO {DatabaseIsolationContract.RuntimeRole};
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("review suggestion evidence migrations do not support destructive reversal");
    }
}
