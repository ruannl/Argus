using System.Security.Cryptography;
using System.Text;
using argus.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.OperationalHealth;

internal static class OperationalHealthCatalog
{
    // PostgreSQL 16, generated from the install script in an empty disposable namespace.
    // An intentional schema change must pin its new shape and explicitly admit its predecessor.
    // Never learn the expected shape from the installation being checked.
    private const string Checkpoint = "5601bd866bf5e1a06a6cf14db447bd20dd0c901a58b409c28ca8be8d9cbf1920";
    private const string PhaseOne = "d224c3e8ac2f800a69058c9fae1f101db119a1fb55ed8f9b2e2364f301837789";
    private const string VersionOne = "9398ca2dd0500e81f1cf1d10e7122aed3e481250faf44f1d2e896664bfdbd341";
    private const string LegacyVersionOne = "fe4547d643111e4861c8ee6de0fb0785cb636eb6da4634308b651655c0f16fc5";

    public static async Task<bool> InspectAsync(ArgusDbContext context,
                                                string schema,
                                                CancellationToken cancellationToken,
                                                bool preflight = false)
    {
        bool safe = await context.Database.SqlQueryRaw<bool>(Privileges, schema, DatabaseIsolationContract.RuntimeRole, DatabaseIsolationContract.OwnerRole, DatabaseIsolationContract.MigratorRole).SingleAsync(cancellationToken);
        if (!safe)
        {
            throw new InvalidOperationException("unsafe telemetry namespace, ownership or privileges");
        }

        string catalog = await context.Database.SqlQueryRaw<string>(Shape, schema).SingleAsync(cancellationToken);
        if (preflight && catalog.Length == 0)
        {
            return false;
        }

        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(catalog)));
        if (digest != VersionOne && !(preflight && digest is Checkpoint or PhaseOne or LegacyVersionOne))
        {
            throw new InvalidOperationException($"incompatible telemetry catalog ({digest})");
        }

        return true;
    }

    // Check effective access as well as explicit grants: column ACLs, inherited
    // rights, PUBLIC, grant options and updatable views are all relevant here.
    private const string Privileges = """
        WITH ns AS (SELECT * FROM pg_namespace WHERE nspname = {0}),
             objects AS (SELECT c.*, relname IN ('observation','inventory','clock_state','handoff','source_status',
                                                 'coverage_status','producer_status','pending_status','runtime_status') AS readable
                           FROM pg_class c JOIN ns ON c.relnamespace = ns.oid),
             routines AS (SELECT p.* FROM pg_proc p JOIN ns ON p.pronamespace = ns.oid)
        SELECT session_user = {3} AND current_user = {2}
           AND NOT (SELECT rolsuper FROM pg_roles WHERE rolname = session_user)
           AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ({1}, {2}, {3}) AND
                           (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole OR rolcanlogin <> (rolname <> {2})
                            OR has_database_privilege(oid, current_database(), 'CREATE')))
           AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = {1}::regrole)
           AND EXISTS (SELECT 1 FROM ns WHERE nspowner = current_user::regrole)
           AND NOT EXISTS (SELECT FROM ns WHERE has_schema_privilege({1}, oid, 'CREATE'))
           AND (NOT EXISTS (SELECT FROM objects) OR has_schema_privilege({1}, {0}, 'USAGE'))
           AND NOT EXISTS (
               SELECT FROM ns, aclexplode(nspacl) a WHERE grantee <> nspowner AND
                 (grantee <> {1}::regrole OR privilege_type <> 'USAGE' OR is_grantable))
           AND NOT EXISTS (
               SELECT FROM objects c
                WHERE relowner <> current_user::regrole OR relkind NOT IN ('r','v','i','S')
                   OR relpersistence <> 'p' OR relrowsecurity OR relforcerowsecurity OR relispartition OR relhassubclass
                   OR EXISTS (SELECT FROM pg_constraint k WHERE k.confrelid = c.oid AND k.contype = 'f'
                               AND k.conrelid NOT IN (SELECT oid FROM objects))
                   OR EXISTS (
                       SELECT FROM pg_trigger t LEFT JOIN pg_constraint k ON k.oid = t.tgconstraint
                        WHERE t.tgrelid = c.oid AND
                          (NOT t.tgisinternal OR t.tgenabled <> 'O' OR k.contype IS DISTINCT FROM 'f'
                           OR k.conname <> 'observation_slice_id_fkey'
                           OR k.conrelid NOT IN (SELECT oid FROM objects WHERE relname = 'observation')
                           OR k.confrelid NOT IN (SELECT oid FROM objects WHERE relname = 'coverage_slice')))
                   OR EXISTS (SELECT FROM pg_rewrite WHERE ev_class = c.oid AND rulename <> '_RETURN')
                   OR EXISTS (SELECT FROM pg_attribute WHERE attrelid = c.oid AND (attacl IS NOT NULL OR attisdropped))
                   OR EXISTS (SELECT FROM aclexplode(relacl) WHERE grantee <> relowner AND
                                (grantee <> {1}::regrole OR privilege_type <> 'SELECT' OR is_grantable))
                   OR (relkind IN ('r','v','S') AND
                       (has_table_privilege({1}, c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
                        OR has_any_column_privilege({1}, c.oid, 'INSERT, UPDATE, REFERENCES')
                        OR has_table_privilege({1}, c.oid, 'SELECT') <> readable))
                   OR (relkind = 'S' AND has_sequence_privilege({1}, c.oid, 'USAGE, SELECT, UPDATE')))
           AND NOT EXISTS (
               SELECT FROM routines p
                WHERE proowner <> current_user::regrole OR prokind <> 'f'
                   OR EXISTS (SELECT FROM aclexplode(coalesce(proacl, acldefault('f', proowner)))
                               WHERE grantee <> proowner AND (grantee <> {1}::regrole OR is_grantable))
                   OR has_function_privilege({1}, p.oid, 'EXECUTE') <>
                      (proname IN ('oh_activate','oh_append_batch','oh_clock_check','oh_reap','oh_sample_clock')))
           AND NOT EXISTS (SELECT FROM pg_inherits WHERE inhrelid IN (SELECT oid FROM objects))
           AND NOT EXISTS (SELECT FROM pg_type t JOIN ns ON t.typnamespace = ns.oid
                            WHERE t.typrelid = 0 AND t.typelem = 0)
           AND NOT EXISTS (SELECT FROM pg_depend d JOIN ns ON d.refobjid = ns.oid
                            WHERE d.refclassid = 'pg_namespace'::regclass
                              AND d.classid NOT IN ('pg_class'::regclass, 'pg_proc'::regclass, 'pg_type'::regclass))
           AS "Value"
        """;

    // Compare catalog definitions, not object names. Omit physical identifiers,
    // row counts, sequence positions and statistics, which vary across installations.
    private const string Shape = """
        WITH ns AS (SELECT oid FROM pg_namespace WHERE nspname = {0}),
             objects AS (SELECT c.* FROM pg_class c JOIN ns ON c.relnamespace = ns.oid),
             definitions AS (
                SELECT jsonb_build_array('relation', relname, relkind, reloptions,
                           CASE WHEN relkind = 'v' THEN pg_get_viewdef(oid) END) AS item FROM objects
                UNION ALL
                SELECT jsonb_build_array('column', relname, attnum, attname, format_type(atttypid, atttypmod),
                           attnotnull, attidentity, attgenerated, attcollation::regcollation::text,
                           pg_get_expr(d.adbin, d.adrelid))
                  FROM objects c JOIN pg_attribute a ON a.attrelid = c.oid
                  LEFT JOIN pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
                 WHERE attnum > 0
                UNION ALL
                SELECT jsonb_build_array('constraint', relname, conname, convalidated, pg_get_constraintdef(k.oid))
                  FROM objects c JOIN pg_constraint k ON k.conrelid = c.oid
                UNION ALL
                SELECT jsonb_build_array('index', relname, indisvalid, indisready, pg_get_indexdef(c.oid))
                  FROM objects c JOIN pg_index i ON i.indexrelid = c.oid
                UNION ALL
                SELECT jsonb_build_array('sequence', relname, seqstart, seqincrement, seqmax, seqmin, seqcache, seqcycle)
                  FROM objects c JOIN pg_sequence s ON s.seqrelid = c.oid
                UNION ALL
                SELECT jsonb_build_array('function', pg_get_functiondef(p.oid))
                  FROM pg_proc p JOIN ns ON p.pronamespace = ns.oid
             )
        SELECT coalesce(string_agg(definition, E'\n' ORDER BY definition COLLATE "C"), '') AS "Value"
          FROM (SELECT replace(replace(item::text, {0} || '.', '$schema.'), quote_literal({0}::text), '''$schema''') AS definition FROM definitions) normalized
        """;
}
