using argus.Server.OperationalHealth;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

/// <summary>Read-only classification before EF can consult or create its history.</summary>
internal static class BaselineTargetAdmission
{
    internal const string MissingBaseline = "database baseline is missing; initialize a verified empty database";
    internal const string InvalidHistory = "database migration history is invalid or belongs to an unsupported lineage";
    internal const string IneligibleTarget = "database is not a pristine baseline target";
    internal const string SchemaDrift = "database baseline schema or privileges do not match the contract";
    internal const string WrongRole = "database login does not satisfy the required database role";

    internal static async Task<bool> ClassifyAsync(ArgusDbContext context,
                                                   string schema,
                                                   IReadOnlyList<string> expectedIds,
                                                   DatabaseIdentity identity,
                                                   bool allowInstall,
                                                   CancellationToken cancellationToken,
                                                   bool allowUpgrade = false)
    {
        // Use a system-only search path before inspecting a database that may
        // provide arbitrary relations or routines under the application names.
        await context.Database.ExecuteSqlRawAsync("SET search_path = pg_catalog, pg_temp", cancellationToken);
        try
        {
            await IsolationSchemaValidator.ValidateRolesAsync(context, identity, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            throw new BaselineAdmissionException(WrongRole);
        }

        TargetShape target = await ReadTargetShapeAsync(context, schema, cancellationToken);
        if (target.HasRetiredLedger)
        {
            throw new BaselineAdmissionException(InvalidHistory);
        }

        List<HistoryRow> rows = [];
        bool initial = false;
        if (target.HasHistory)
        {
            bool exactShape = await context.Database.SqlQueryRaw<bool>(HistoryShapeSql, schema, DatabaseIsolationContract.OwnerRole).SingleAsync(cancellationToken);
            if (!exactShape || !await IsolationSchemaValidator.HasDefaultOwnerTablePrivilegesAsync(
                    context, schema, "__EFMigrationsHistory", cancellationToken))
            {
                throw new BaselineAdmissionException(InvalidHistory);
            }

            if (identity == DatabaseIdentity.Runtime && !target.CanReadHistory)
            {
                throw new BaselineAdmissionException(target.HasForeignObjects ? SchemaDrift : MissingBaseline);
            }

            string quotedSchema = PersistenceOptions.QuoteApplicationSchema(schema);
            string sql = $"SELECT \"MigrationId\" AS \"Id\", \"ProductVersion\" AS \"Version\" FROM {quotedSchema}.\"__EFMigrationsHistory\" ORDER BY \"MigrationId\" COLLATE \"C\"";
            rows = await context.Database.SqlQueryRaw<HistoryRow>(sql).ToListAsync(cancellationToken);
        }

        if (rows.Count != 0)
        {
            initial = rows is [{ Id: MigrationCatalog.InitialBaselineId }];
            if ((!initial && !rows.Select(row => row.Id).SequenceEqual(expectedIds, StringComparer.Ordinal)) ||
                rows.Any(row => !Version.TryParse(row.Version, out _)))
            {
                throw new BaselineAdmissionException(InvalidHistory);
            }

            if (target.HasUnsafeCatalog || target.HasUnsafeBusinessObjects ||
                !await HasExpectedBusinessRelationsAsync(context, schema, initial, cancellationToken) ||
                !await context.Database.SqlQueryRaw<bool>(HistoryGrantsSql, schema, DatabaseIsolationContract.RuntimeRole, true).SingleAsync(cancellationToken) ||
                !await HasExpectedProvisioningAsync(context, schema, cancellationToken))
            {
                throw new BaselineAdmissionException(SchemaDrift);
            }
        }
        else
        {
            bool empty = target.HasExpectedSchema && !target.HasExtraSchemas && !target.HasForeignObjects && !target.HasUnsafeCatalog;
            if (!empty || !await HasExpectedProvisioningAsync(context, schema, cancellationToken) ||
                (target.HasHistory &&
                 !await context.Database.SqlQueryRaw<bool>(HistoryGrantsSql, schema, DatabaseIsolationContract.RuntimeRole, false).SingleAsync(cancellationToken)))
            {
                throw new BaselineAdmissionException(IneligibleTarget);
            }

            if (!allowInstall)
            {
                throw new BaselineAdmissionException(MissingBaseline);
            }
        }

        await context.Database.ExecuteSqlRawAsync(
            "SELECT pg_catalog.set_config('search_path', pg_catalog.format('%I, pg_catalog, pg_temp', {0}), false)",
            [schema], cancellationToken);

        if (initial)
        {
            await SchemaValidator.ValidateBaselineCatalogAsync(context, cancellationToken, initial: true);
            if (!allowUpgrade || identity != DatabaseIdentity.Maintenance)
            {
                throw new BaselineAdmissionException("database requires explicit maintenance migrate before startup");
            }

            return false;
        }

        return rows.Count != 0;
    }

    // Called by development bootstrap as admin before any role or file changes.
    // Anything other than a completely empty catalog goes to the owner/runtime
    // validators, not to provisioning.
    internal static async Task<bool> IsUnprovisionedTargetEmptyAsync(ArgusDbContext context, string schema, CancellationToken cancellationToken)
    {
        TargetShape shape = await ReadTargetShapeAsync(context, schema, cancellationToken);

        return shape.HasExpectedSchema && !shape.HasExtraSchemas && !shape.HasHistory &&
            !shape.HasForeignObjects && !shape.HasUnsafeCatalog && !shape.HasRetiredLedger &&
            await context.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_namespace n
                    WHERE n.nspname = {0} AND pg_catalog.pg_get_userbyid(n.nspowner) IN ('pg_database_owner', current_user)
                      AND NOT EXISTS (
                          SELECT 1 FROM pg_catalog.aclexplode(n.nspacl) a
                          WHERE a.grantee <> n.nspowner AND (a.is_grantable OR
                              CASE WHEN a.grantee = 0 THEN a.privilege_type <> 'USAGE'
                                   WHEN pg_catalog.pg_get_userbyid(a.grantee) = {1} THEN a.privilege_type NOT IN ('USAGE', 'CREATE')
                                   WHEN pg_catalog.pg_get_userbyid(a.grantee) = {2} THEN a.privilege_type <> 'USAGE'
                                   ELSE true END))
                ) AS "Value"
                """, schema, DatabaseIsolationContract.OwnerRole, DatabaseIsolationContract.RuntimeRole).SingleAsync(cancellationToken);
    }

    private static Task<TargetShape> ReadTargetShapeAsync(ArgusDbContext context, string schema, CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<TargetShape>(ShapeSql, schema, OperationalHealthNames.Schema).SingleAsync(cancellationToken);

    private static async Task<bool> HasExpectedBusinessRelationsAsync(ArgusDbContext context,
                                                                    string schema,
                                                                    bool initial,
                                                                    CancellationToken cancellationToken)
    {
        List<string> tables = await context.Database.SqlQueryRaw<string>("""
            SELECT c.relname AS "Value"
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = {0} AND c.relkind = 'r'
            """, schema).ToListAsync(cancellationToken);

        return tables.ToHashSet(StringComparer.Ordinal).SetEquals(
            SchemaValidator.RelationalModel(context, initial).Tables.Select(table => table.Name).Append("__EFMigrationsHistory"));
    }

    private static Task<bool> HasExpectedProvisioningAsync(ArgusDbContext context, string schema, CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<bool>(
            ProvisioningSql, schema, DatabaseIsolationContract.OwnerRole, DatabaseIsolationContract.RuntimeRole).SingleAsync(cancellationToken);

    private const string ProvisioningSql = """
        SELECT EXISTS (
            SELECT 1 FROM pg_catalog.pg_namespace n
            WHERE n.nspname = {0}
              AND pg_catalog.pg_get_userbyid(n.nspowner) IN ('pg_database_owner', {1},
                  (SELECT pg_catalog.pg_get_userbyid(datdba) FROM pg_catalog.pg_database WHERE datname = pg_catalog.current_database()))
              AND pg_catalog.has_schema_privilege({1}, n.oid, 'USAGE')
              AND pg_catalog.has_schema_privilege({1}, n.oid, 'CREATE')
              AND pg_catalog.has_schema_privilege({2}, n.oid, 'USAGE')
              AND NOT pg_catalog.has_schema_privilege({2}, n.oid, 'CREATE')
              AND NOT pg_catalog.has_database_privilege({2}, pg_catalog.current_database(), 'CREATE')
              AND NOT EXISTS (
                  SELECT 1 FROM pg_catalog.aclexplode(n.nspacl) a
                  WHERE a.grantee <> n.nspowner
                    AND (a.is_grantable OR
                         (CASE WHEN a.grantee = 0 THEN a.privilege_type <> 'USAGE'
                               WHEN pg_catalog.pg_get_userbyid(a.grantee) = {1} THEN a.privilege_type NOT IN ('USAGE', 'CREATE')
                               WHEN pg_catalog.pg_get_userbyid(a.grantee) = {2} THEN a.privilege_type <> 'USAGE'
                               ELSE true END))
              )
              AND NOT EXISTS (
                  SELECT 1 FROM pg_catalog.pg_default_acl a
                  WHERE pg_catalog.pg_get_userbyid(a.defaclrole) = {1}
                    AND a.defaclnamespace IN (0, n.oid)
              )
        ) AS "Value"
        """;

    private const string ShapeSql = """
        WITH non_system AS (
            SELECT oid, nspname FROM pg_catalog.pg_namespace
            WHERE nspname NOT IN ('pg_catalog', 'pg_toast', 'information_schema')
        ), business_namespaces AS (
            -- Startup uses a new physical session. Other sessions' temporary
            -- objects cannot resolve on its search path or become business objects.
            SELECT oid, nspname FROM non_system
            WHERE NOT pg_catalog.pg_is_other_temp_schema(oid)
        )
        SELECT
            EXISTS (SELECT 1 FROM non_system WHERE nspname = {0}) AS "HasExpectedSchema",
            EXISTS (SELECT 1 FROM non_system WHERE nspname NOT IN ({0}, 'public')) AS "HasExtraSchemas",
            EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c JOIN non_system n ON n.oid = c.relnamespace
                WHERE n.nspname = {0} AND c.relname = '__EFMigrationsHistory'
            ) AS "HasHistory",
            EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c JOIN non_system n ON n.oid = c.relnamespace
                WHERE n.nspname = {0} AND c.relname = '__EFMigrationsHistory'
                  AND pg_catalog.has_table_privilege(c.oid, 'SELECT')
            ) AS "CanReadHistory",
            EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c JOIN business_namespaces n ON n.oid = c.relnamespace
                WHERE c.relname IN ('schema_migrations', 'data_migrations')
                  AND n.nspname <> {1}
            ) AS "HasRetiredLedger",
            (
                EXISTS (
                    SELECT 1 FROM business_namespaces n WHERE n.nspname NOT IN ({0}, {1}, 'public')
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_class c JOIN business_namespaces n ON n.oid = c.relnamespace
                    WHERE n.nspname <> {1} AND
                          (n.nspname <> {0} OR c.relkind NOT IN ('r', 'i') OR c.relispartition OR
                           c.relhasrules OR c.relpersistence <> 'p')
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_proc p JOIN business_namespaces n ON n.oid = p.pronamespace
                    WHERE n.nspname <> {1} AND (n.nspname <> {0} OR NOT (
                        (p.proname = 'argus_merchant_key' AND p.proargtypes = '25'::oidvector) OR
                        (p.proname IN ('argus_current_customer_id', 'argus_cleanup_import_reviews', 'argus_cleanup_transaction_operations') AND p.pronargs = 0)
                    ))
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_trigger t
                    JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid
                    JOIN business_namespaces n ON n.oid = c.relnamespace
                     WHERE n.nspname <> {1} AND (NOT t.tgisinternal OR t.tgenabled <> 'O')
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_inherits h JOIN pg_catalog.pg_class c ON c.oid = h.inhrelid
                    JOIN business_namespaces n ON n.oid = c.relnamespace WHERE n.nspname <> {1}
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_type t JOIN business_namespaces n ON n.oid = t.typnamespace
                    WHERE n.nspname <> {1} AND NOT (
                        n.nspname = {0} AND (t.typrelid <> 0 OR EXISTS (
                            SELECT 1 FROM pg_catalog.pg_type e WHERE e.oid = t.typelem AND e.typrelid <> 0
                        ))
                    )
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_operator o JOIN business_namespaces n ON n.oid = o.oprnamespace WHERE n.nspname <> {1}
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_collation o JOIN business_namespaces n ON n.oid = o.collnamespace WHERE n.nspname <> {1}
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_conversion o JOIN business_namespaces n ON n.oid = o.connamespace WHERE n.nspname <> {1}
                )
            ) AS "HasUnsafeBusinessObjects",
            (
                EXISTS (
                    SELECT 1 FROM pg_catalog.pg_class c JOIN non_system n ON n.oid = c.relnamespace
                     WHERE NOT (n.nspname = {0} AND (
                         (c.relname = '__EFMigrationsHistory' AND c.relkind = 'r') OR
                         (c.relname = 'PK___EFMigrationsHistory' AND c.relkind = 'i')
                     ))
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_proc p JOIN non_system n ON n.oid = p.pronamespace
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_type t JOIN non_system n ON n.oid = t.typnamespace
                    WHERE NOT (n.nspname = {0} AND t.typrelid <> 0 AND t.typname = '__EFMigrationsHistory')
                      AND NOT (n.nspname = {0} AND t.typname = '___EFMigrationsHistory' AND t.typelem <> 0)
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_extension e WHERE e.extname <> 'plpgsql'
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_operator p JOIN non_system n ON n.oid = p.oprnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_collation p JOIN non_system n ON n.oid = p.collnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_conversion p JOIN non_system n ON n.oid = p.connamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_opclass p JOIN non_system n ON n.oid = p.opcnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_opfamily p JOIN non_system n ON n.oid = p.opfnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_ts_config p JOIN non_system n ON n.oid = p.cfgnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_ts_dict p JOIN non_system n ON n.oid = p.dictnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_ts_parser p JOIN non_system n ON n.oid = p.prsnamespace
                    UNION ALL
                    SELECT 1 FROM pg_catalog.pg_ts_template p JOIN non_system n ON n.oid = p.tmplnamespace
                ) OR EXISTS (SELECT 1 FROM pg_catalog.pg_default_acl)
                  OR EXISTS (SELECT 1 FROM pg_catalog.pg_publication)
                  OR EXISTS (SELECT 1 FROM pg_catalog.pg_foreign_server)
                  OR EXISTS (SELECT 1 FROM pg_catalog.pg_foreign_data_wrapper)
                  OR EXISTS (SELECT 1 FROM pg_catalog.pg_largeobject_metadata)
            ) AS "HasForeignObjects",
            (
                EXISTS (SELECT 1 FROM pg_catalog.pg_event_trigger)
                OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE c.oid >= 16384 AND n.nspname IN ('pg_catalog', 'information_schema')
                ) OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                    WHERE p.oid >= 16384 AND n.nspname IN ('pg_catalog', 'information_schema')
                      AND NOT EXISTS (
                          SELECT 1 FROM pg_catalog.pg_depend d JOIN pg_catalog.pg_extension e ON e.oid = d.refobjid
                          WHERE d.classid = 'pg_catalog.pg_proc'::regclass AND d.objid = p.oid
                            AND d.refclassid = 'pg_catalog.pg_extension'::regclass AND d.deptype = 'e' AND e.extname = 'plpgsql'
                      )
                )
            ) AS "HasUnsafeCatalog"
        """;

    private const string HistoryShapeSql = """
        SELECT EXISTS (
            SELECT 1
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_am heap ON heap.oid = c.relam
            JOIN pg_catalog.pg_constraint k ON k.conrelid = c.oid
            JOIN pg_catalog.pg_index i ON i.indrelid = c.oid AND i.indexrelid = k.conindid
            JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
            JOIN pg_catalog.pg_am btree ON btree.oid = ic.relam
            WHERE n.nspname = {0} AND c.relname = '__EFMigrationsHistory'
              AND c.relkind = 'r' AND c.relpersistence = 'p' AND NOT c.relispartition
              AND pg_catalog.pg_get_userbyid(c.relowner) = {1}
              AND heap.amname = 'heap' AND btree.amname = 'btree'
              AND NOT c.relrowsecurity AND NOT c.relforcerowsecurity AND NOT c.relhasrules AND NOT c.relhastriggers
              AND k.conname = 'PK___EFMigrationsHistory' AND ic.relname = k.conname AND k.contype = 'p'
              AND k.convalidated AND NOT k.condeferrable AND NOT k.condeferred AND k.conkey = ARRAY[1]::smallint[]
              AND i.indisvalid AND i.indisready AND i.indislive AND i.indisunique AND i.indisprimary
              AND i.indnatts = 1 AND i.indexprs IS NULL AND i.indpred IS NULL
              AND pg_catalog.pg_get_indexdef(i.indexrelid, 1, false) = '"MigrationId"'
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_policy p WHERE p.polrelid = c.oid)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_inherits h WHERE h.inhrelid = c.oid OR h.inhparent = c.oid)
              AND (SELECT count(*) FROM pg_catalog.pg_constraint x WHERE x.conrelid = c.oid) = 1
              AND (SELECT count(*) FROM pg_catalog.pg_index x WHERE x.indrelid = c.oid) = 1
              AND (SELECT count(*) FROM pg_catalog.pg_attribute a WHERE a.attrelid = c.oid AND a.attnum > 0) = 2
              AND (SELECT count(*) FROM pg_catalog.pg_attribute a WHERE a.attrelid = c.oid
                   AND a.attnum > 0 AND NOT a.attisdropped AND a.attnotnull AND NOT a.atthasdef AND NOT a.atthasmissing
                   AND a.attgenerated = '' AND a.attidentity = '' AND a.attacl IS NULL
                   AND a.atttypid = 'pg_catalog.varchar'::regtype AND a.attcollation = 'pg_catalog."default"'::regcollation
                   AND ((a.attnum = 1 AND a.attname = 'MigrationId' AND a.atttypmod = 154) OR
                        (a.attnum = 2 AND a.attname = 'ProductVersion' AND a.atttypmod = 36))) = 2
        ) AS "Value"
        """;

    private const string HistoryGrantsSql = """
        SELECT (
            COUNT(*) FILTER (WHERE a.grantee <> c.relowner) = CASE WHEN {2} THEN 1 ELSE 0 END
            AND COUNT(*) FILTER (
                WHERE a.grantee <> c.relowner AND
                    (a.grantee = 0 OR pg_catalog.pg_get_userbyid(a.grantee) <> {1} OR
                     a.grantor <> c.relowner OR a.privilege_type <> 'SELECT' OR a.is_grantable)
            ) = 0
        ) AS "Value"
        FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN LATERAL pg_catalog.aclexplode(c.relacl) a ON true
        WHERE n.nspname = {0} AND c.relname = '__EFMigrationsHistory'
        """;

    private sealed class TargetShape
    {
        public bool HasExpectedSchema { get; set; }
        public bool HasExtraSchemas { get; set; }
        public bool HasUnsafeBusinessObjects { get; set; }
        public bool HasHistory { get; set; }
        public bool CanReadHistory { get; set; }
        public bool HasRetiredLedger { get; set; }
        public bool HasForeignObjects { get; set; }
        public bool HasUnsafeCatalog { get; set; }
    }

    private sealed class HistoryRow
    {
        public string Id { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
    }
}

internal sealed class BaselineAdmissionException(string message) : InvalidOperationException(message);
