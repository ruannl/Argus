using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0021_review_description_decision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "keep_without_description",
                table: "import_review_rows",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql($"""
                GRANT UPDATE (keep_without_description)
                    ON TABLE import_review_rows TO {DatabaseIsolationContract.RuntimeRole};
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("review description decision migrations do not support destructive reversal");
    }
}
