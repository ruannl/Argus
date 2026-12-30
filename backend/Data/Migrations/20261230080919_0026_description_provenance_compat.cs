using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0026_description_provenance_compat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql($"""
                ALTER TABLE transactions
                    ADD COLUMN IF NOT EXISTS description_provenance TEXT NOT NULL DEFAULT 'unknown';
                GRANT UPDATE (description_provenance)
                    ON TABLE transactions TO {DatabaseIsolationContract.RuntimeRole};
                """);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("description provenance compatibility migration does not support destructive reversal");
    }
}
