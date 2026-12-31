using argus.Server.Data;
using argus.Server.OperationalHealth;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Isolated telemetry schema for operational-health storage and collector
/// tests. The schema is created by the verified disposable-cluster admin and
/// owned by the existing no-login application owner, matching the documented
/// database-administrator prerequisite.
/// </summary>
public abstract class OperationalHealthTestBase : IAsyncLifetime
{
    protected string DatabaseUrl { get; private set; } = string.Empty;
    protected string Schema { get; private set; } = string.Empty;
    protected string Deployment { get; } = "test-deployment";
    protected OperationalHealthStore RuntimeStore { get; private set; } = null!;
    protected OperationalHealthStore MaintenanceStore { get; private set; } = null!;
    protected string MaintenanceDatabaseUrl { get; private set; } = string.Empty;
    protected string RuntimeDatabaseUrl { get; private set; } = string.Empty;
    protected TestOperationalHealthClock Clock { get; } = new();

    protected virtual string CreateSchemaName() => "oh_test_" + Guid.NewGuid().ToString("N");

    public virtual async Task InitializeAsync()
    {
        DatabaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        Schema = CreateSchemaName();
        await DatabaseRoleFixture.EnsureAsync(DatabaseUrl);

        await using (NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(DatabaseUrl))
        {
            await using var command = admin.CreateCommand();
            command.CommandText =
                $"DROP SCHEMA IF EXISTS {Schema} CASCADE; " +
                $"CREATE SCHEMA {Schema} AUTHORIZATION {DatabaseIsolationContract.OwnerRole};";
            await command.ExecuteNonQueryAsync();
        }

        string maintenanceUrl = DatabaseRoleFixture.AppendRole(
            DatabaseRoleFixture.MigratorUrl(DatabaseUrl),
            DatabaseIsolationContract.OwnerRole);
        MaintenanceDatabaseUrl = maintenanceUrl;
        await OperationalHealthStore.InstallAsync(maintenanceUrl, Schema, Deployment);

        MaintenanceStore = new OperationalHealthStore(maintenanceUrl, Schema, Deployment) { Clock = Clock };
        RuntimeDatabaseUrl = DatabaseRoleFixture.RuntimeUrl(DatabaseUrl);
        RuntimeStore = new OperationalHealthStore(RuntimeDatabaseUrl, Schema, Deployment) { Clock = Clock };
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(DatabaseUrl) || string.IsNullOrEmpty(Schema))
        {
            return;
        }

        await PersistenceTestSupport.DropSchemaAsync(DatabaseUrl, Schema);
    }

    protected async Task<ClockOutcome> QualifyClockAsync()
    {
        ClockOutcome first = await RuntimeStore.CheckClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        if (first.Allowed)
        {
            return first;
        }

        Clock.OffsetMs += 1100;

        return await RuntimeStore.CheckClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
    }

    protected async Task<ActivationOutcome> ActivateNewAsync(string service, string instance)
    {
        (_, ActivationOutcome outcome) = await ReserveAndActivateAsync(service, instance);

        return outcome;
    }

    protected async Task<(LaunchGrant Grant, ActivationOutcome Outcome)> ReserveAndActivateAsync(string service, string instance)
    {
        await QualifyClockAsync();
        LaunchGrant grant = await MaintenanceStore.ReserveLaunchAsync(
            service,
            instance,
            OperationalHealthNames.LaunchGrantLifetime);
        ActivationOutcome outcome = await RuntimeStore.ActivateAsync(
            service,
            instance,
            grant.Generation,
            grant.Epoch,
            grant.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);

        return (grant, outcome);
    }

    protected async Task<(DateTimeOffset Start, DateTimeOffset End)> LiveWindowAsync(
        string service = OperationalHealthNames.ServiceFrontend,
        string instance = "instance-1",
        int delayMilliseconds = 30,
        DateTimeOffset? after = null)
    {
        DateTimeOffset activeSince = await RuntimeStore.ReadActiveSinceAsync(service, instance);
        DateTimeOffset start = after is { } requested && requested > activeSince ? requested : activeSince;
        await Task.Delay(delayMilliseconds);
        DateTimeOffset end = DateTimeOffset.UtcNow;
        if (end <= start)
        {
            await Task.Delay(delayMilliseconds);
            end = DateTimeOffset.UtcNow;
        }

        return (start, end);
    }

    protected static DateTimeOffset Midpoint(DateTimeOffset start, DateTimeOffset end) =>
        start + TimeSpan.FromTicks((end - start).Ticks / 2);

    protected async Task ExecuteOwnerSqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(
            PersistenceOptions.BuildConnectionString(DatabaseRoleFixture.AppendRole(
                DatabaseRoleFixture.MigratorUrl(DatabaseUrl),
                DatabaseIsolationContract.OwnerRole)));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    protected async Task ExecuteAdminSqlAsync(string sql)
    {
        await using NpgsqlConnection connection = await DisposableTestCluster.OpenVerifiedAdminAsync(DatabaseUrl);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    protected async Task ExecuteRuntimeSqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(
            PersistenceOptions.BuildConnectionString(DatabaseRoleFixture.RuntimeUrl(DatabaseUrl)));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    protected async Task<long> ScalarOwnerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(
            PersistenceOptions.BuildConnectionString(DatabaseRoleFixture.AppendRole(
                DatabaseRoleFixture.MigratorUrl(DatabaseUrl),
                DatabaseIsolationContract.OwnerRole)));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    protected async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(
            PersistenceOptions.BuildConnectionString(DatabaseRoleFixture.RuntimeUrl(DatabaseUrl)));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    protected static string ObservationJson(int count, DateTimeOffset observedAt)
    {
        var observations = new List<object>();
        for (int index = 0; index < count; index++)
        {
            observations.Add(new
            {
                boundary = OperationalHealthNames.BoundaryFrontendOperation,
                operation = "test.operation",
                outcome = OperationalHealthNames.OutcomeSuccess,
                status = 200,
                duration_ms = 10,
                failure_category = (string?)null,
                correlation_ref = (string?)null,
                observed_at = observedAt,
            });
        }

        return System.Text.Json.JsonSerializer.Serialize(observations);
    }
}

public sealed class TestOperationalHealthClock : IOperationalHealthClock
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public string GuardId { get; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset? FixedUtc { get; set; }
    public DateTimeOffset UtcNow => FixedUtc ?? DateTimeOffset.UtcNow;
    public long OffsetMs { get; set; }
    public long MonotonicMs => (long)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds + OffsetMs;
}
