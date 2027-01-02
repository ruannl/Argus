using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

internal enum DatabaseIdentity
{
    Unspecified,
    Runtime,
    Maintenance,
}

/// <summary>
/// Read-only validation of the isolation contract. It is used after migration
/// as the owner and on normal startup as the restricted runtime login. It
/// checks effective catalog state rather than trusting object names.
/// </summary>
public static class IsolationSchemaValidator
{
    private const string RuntimePolicyUsing =
        "(customer_id = (SELECT argus_current_customer_id() AS argus_current_customer_id))";
    private const string RuntimePolicyWithCheck =
        "COALESCE((customer_id = (SELECT argus_current_customer_id() AS argus_current_customer_id)), false)";

    public static async Task ValidateAsync(ArgusDbContext context,
                                           bool requireRuntimeLogin,
                                           CancellationToken cancellationToken,
                                           bool initial = false)
    {
        IReadOnlyList<string> protectedTables = initial ? DatabaseIsolationContract.InitialProtectedTables : DatabaseIsolationContract.ProtectedTables;
        string schema = await RequireCurrentSchemaAsync(context, cancellationToken);
        await ValidateRolesAsync(context, requireRuntimeLogin ? DatabaseIdentity.Runtime : DatabaseIdentity.Unspecified, cancellationToken);

        await ValidateBusinessObjectsAsync(context, protectedTables, schema, initial, cancellationToken);
    }

    internal static async Task ValidateRolesAsync(ArgusDbContext context,
                                                  DatabaseIdentity identityMode,
                                                  CancellationToken cancellationToken)
    {
        RoleRow[] roles = await ReadRolesAsync(context, cancellationToken);
        RoleRow owner = RequireRole(roles, DatabaseIsolationContract.OwnerRole);
        RoleRow migrator = RequireRole(roles, DatabaseIsolationContract.MigratorRole);
        RoleRow runtime = RequireRole(roles, DatabaseIsolationContract.RuntimeRole);

        Require(!owner.CanLogin, $"{DatabaseIsolationContract.OwnerRole} must not be a login role");
        Require(!owner.IsSuperuser && !owner.BypassRls, $"{DatabaseIsolationContract.OwnerRole} must not bypass RLS");
        Require(migrator.CanLogin, $"{DatabaseIsolationContract.MigratorRole} must be a login role");
        Require(!migrator.IsSuperuser && !migrator.BypassRls, $"{DatabaseIsolationContract.MigratorRole} must not bypass RLS");
        Require(!migrator.Inherit, $"{DatabaseIsolationContract.MigratorRole} must be NOINHERIT");
        Require(runtime.CanLogin, $"{DatabaseIsolationContract.RuntimeRole} must be a login role");
        Require(!runtime.IsSuperuser && !runtime.BypassRls, $"{DatabaseIsolationContract.RuntimeRole} must not bypass RLS");
        Require(!runtime.Inherit, $"{DatabaseIsolationContract.RuntimeRole} must be NOINHERIT");
        Require(!owner.Inherit && !owner.CreateDb && !owner.CreateRole && !owner.Replication &&
                !migrator.CreateDb && !migrator.CreateRole && !migrator.Replication &&
                !runtime.CreateDb && !runtime.CreateRole && !runtime.Replication,
            "application roles must not have administration or replication authority");

        MembershipRow[] memberships = await ReadMembershipsAsync(context, cancellationToken);
        Require(memberships.Length == 1 && memberships.Any(item =>
                string.Equals(item.Member, DatabaseIsolationContract.MigratorRole, StringComparison.Ordinal) &&
                string.Equals(item.Role, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal) &&
                item.SetOption && !item.AdminOption && !item.InheritOption),
            "the sole application membership must allow the migrator to assume the owner explicitly, without administrative or inherited rights");

        if (identityMode != DatabaseIdentity.Unspecified)
        {
            IdentityRow identity = await context.Database.SqlQueryRaw<IdentityRow>("""
                SELECT session_user AS "SessionUser",
                       current_user AS "CurrentUser",
                       (SELECT rolsuper FROM pg_roles WHERE rolname = session_user) AS "SessionIsSuperuser",
                       (SELECT rolbypassrls FROM pg_roles WHERE rolname = session_user) AS "SessionBypassRls",
                       (SELECT rolcanlogin FROM pg_roles WHERE rolname = session_user) AS "SessionCanLogin"
                """).SingleAsync(cancellationToken);
            string session = identityMode == DatabaseIdentity.Runtime ? DatabaseIsolationContract.RuntimeRole : DatabaseIsolationContract.MigratorRole;
            string current = identityMode == DatabaseIdentity.Runtime ? DatabaseIsolationContract.RuntimeRole : DatabaseIsolationContract.OwnerRole;
            Require(string.Equals(identity.SessionUser, session, StringComparison.Ordinal) &&
                    string.Equals(identity.CurrentUser, current, StringComparison.Ordinal),
                $"database session must authenticate as {session} and act as {current}");
            Require(identity.SessionCanLogin && !identity.SessionIsSuperuser && !identity.SessionBypassRls,
                "database login must not bypass RLS");
        }
    }

    private static async Task ValidateBusinessObjectsAsync(ArgusDbContext context,
                                                           IReadOnlyList<string> protectedTables,
                                                           string schema,
                                                           bool initial,
                                                           CancellationToken cancellationToken)
    {
        RelationRow[] relations = await ReadRelationsAsync(context, cancellationToken);
        foreach (string table in protectedTables)
        {
            RelationRow relation = relations.SingleOrDefault(item => string.Equals(item.Relation, table, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"isolation drift: protected table '{table}' is missing");
            Require(relation.Kind == "r", $"isolation drift: protected relation '{table}' is not a table");
            Require(relation.RowSecurity, $"isolation drift: RLS is not enabled on '{table}'");
            Require(relation.ForceRowSecurity, $"isolation drift: RLS is not forced on '{table}'");
            Require(string.Equals(relation.Owner, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal),
                $"isolation drift: '{table}' is not owned by {DatabaseIsolationContract.OwnerRole}");
        }

        foreach (string table in DatabaseIsolationContract.ControlPlaneTables.Concat(DatabaseIsolationContract.LedgerTables))
        {
            RelationRow relation = relations.SingleOrDefault(item => string.Equals(item.Relation, table, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"isolation drift: required table '{table}' is missing");
            Require(relation.Kind == "r", $"isolation drift: required relation '{table}' is not a table");
            Require(!relation.RowSecurity, $"isolation drift: control-plane/ledger table '{table}' must not have RLS");
            Require(string.Equals(relation.Owner, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal),
                $"isolation drift: '{table}' is not owned by {DatabaseIsolationContract.OwnerRole}");
        }

        foreach (RelationRow relation in relations)
        {
            if (!string.Equals(relation.Kind, "r", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"isolation drift: unexpected {relation.Kind} relation '{relation.Relation}'");
            }
        }

        PolicyRow[] policies = await ReadPoliciesAsync(context, cancellationToken);
        foreach (string table in protectedTables)
        {
            PolicyRow[] tablePolicies = policies.Where(item => string.Equals(item.Table, table, StringComparison.Ordinal)).ToArray();
            Require(tablePolicies.Length == 2, $"isolation drift: '{table}' must have exactly two policies");
            Require(tablePolicies.Any(item =>
                    string.Equals(item.Policy, DatabaseIsolationContract.RuntimePolicy, StringComparison.Ordinal) &&
                    string.Equals(item.Roles, DatabaseIsolationContract.RuntimeRole, StringComparison.Ordinal) &&
                    string.Equals(item.Command, "ALL", StringComparison.Ordinal) &&
                    string.Equals(item.Permissive, "PERMISSIVE", StringComparison.Ordinal) &&
                    PolicyMatches(item.Using, RuntimePolicyUsing, schema) &&
                    PolicyMatches(item.WithCheck, RuntimePolicyWithCheck, schema)),
                $"isolation drift: runtime policy on '{table}' is missing or does not enforce customer equality");
            Require(tablePolicies.Any(item =>
                    string.Equals(item.Policy, DatabaseIsolationContract.OwnerPolicy, StringComparison.Ordinal) &&
                    string.Equals(item.Roles, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal) &&
                    string.Equals(item.Command, "ALL", StringComparison.Ordinal) &&
                    string.Equals(item.Permissive, "PERMISSIVE", StringComparison.Ordinal) &&
                    PolicyMatches(item.Using, "true", schema) &&
                    PolicyMatches(item.WithCheck, "true", schema)),
                $"isolation drift: owner policy on '{table}' is missing or malformed");
        }
        foreach (PolicyRow policy in policies)
        {
            Require(protectedTables.Contains(policy.Table, StringComparer.Ordinal),
                $"isolation drift: unexpected policy '{policy.Policy}' on '{policy.Table}'");
        }

        FunctionRow[] functions = await ReadFunctionsAsync(context, cancellationToken);
        ValidateFunction(functions, DatabaseIsolationContract.MerchantKeyFunction, 1, securityDefiner: false, "i", "s", schema);
        ValidateFunction(functions, DatabaseIsolationContract.AuthorityFunction, 0, securityDefiner: false, "v", "u", schema,
            expectedReturnType: "uuid", expectedBody: CustomerIsolationSql.AuthorityFunctionBody, requireFixedSearchPath: true);
        ValidateFunction(functions, DatabaseIsolationContract.ImportCleanupFunction, 0, securityDefiner: true, "v", "u", schema,
            expectedReturnType: "jsonb", expectedBody: CustomerIsolationSql.ImportCleanupBody, requireFixedSearchPath: true);
        ValidateFunction(functions, DatabaseIsolationContract.TransactionCleanupFunction, 0, securityDefiner: true, "v", "u", schema,
            expectedReturnType: "jsonb", expectedBody: CustomerIsolationSql.TransactionCleanupBody, requireFixedSearchPath: true);
        foreach (FunctionRow function in functions)
        {
            if (function.Name is DatabaseIsolationContract.MerchantKeyFunction or
                DatabaseIsolationContract.AuthorityFunction or
                DatabaseIsolationContract.ImportCleanupFunction or
                DatabaseIsolationContract.TransactionCleanupFunction)
            {
                continue;
            }

            throw new InvalidOperationException($"isolation drift: unexpected function '{function.Name}'");
        }

        GrantRow[] grants = await ReadGrantsAsync(context, schema, cancellationToken);
        Require(grants.All(row => row.IsExpectedGranteeAndGrantor) &&
                grants.Select(row => (row.Table, row.Column, row.Privilege)).ToHashSet()
                    .SetEquals(DatabaseIsolationContract.RuntimeGrants(initial)),
            "isolation drift: table or column grants differ from the explicit owner/runtime contract");
        Require(await HasDefaultOwnerTablePrivilegesAsync(context, schema, "", cancellationToken),
            "isolation drift: owner table grants differ from the expected owner privileges");

        Require(!await HasSchemaCreateAsync(context, cancellationToken),
            $"isolation drift: runtime must not have CREATE on schema {schema}");
        Require(await HasSchemaUsageAsync(context, cancellationToken),
            $"isolation drift: runtime must have USAGE on schema {schema}");
    }

    private static async Task<string> RequireCurrentSchemaAsync(ArgusDbContext context, CancellationToken cancellationToken)
    {
        string? schema = await context.Database
            .SqlQueryRaw<string?>("SELECT current_schema() AS \"Value\"")
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(schema))
        {
            throw new InvalidOperationException("isolation validation requires a resolvable current schema");
        }

        return schema;
    }

    private static async Task<RoleRow[]> ReadRolesAsync(ArgusDbContext context, CancellationToken cancellationToken)
    {
        return await context.Database.SqlQueryRaw<RoleRow>("""
            SELECT rolname AS "RoleName",
                   rolsuper AS "IsSuperuser",
                   rolbypassrls AS "BypassRls",
                   rolcanlogin AS "CanLogin",
                   rolinherit AS "Inherit",
                   rolcreatedb AS "CreateDb",
                   rolcreaterole AS "CreateRole",
                   rolreplication AS "Replication"
            FROM pg_roles
            WHERE rolname IN ({0}, {1}, {2})
            """,
            DatabaseIsolationContract.OwnerRole,
            DatabaseIsolationContract.MigratorRole,
            DatabaseIsolationContract.RuntimeRole).ToArrayAsync(cancellationToken);
    }

    private static RoleRow RequireRole(RoleRow[] roles, string name) =>
        roles.SingleOrDefault(item => string.Equals(item.RoleName, name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"isolation drift: required role '{name}' is missing");

    private static async Task<MembershipRow[]> ReadMembershipsAsync(ArgusDbContext context, CancellationToken cancellationToken)
    {
        return await context.Database.SqlQueryRaw<MembershipRow>("""
            SELECT member.rolname AS "Member",
                   granted.rolname AS "Role",
                   am.admin_option AS "AdminOption",
                   am.set_option AS "SetOption",
                   am.inherit_option AS "InheritOption"
            FROM pg_auth_members am
            JOIN pg_roles member ON member.oid = am.member
            JOIN pg_roles granted ON granted.oid = am.roleid
            WHERE member.rolname IN ({0}, {1}, {2})
               OR granted.rolname IN ({0}, {1}, {2})
            """,
            DatabaseIsolationContract.OwnerRole,
            DatabaseIsolationContract.MigratorRole,
            DatabaseIsolationContract.RuntimeRole).ToArrayAsync(cancellationToken);
    }

    private static async Task<RelationRow[]> ReadRelationsAsync(ArgusDbContext context, CancellationToken cancellationToken) =>
        await context.Database.SqlQueryRaw<RelationRow>("""
            SELECT c.relname AS "Relation",
                   c.relkind::text AS "Kind",
                   c.relrowsecurity AS "RowSecurity",
                   c.relforcerowsecurity AS "ForceRowSecurity",
                   pg_get_userbyid(c.relowner) AS "Owner"
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = current_schema()
              AND c.relkind IN ('r', 'v', 'm', 'p', 'f')
            ORDER BY c.relname
            """).ToArrayAsync(cancellationToken);

    private static async Task<PolicyRow[]> ReadPoliciesAsync(ArgusDbContext context, CancellationToken cancellationToken) =>
        await context.Database.SqlQueryRaw<PolicyRow>("""
            SELECT schemaname AS "Schema",
                   tablename AS "Table",
                   policyname AS "Policy",
                   permissive AS "Permissive",
                   array_to_string(roles, ',') AS "Roles",
                   cmd AS "Command",
                   qual AS "Using",
                   with_check AS "WithCheck"
            FROM pg_policies
            WHERE schemaname = current_schema()
            ORDER BY tablename, policyname
            """).ToArrayAsync(cancellationToken);

    private static async Task<FunctionRow[]> ReadFunctionsAsync(ArgusDbContext context, CancellationToken cancellationToken) =>
        await context.Database.SqlQueryRaw<FunctionRow>("""
            SELECT p.proname AS "Name",
                   p.pronargs::int AS "ArgumentCount",
                   pg_catalog.format_type(p.prorettype, NULL) AS "ReturnType",
                   p.prosecdef AS "SecurityDefiner",
                   p.provolatile::text AS "Volatility",
                   p.proparallel::text AS "Parallel",
                   pg_get_userbyid(p.proowner) AS "Owner",
                   p.proconfig AS "Config",
                   COALESCE(array_to_string(p.proconfig, ','), '') AS "ConfigText",
                   p.prosrc AS "Body",
                   p.proacl IS NOT NULL AS "HasAcl",
                   COALESCE((
                       SELECT string_agg(
                           CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(acl.grantee) END
                           || ':' || acl.privilege_type
                           || CASE WHEN acl.is_grantable THEN '*' ELSE '' END, ',' ORDER BY 1)
                       FROM aclexplode(p.proacl) acl
                   ), '') AS "AclText",
                   EXISTS (
                       SELECT 1
                       FROM aclexplode(p.proacl) acl
                       WHERE acl.grantee = 0 AND acl.privilege_type = 'EXECUTE'
                   ) AS "PublicExecute",
                   has_function_privilege({0}, p.oid, 'EXECUTE') AS "RuntimeExecute"
            FROM pg_proc p
            JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = current_schema()
            ORDER BY p.proname
            """, DatabaseIsolationContract.RuntimeRole).ToArrayAsync(cancellationToken);

    private static void ValidateFunction(FunctionRow[] functions,
                                         string name,
                                         int argumentCount,
                                         bool securityDefiner,
                                         string volatility,
                                         string parallel,
                                         string schema,
                                         string? expectedReturnType = null,
                                         string? expectedBody = null,
                                         bool requireFixedSearchPath = false)
    {
        FunctionRow? function = functions.SingleOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
        if (function is null)
        {
            throw new InvalidOperationException($"isolation drift: function '{name}' is missing");
        }

        Require(function.ArgumentCount == argumentCount, $"isolation drift: function '{name}' has the wrong argument count");
        if (expectedReturnType is not null)
        {
            Require(string.Equals(function.ReturnType, expectedReturnType, StringComparison.Ordinal),
                $"isolation drift: function '{name}' return type changed");
        }
        Require(function.SecurityDefiner == securityDefiner, $"isolation drift: function '{name}' security mode changed");
        Require(string.Equals(function.Volatility, volatility, StringComparison.Ordinal),
            $"isolation drift: function '{name}' volatility changed");
        Require(string.Equals(function.Parallel, parallel, StringComparison.Ordinal),
            $"isolation drift: function '{name}' parallel mode changed");
        Require(string.Equals(function.Owner, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal),
            $"isolation drift: function '{name}' is not owned by {DatabaseIsolationContract.OwnerRole}");
        Require(function.HasAcl, $"isolation drift: function '{name}' still has default PUBLIC EXECUTE");
        Require(!function.PublicExecute, $"isolation drift: function '{name}' is executable by PUBLIC");
        Require(function.RuntimeExecute, $"isolation drift: runtime cannot execute '{name}'");
        string[] aclEntries = function.AclText.Split(',', StringSplitOptions.RemoveEmptyEntries);
        Require(aclEntries.All(item =>
                string.Equals(item, $"{DatabaseIsolationContract.OwnerRole}:EXECUTE", StringComparison.Ordinal) ||
                string.Equals(item, $"{DatabaseIsolationContract.RuntimeRole}:EXECUTE", StringComparison.Ordinal)),
            $"isolation drift: function '{name}' grants EXECUTE beyond owner and runtime");
        Require(aclEntries.Contains($"{DatabaseIsolationContract.OwnerRole}:EXECUTE", StringComparer.Ordinal) &&
                aclEntries.Contains($"{DatabaseIsolationContract.RuntimeRole}:EXECUTE", StringComparer.Ordinal),
            $"isolation drift: function '{name}' is missing an explicit owner/runtime EXECUTE grant");

        if (securityDefiner)
        {
            Require(function.Config is not null && function.Config.Any(item => item.StartsWith("search_path=", StringComparison.Ordinal)),
                $"isolation drift: definer function '{name}' lacks a fixed search_path");
        }
        if (requireFixedSearchPath)
        {
            Require(string.Equals(function.ConfigText, $"search_path={schema}, pg_catalog, pg_temp", StringComparison.Ordinal),
                $"isolation drift: function '{name}' search_path is not pinned to {schema}, pg_catalog, pg_temp");
        }
        if (expectedBody is not null)
        {
            Require(string.Equals(NormalizeBody(function.Body), NormalizeBody(expectedBody), StringComparison.Ordinal),
                $"isolation drift: function '{name}' body differs from the expected definition");
        }
    }

    private static bool PolicyMatches(string actual, string expected, string schema)
    {
        string normalized = NormalizeExpression(actual).Replace($"{NormalizeExpression(schema)}.", string.Empty, StringComparison.Ordinal);
        return string.Equals(normalized, NormalizeExpression(expected), StringComparison.Ordinal);
    }

    private static string NormalizeExpression(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Replace("( ", "(", StringComparison.Ordinal)
            .Replace(" )", ")", StringComparison.Ordinal);

    private static string NormalizeBody(string value) =>
        string.Join('\n', value.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .Select(line => line.Trim()))
            .Trim();

    private static async Task<GrantRow[]> ReadGrantsAsync(ArgusDbContext context, string schema, CancellationToken cancellationToken) =>
        await context.Database.SqlQueryRaw<GrantRow>("""
            WITH application_tables AS (
                SELECT c.oid, c.relname, c.relacl, c.relowner
                FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = {0} AND c.relkind = 'r'
            )
            SELECT t.relname AS "Table", NULL::text AS "Column", acl.privilege_type AS "Privilege",
                   acl.grantee <> 0 AND pg_catalog.pg_get_userbyid(acl.grantee) = {1}
                       AND acl.grantor = t.relowner AND NOT acl.is_grantable AS "IsExpectedGranteeAndGrantor"
            FROM application_tables t CROSS JOIN LATERAL pg_catalog.aclexplode(t.relacl) acl
            WHERE acl.grantee <> t.relowner
            UNION ALL
            SELECT t.relname, a.attname::text, acl.privilege_type,
                   acl.grantee <> 0 AND pg_catalog.pg_get_userbyid(acl.grantee) = {1}
                       AND acl.grantor = t.relowner AND NOT acl.is_grantable
            FROM application_tables t JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid
            CROSS JOIN LATERAL pg_catalog.aclexplode(a.attacl) acl
            WHERE a.attnum > 0 AND NOT a.attisdropped AND acl.grantee <> t.relowner
            """, schema, DatabaseIsolationContract.RuntimeRole).ToArrayAsync(cancellationToken);

    internal static Task<bool> HasDefaultOwnerTablePrivilegesAsync(ArgusDbContext context,
                                                                    string schema,
                                                                    string table,
                                                                    CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<bool>("""
            SELECT NOT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = {0} AND c.relkind = 'r' AND ({1} = '' OR c.relname = {1}) AND EXISTS (
                    WITH expected AS (
                        SELECT a.privilege_type, a.is_grantable, a.grantor
                        FROM pg_catalog.aclexplode(pg_catalog.acldefault('r', c.relowner)) a
                    ), actual AS (
                        SELECT a.privilege_type, a.is_grantable, a.grantor
                        FROM pg_catalog.aclexplode(COALESCE(c.relacl, pg_catalog.acldefault('r', c.relowner))) a
                        WHERE a.grantee = c.relowner
                    )
                    (SELECT * FROM expected EXCEPT SELECT * FROM actual)
                    UNION ALL
                    (SELECT * FROM actual EXCEPT SELECT * FROM expected)
                )
            ) AS "Value"
            """, schema, table).SingleAsync(cancellationToken);

    private static async Task<bool> HasSchemaCreateAsync(ArgusDbContext context, CancellationToken cancellationToken) =>
        await context.Database
            .SqlQueryRaw<bool>("SELECT has_schema_privilege({0}, current_schema(), 'CREATE') AS \"Value\"", DatabaseIsolationContract.RuntimeRole)
            .SingleAsync(cancellationToken);

    private static async Task<bool> HasSchemaUsageAsync(ArgusDbContext context, CancellationToken cancellationToken) =>
        await context.Database
            .SqlQueryRaw<bool>("SELECT has_schema_privilege({0}, current_schema(), 'USAGE') AS \"Value\"", DatabaseIsolationContract.RuntimeRole)
            .SingleAsync(cancellationToken);

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class RoleRow
    {
        public string RoleName { get; set; } = string.Empty;
        public bool IsSuperuser { get; set; }
        public bool BypassRls { get; set; }
        public bool CanLogin { get; set; }
        public bool Inherit { get; set; }
        public bool CreateDb { get; set; }
        public bool CreateRole { get; set; }
        public bool Replication { get; set; }
    }

    private sealed class MembershipRow
    {
        public string Member { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public bool AdminOption { get; set; }
        public bool SetOption { get; set; }
        public bool InheritOption { get; set; }
    }

    private sealed class IdentityRow
    {
        public string SessionUser { get; set; } = string.Empty;
        public string CurrentUser { get; set; } = string.Empty;
        public bool SessionIsSuperuser { get; set; }
        public bool SessionBypassRls { get; set; }
        public bool SessionCanLogin { get; set; }
    }

    private sealed class RelationRow
    {
        public string Relation { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public bool RowSecurity { get; set; }
        public bool ForceRowSecurity { get; set; }
        public string Owner { get; set; } = string.Empty;
    }

    private sealed class PolicyRow
    {
        public string Schema { get; set; } = string.Empty;
        public string Table { get; set; } = string.Empty;
        public string Policy { get; set; } = string.Empty;
        public string Permissive { get; set; } = string.Empty;
        public string Roles { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string Using { get; set; } = string.Empty;
        public string WithCheck { get; set; } = string.Empty;
    }

    private sealed class FunctionRow
    {
        public string Name { get; set; } = string.Empty;
        public int ArgumentCount { get; set; }
        public string ReturnType { get; set; } = string.Empty;
        public bool SecurityDefiner { get; set; }
        public string Volatility { get; set; } = string.Empty;
        public string Parallel { get; set; } = string.Empty;
        public string Owner { get; set; } = string.Empty;
        public string[]? Config { get; set; }
        public string ConfigText { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string AclText { get; set; } = string.Empty;
        public bool HasAcl { get; set; }
        public bool PublicExecute { get; set; }
        public bool RuntimeExecute { get; set; }
    }

    private sealed class GrantRow
    {
        public string Table { get; set; } = string.Empty;
        public string? Column { get; set; }
        public string Privilege { get; set; } = string.Empty;
        public bool IsExpectedGranteeAndGrantor { get; set; }
    }
}
