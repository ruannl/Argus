using System.Globalization;
using argus.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace argus.Server.Tests;

public sealed partial class PersistenceModelTests
{
    private const string ReferenceDatabase = "argus_baseline_reference";

    [Fact]
    public async Task FreshReferenceThroughCoordinatorAndSeed()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await using NpgsqlConnection maintenance = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl);
        await DatabaseRoleFixture.EnsureAsync(databaseUrl);
        await PersistenceTestSupport.ExecuteAsync(maintenance, $"CREATE DATABASE {ReferenceDatabase}");

        // The capture harness collects the schema from this database after the test
        // exits. Otherwise remove it here. The launcher always removes the cluster.
        string? capture = Environment.GetEnvironmentVariable("ARGUS_TEST_BASELINE_CAPTURE");
        bool captured = false;
        try
        {
            string referenceUrl = new UriBuilder(databaseUrl) { Path = ReferenceDatabase }.Uri.ToString();
            NpgsqlConnectionStringBuilder settings = DisposableTestCluster.ValidateTarget(
                databaseUrl,
                Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_ID"),
                Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME"));
            settings.Database = ReferenceDatabase;
            await using NpgsqlConnection reference = new(settings.ConnectionString);
            await reference.OpenAsync();
            Assert.Equal(
                await PersistenceTestSupport.ScalarAsync(maintenance, "SELECT system_identifier || ':' || current_setting('cluster_name') FROM pg_catalog.pg_control_system()"),
                await PersistenceTestSupport.ScalarAsync(reference, "SELECT system_identifier || ':' || current_setting('cluster_name') FROM pg_catalog.pg_control_system()"));
            Assert.Equal(ReferenceDatabase, await PersistenceTestSupport.ScalarAsync(reference, "SELECT pg_catalog.current_database()"));
            await PersistenceTestSupport.ExecuteAsync(reference, $"""
                GRANT USAGE, CREATE ON SCHEMA public TO {DatabaseIsolationContract.OwnerRole};
                GRANT USAGE ON SCHEMA public TO {DatabaseIsolationContract.RuntimeRole};
                REVOKE CREATE ON SCHEMA public FROM PUBLIC;
                """);
            string owner = DatabaseRoleFixture.MigrationSchemaUrl(referenceUrl, "public");
            // The historical comparator deliberately captures only migration one.
            // The ordinary test always exercises the complete production coordinator.
            if (!string.IsNullOrEmpty(capture))
            {
                await using InitializationLease lease = await InitializationLease.AcquireAsync(owner, NoopInitializationFaultInjector.Instance, CancellationToken.None);
                Assert.False(await BaselineTargetAdmission.ClassifyAsync(lease.Context, "public", MigrationCatalog.EfIds, DatabaseIdentity.Maintenance, true, CancellationToken.None));
                await lease.Context.Database.MigrateAsync(MigrationCatalog.InitialBaselineId);
                await SchemaValidator.ValidateBaselineCatalogAsync(lease.Context, CancellationToken.None, initial: true);
            }
            else
            {
                await new InitializationCoordinator(owner, NoopInitializationFaultInjector.Instance).InitializeAsync();
            }
            await using (ArgusDbContext context = new(PersistenceOptions.Build(owner)))
            {
                Assert.Equal(MigrationCatalog.EfIds, context.Database.GetMigrations());
                Assert.Equal(string.IsNullOrEmpty(capture) ? MigrationCatalog.EfIds : [MigrationCatalog.InitialBaselineId], await context.Database.GetAppliedMigrationsAsync());
            }
            IReadOnlyList<string> before = await ReadStartingDataAsync(reference);
            Assert.Contains("count|customers|0", before);

            // Seed prints the synthetic passwords to standard output. Only the
            // allowlisted logical fields queried below are part of the fixture.
            TextWriter stdout = Console.Out;
            try
            {
                Console.SetOut(TextWriter.Null);
                await Seed.RunAsync(owner, null, null, NullLogger.Instance);
            }
            finally
            {
                Console.SetOut(stdout);
            }

            IReadOnlyList<string> after = await ReadStartingDataAsync(reference);
            Assert.Contains("count|customers|2", after);
            Assert.Contains("count|transactions|0", after);
            if (!string.IsNullOrEmpty(capture))
            {
                await File.WriteAllLinesAsync(Path.Combine(capture, "before-seed.txt"), before);
                await File.WriteAllLinesAsync(Path.Combine(capture, "after-seed.txt"), after);
                captured = true;
            }
        }
        finally
        {
            if (!captured)
            {
                await PersistenceTestSupport.ExecuteAsync(maintenance, $"DROP DATABASE {ReferenceDatabase} WITH (FORCE)");
            }
        }
    }

    private static async Task<IReadOnlyList<string>> ReadStartingDataAsync(NpgsqlConnection reference)
    {
        List<string> lines = [];
        await using NpgsqlCommand command = reference.CreateCommand();
        command.CommandText = """
            SELECT c.relname, pg_catalog.quote_ident(c.relname)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind = 'r'
            ORDER BY c.relname COLLATE "C"
            """;
        List<(string Name, string Quoted)> tables = [];
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach ((string name, string quoted) in tables)
        {
            object? count = await PersistenceTestSupport.ScalarAsync(reference, $"SELECT count(*) FROM public.{quoted}");
            lines.Add($"count|{name}|{Convert.ToString(count, CultureInfo.InvariantCulture)}");
        }

        command.CommandText = """
            SELECT 'account|' || jsonb_build_array(canonical_email, is_admin, is_lifetime,
                       email_verified_at IS NOT NULL, subscriber_activated_at IS NOT NULL, next_billing_at IS NULL,
                       failed_login_count, locked_until IS NULL)::text AS logical
            FROM public.customers
            UNION ALL
            SELECT 'category|' || jsonb_build_array(c.canonical_email, a.display_name, a.normalized_name,
                       a.kind, a.is_system, a.is_default, a.is_archived)::text
            FROM public.categories a JOIN public.customers c ON c.id = a.customer_id
            UNION ALL
            SELECT 'category-order|' || jsonb_build_array(c.canonical_email, a.display_name, a.sort_order)::text
            FROM public.categories a JOIN public.customers c ON c.id = a.customer_id
            UNION ALL
            SELECT 'group|' || jsonb_build_array(c.canonical_email, g.display_name, g.normalized_name)::text
            FROM public.category_groups g JOIN public.customers c ON c.id = g.customer_id
            UNION ALL
            SELECT 'group-state|' || jsonb_build_array(c.canonical_email, s.revision)::text
            FROM public.category_group_state s JOIN public.customers c ON c.id = s.customer_id
            UNION ALL
            SELECT 'membership|' || jsonb_build_array(c.canonical_email, g.display_name, a.display_name)::text
            FROM public.category_group_memberships m
            JOIN public.customers c ON c.id = m.customer_id
            JOIN public.category_groups g ON (g.customer_id, g.id) = (m.customer_id, m.group_id)
            JOIN public.categories a ON (a.customer_id, a.id) = (m.customer_id, m.category_id)
            ORDER BY 1
            """;
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }
        }

        return lines;
    }
}
