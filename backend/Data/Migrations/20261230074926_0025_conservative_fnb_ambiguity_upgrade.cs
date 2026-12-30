using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0025_conservative_fnb_ambiguity_upgrade : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                ALTER TABLE transactions
                    ADD COLUMN IF NOT EXISTS description_provenance TEXT NOT NULL DEFAULT 'unknown';
                GRANT UPDATE (description_provenance)
                    ON TABLE transactions TO {DatabaseIsolationContract.RuntimeRole};
                """);
            migrationBuilder.Sql(FnbAmbiguityUpgradeSql.UpgradeSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("conservative FNB ambiguity upgrade does not support destructive reversal");
    }
}
