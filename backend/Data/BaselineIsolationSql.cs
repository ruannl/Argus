using System.Text;

namespace argus.Server.Data;

/// <summary>
/// Installs the frozen first isolation contract after the baseline creates its
/// dependencies. No data is converted and no policy or function is replaced.
/// </summary>
internal static class BaselineIsolationSql
{
    internal static string Build()
    {
        StringBuilder sql = new();
        sql.AppendLine("""
            CREATE FUNCTION argus_current_customer_id() RETURNS uuid
                LANGUAGE plpgsql VOLATILE PARALLEL UNSAFE SECURITY INVOKER
                SET search_path FROM CURRENT AS $fn$
            """);
        sql.AppendLine(CustomerIsolationSql.AuthorityFunctionBody);
        sql.AppendLine("$fn$;");
        sql.AppendLine("""
            CREATE FUNCTION argus_cleanup_import_reviews() RETURNS jsonb
                LANGUAGE plpgsql VOLATILE PARALLEL UNSAFE SECURITY DEFINER
                SET search_path FROM CURRENT AS $fn$
            """);
        sql.AppendLine(CustomerIsolationSql.ImportCleanupBody);
        sql.AppendLine("$fn$;");
        sql.AppendLine("""
            CREATE FUNCTION argus_cleanup_transaction_operations() RETURNS jsonb
                LANGUAGE plpgsql VOLATILE PARALLEL UNSAFE SECURITY DEFINER
                SET search_path FROM CURRENT AS $fn$
            """);
        sql.AppendLine(CustomerIsolationSql.TransactionCleanupBody);
        sql.AppendLine("$fn$;");

        const string runtime = DatabaseIsolationContract.RuntimeRole;
        const string owner = DatabaseIsolationContract.OwnerRole;
        foreach (string signature in new[]
        {
            $"{DatabaseIsolationContract.MerchantKeyFunction}(text)",
            $"{DatabaseIsolationContract.AuthorityFunction}()",
            $"{DatabaseIsolationContract.ImportCleanupFunction}()",
            $"{DatabaseIsolationContract.TransactionCleanupFunction}()",
        })
        {
            sql.AppendLine($"REVOKE ALL ON FUNCTION {signature} FROM PUBLIC;");
            sql.AppendLine($"GRANT EXECUTE ON FUNCTION {signature} TO {owner}, {runtime};");
        }

        foreach (string table in DatabaseIsolationContract.InitialProtectedTables)
        {
            sql.AppendLine($"""
                ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
                ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
                CREATE POLICY {DatabaseIsolationContract.RuntimePolicy} ON {table}
                    AS PERMISSIVE FOR ALL TO {runtime}
                    USING (customer_id = (SELECT {DatabaseIsolationContract.AuthorityFunction}()))
                    WITH CHECK (COALESCE(customer_id = (SELECT {DatabaseIsolationContract.AuthorityFunction}()), false));
                CREATE POLICY {DatabaseIsolationContract.OwnerPolicy} ON {table}
                    AS PERMISSIVE FOR ALL TO {owner} USING (true) WITH CHECK (true);
                """);
        }

        foreach (IGrouping<(string Table, string Privilege, bool Columns), (string Table, string? Column, string Privilege)> grant in
                 DatabaseIsolationContract.RuntimeGrants(initial: true).GroupBy(item => (item.Table, item.Privilege, item.Column is not null)))
        {
            string columns = grant.Key.Columns ? $" ({string.Join(", ", grant.Select(item => item.Column))})" : "";
            sql.AppendLine($"""GRANT {grant.Key.Privilege}{columns} ON TABLE "{grant.Key.Table}" TO {runtime};""");
        }

        return sql.ToString();
    }
}
