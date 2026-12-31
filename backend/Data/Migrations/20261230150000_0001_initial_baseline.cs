using Microsoft.EntityFrameworkCore.Migrations;

namespace argus.Server.Data.Migrations;

public partial class InitialBaseline : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            SELECT pg_catalog.set_config('search_path', pg_catalog.format('%I, pg_catalog, pg_temp', pg_catalog.current_schema()), true);
            """);
        migrationBuilder.Sql(SchemaValidator.FilteredMerchantKeyFunctionDefinition);
        migrationBuilder.Sql(InitialBaselineTables.CreateSql);
        migrationBuilder.Sql(BaselineIsolationSql.Build());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("the Argus database baseline has no destructive downgrade");
}
